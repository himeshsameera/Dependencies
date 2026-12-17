using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dependencies.ClrPh;

namespace Dependencies;

/// <summary>Search state shared by all imports of one application, independent of its PE mapping.</summary>
public sealed class ModuleResolver
{
    private static readonly ApiSetSchema ApiSets = Phlib.GetApiSetSchema();
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars()
        .Where(c => c is not (':' or '\\' or '/')).ToArray();

    private readonly BinaryCache cache;
    private readonly string rootPath;
    private readonly string applicationDirectory;
    private readonly string workingDirectory;
    private readonly string[] customFolders;
    private readonly string[] pathFolders;

    public string Processor { get; }
    public string SystemDirectory { get; }
    public SxsEntries Manifest { get; }

    public ModuleResolver(BinaryCache cache, PE root, IEnumerable<string> customFolders = null, string workingDirectory = null)
    {
        this.cache = cache;
        rootPath = root.Filepath;
        applicationDirectory = Path.GetDirectoryName(rootPath);
        this.workingDirectory = workingDirectory ?? applicationDirectory;
        this.customFolders = customFolders?.ToArray() ?? [];
        // Empty PATH entries would probe the analyzer's current directory.
        pathFolders = Environment.GetEnvironmentVariable("PATH")?.Split([';'], StringSplitOptions.RemoveEmptyEntries) ?? [];
        Processor = FindPe.GetTargetProcessor(root);
        SystemDirectory = FindPe.GetSystemPath(Processor);
        Manifest = SxsManifest.GetSxsEntries(root, Processor);
    }

    // Null means an ordinary DLL. An empty host is a registered contract unavailable on this system.
    public static string LookupApiSetLibrary(string moduleName, string importerPath)
    {
        if (!moduleName.StartsWith("api-", StringComparison.OrdinalIgnoreCase) &&
            !moduleName.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
            return null;

        return ApiSets.Lookup(Path.GetFileNameWithoutExtension(moduleName))?.GetHost(Path.GetFileName(importerPath));
    }

    public PeLease ResolveImport(string name, bool isRequired = false, string importerPath = null, bool isManaged = false)
    {
        if (!isManaged && Path.GetExtension(name) == string.Empty)
            name += ".dll";

        // The immediate importer selects the host. The application still controls the DLL search.
        string host = LookupApiSetLibrary(name, importerPath ?? rootPath);
        if (host == "")
            return isRequired ? PeLease.Missing : PeLease.WithoutHost;

        string declaringAssembly = isManaged ? importerPath : null;
        var result = FindModule(host ?? name, declaringAssembly, host != null);

        // P/Invoke probes the literal name first. Relative names can include dots.
        if (result.Module == null && isManaged && host == null &&
            (!Path.IsPathRooted(name) || !Path.GetFileName(name).Contains(".")) &&
            !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return FindModule(name + ".dll", declaringAssembly, false);
        }
        return result;
    }

    public PeLease ResolvePath(string path) =>
        cache.GetBinary(Path.GetFullPath(Path.Combine(workingDirectory, path)));

    private PeLease FindModule(string name, string declaringAssembly, bool isApiSet)
    {
        PeLease Load(string path, ModuleSearchStrategy strategy) =>
            cache.GetBinary(path, isApiSet ? ModuleSearchStrategy.ApiSetSchema : strategy);

        PeLease Probe(string directory, ModuleSearchStrategy strategy, bool allowNetmodules = false)
        {
            if (directory == null || directory.IndexOfAny(InvalidChars) >= 0)
                return null;

            using var candidate = Load(Path.Combine(directory, name), strategy);
            if (candidate.Module is not { } pe || !(pe.CheckProcessor(Processor) ||
                (allowNetmodules && ManagedAssemblySearch.IsAnyCpuNetmodule(pe))))
                return null;

            return candidate.Borrow(candidate.Strategy);
        }

        PeLease ProbeFolders(IEnumerable<string> folders, ModuleSearchStrategy strategy)
        {
            foreach (string folder in folders)
            {
                if (Probe(folder, strategy) is { } result)
                    return result;
            }
            return null;
        }

        // Manifest redirects and KnownDLLs take precedence even when the file is absent.
        var entry = Manifest.Find(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (entry != null)
            return entry.Path == SxsEntry.UnresolvedPath ? PeLease.Missing : Load(entry.Path, ModuleSearchStrategy.SxS);

        var known = Phlib.GetKnownDlls(Processor == "x86").Find(dll => string.Equals(dll, name, StringComparison.OrdinalIgnoreCase));
        if (known != null)
            return Load(Path.Combine(SystemDirectory, known), ModuleSearchStrategy.WellKnownDlls);

        if (declaringAssembly != null)
        {
            string runtime = FindPe.GetFrameworkProbeDirectory(declaringAssembly, name, Processor);
            if (Probe(runtime, ModuleSearchStrategy.ClrRuntime) is { } framework)
                return framework;

            string directory = Path.GetDirectoryName(FindPe.GetClrAssemblyPath(Processor, declaringAssembly));
            if (!string.Equals(directory, applicationDirectory, StringComparison.OrdinalIgnoreCase) &&
                Probe(directory, ModuleSearchStrategy.ApplicationDirectory, allowNetmodules: true) is { } local)
                return local;
        }

        return Probe(applicationDirectory, ModuleSearchStrategy.ApplicationDirectory, declaringAssembly != null)
            ?? Probe(SystemDirectory, ModuleSearchStrategy.System32Folder)
            ?? Probe(Environment.GetFolderPath(Environment.SpecialFolder.Windows), ModuleSearchStrategy.WindowsFolder)
            ?? Probe(workingDirectory, ModuleSearchStrategy.WorkingDirectory)
            ?? ProbeFolders(pathFolders, ModuleSearchStrategy.Environment)
            ?? (name.Length != 0 && Path.GetFullPath(name) == name && File.Exists(name)
                ? Load(name, ModuleSearchStrategy.Fullpath) : null)
            ?? ProbeFolders(customFolders, ModuleSearchStrategy.UserDefined)
            ?? PeLease.Missing;
    }
}
