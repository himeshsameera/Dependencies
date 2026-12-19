using Dependencies.ClrPh;
using System.Collections.Concurrent;

namespace Dependencies;

// Preserve each lookup's strategy and path spelling even when two imports share a snapshot.
public sealed class ModuleResolution(PeSnapshot module, ModuleSearchStrategy strategy, string filepath)
{
    internal static ModuleResolution Missing { get; } = new(null, ModuleSearchStrategy.NOT_FOUND, null);
    internal static ModuleResolution WithoutHost { get; } = new(null, ModuleSearchStrategy.ApiSetWithoutHost, null);
    internal static ModuleResolution ArchitectureMismatch { get; } = new(null, ModuleSearchStrategy.ArchitectureMismatch, null);
    internal static ModuleResolution OptionalClrImport { get; } = new(null, ModuleSearchStrategy.OptionalClrImport, null);

    public PeSnapshot Module { get; } = module;
    public ModuleSearchStrategy Strategy { get; } = strategy;
    public string Filepath { get; } = filepath;
    public bool IsMissingOptionalImport =>
        Strategy is ModuleSearchStrategy.ApiSetWithoutHost or ModuleSearchStrategy.OptionalClrImport;
}

/// <summary>Search state shared by all imports of one application, independent of its PE mapping.</summary>
public sealed class ModuleResolver
{
    private static readonly ApiSetSchema ApiSets = Phlib.GetApiSetSchema();
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars()
        .Where(c => c is not (':' or '\\' or '/')).ToArray();

    private readonly BinaryCache cache;
    private readonly ConcurrentDictionary<string, SxsEntries> importerManifests = new(StringComparer.OrdinalIgnoreCase);
    private readonly string rootPath;
    private readonly string applicationDirectory;
    private readonly string workingDirectory;
    private readonly string[] customFolders;
    private readonly string[] pathFolders;

    public string Processor { get; }
    public string SystemDirectory { get; }
    public SxsEntries Manifest { get; }

    public ModuleResolver(BinaryCache cache, PeSnapshot root, IEnumerable<string> customFolders = null, string workingDirectory = null)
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

    public ModuleResolution ResolveImport(string name, bool isRequired = false, string importerPath = null, bool isManaged = false)
    {
        if (!isManaged && Path.GetExtension(name) == string.Empty)
            name += ".dll";

        // The immediate importer selects the API set host and its own native SxS redirects.
        importerPath ??= rootPath;
        var host = LookupApiSetLibrary(name, importerPath);
        if (host == "")
            return isRequired ? ModuleResolution.Missing : ModuleResolution.WithoutHost;

        var declaringAssembly = isManaged ? importerPath : null;
        var redirects = isManaged ? null : GetImporterManifest(importerPath);
        var result = FindModule(host ?? name, declaringAssembly, host != null, redirects);

        // P/Invoke probes the literal name first. Relative names can include dots.
        if (result.Strategy == ModuleSearchStrategy.NOT_FOUND && isManaged && host == null &&
            (!Path.IsPathRooted(name) || !Path.GetFileName(name).Contains(".")) &&
            !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return FindModule(name + ".dll", declaringAssembly, false);
        }

        // WindowsBase retains rights-management P/Invokes for a helper that .NET Desktop
        // doesn't ship. Keep the metadata and any real match supplied by the application.
        if (result.Strategy == ModuleSearchStrategy.NOT_FOUND && !isRequired && isManaged &&
            name.Equals("PresentationHost_cor3.dll", StringComparison.OrdinalIgnoreCase) &&
            cache.GetBinary(declaringAssembly) is { AssemblyName: "WindowsBase" } importer &&
            importer.AssemblyFullName.EndsWith(", PublicKeyToken=31bf3856ad364e35", StringComparison.Ordinal))
            return ModuleResolution.OptionalClrImport;

        return result;
    }

    public PeSnapshot ResolvePath(string path) =>
        cache.GetBinary(Path.Combine(workingDirectory, path));

    private SxsEntries GetImporterManifest(string path)
    {
        if (string.Equals(path, rootPath, StringComparison.OrdinalIgnoreCase))
            return null;
        if (importerManifests.TryGetValue(path, out var entries))
            return entries;
        if (cache.GetSingleFile(path) is not { } image)
            return null;

        // Delay imports use the same estimate, since code can change the active context at runtime.
        return importerManifests[path] = image.IsolationAwareManifest.Length == 0 ? null
            : SxsManifest.GetSxsEntries(image, Processor, isDependency: true);
    }

    private ModuleResolution FindModule(string name, string declaringAssembly, bool isApiSet, SxsEntries redirects = null)
    {
        ModuleResolution Load(string path, ModuleSearchStrategy strategy, bool allowNetmodules = false)
        {
            if (cache.GetBinary(path) is not { } module)
                return ModuleResolution.Missing;

            // An absolute managed reference can also name an architecture-neutral assembly.
            var allowAnyCpu = (allowNetmodules && module.IsNetmodule) ||
                (strategy == ModuleSearchStrategy.Fullpath && declaringAssembly != null);
            if (!module.SupportsProcessor(Processor, allowAnyCpu))
                return ModuleResolution.ArchitectureMismatch;

            return new ModuleResolution(module, isApiSet ? ModuleSearchStrategy.ApiSetSchema : strategy, path);
        }

        ModuleResolution Probe(string directory, ModuleSearchStrategy strategy, bool allowNetmodules = false)
        {
            if (directory == null || directory.IndexOfAny(InvalidChars) >= 0)
                return null;

            // Only a directory search can continue past an incompatible candidate.
            var candidate = Load(Path.Combine(directory, name), strategy, allowNetmodules);
            return candidate.Module == null ? null : candidate;
        }

        ModuleResolution ProbeFolders(IEnumerable<string> folders, ModuleSearchStrategy strategy)
        {
            foreach (var folder in folders)
            {
                if (Probe(folder, strategy) is { } result)
                    return result;
            }
            return null;
        }

        // Manifest redirects and KnownDLLs take precedence even when the file is absent.
        bool Matches(SxsEntry item) => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase);
        var entry = redirects?.Find(Matches) ?? Manifest.Find(Matches);
        if (entry != null)
            return entry.Path == SxsEntry.UnresolvedPath ? ModuleResolution.Missing : Load(entry.Path, ModuleSearchStrategy.SxS);

        var known = Phlib.GetKnownDlls(Processor == "x86").Find(dll => string.Equals(dll, name, StringComparison.OrdinalIgnoreCase));
        if (known != null)
            return Load(Path.Combine(SystemDirectory, known), ModuleSearchStrategy.WellKnownDlls);

        if (Path.IsPathFullyQualified(name))
        {
            // A managed reference to Framework mscorlib uses the target runtime's copy.
            var path = declaringAssembly == null ? name : FindPe.GetClrAssemblyPath(Processor, name);
            return Load(Wow64.RedirectSystemPath(path, Processor), ModuleSearchStrategy.Fullpath);
        }

        if (declaringAssembly != null)
        {
            var runtime = FindPe.GetFrameworkProbeDirectory(cache.GetBinary(declaringAssembly), name, Processor);
            if (Probe(runtime, ModuleSearchStrategy.ClrRuntime) is { } framework)
                return framework;

            var directory = Path.GetDirectoryName(FindPe.GetClrAssemblyPath(Processor, declaringAssembly));
            if (!string.Equals(directory, applicationDirectory, StringComparison.OrdinalIgnoreCase) &&
                Probe(directory, ModuleSearchStrategy.ApplicationDirectory, allowNetmodules: true) is { } local)
                return local;
        }

        return Probe(applicationDirectory, ModuleSearchStrategy.ApplicationDirectory, declaringAssembly != null)
            ?? Probe(SystemDirectory, ModuleSearchStrategy.System32Folder)
            ?? Probe(Environment.GetFolderPath(Environment.SpecialFolder.Windows), ModuleSearchStrategy.WindowsFolder)
            ?? Probe(workingDirectory, ModuleSearchStrategy.WorkingDirectory)
            ?? ProbeFolders(pathFolders, ModuleSearchStrategy.Environment)
            ?? ProbeFolders(customFolders, ModuleSearchStrategy.UserDefined)
            ?? ModuleResolution.Missing;
    }
}
