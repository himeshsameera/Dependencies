using Dependencies.ClrPh;

namespace Dependencies;

public enum ResolutionStatus
{
    Resolved,
    ApiSetWithoutHost,
    ArchitectureMismatch,
    OptionalClrImport,
    UnresolvedTypeForwarder,
    Missing
}

// Preserve each lookup's strategy and path spelling even when two imports share a snapshot.
public sealed record ModuleResolution
{
    private ModuleResolution(ResolutionStatus status) => Status = status;

    public ResolutionStatus Status { get; }
    public PeSnapshot Module { get; private init; }
    public ModuleSearchStrategy? Strategy { get; private init; }
    public string Filepath { get; private init; }
    public string Host { get; private init; }
    public bool IsMissingOptionalImport =>
        Status is ResolutionStatus.ApiSetWithoutHost or ResolutionStatus.OptionalClrImport;

    // List resolved modules in search order, followed by failures grouped by cause.
    public (ResolutionStatus, ModuleSearchStrategy?) SearchOrder => (Status, Strategy);

    public static ModuleResolution Resolved(PeSnapshot module, ModuleSearchStrategy strategy,
        string filepath = null, string host = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        return new(ResolutionStatus.Resolved)
        {
            Module = module, Strategy = strategy, Filepath = filepath ?? module.Filepath, Host = host
        };
    }

    public static ModuleResolution Unresolved(ResolutionStatus status, string host = null)
    {
        if (status == ResolutionStatus.Resolved)
            throw new ArgumentException("A resolved import requires a module.", nameof(status));
        return new(status) { Host = host };
    }
}

/// <summary>Resolves native imports and managed references in one application's context.</summary>
public sealed class ModuleResolver
{
    private static readonly ApiSetSchema ApiSets = Phlib.GetApiSetSchema();
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars()
        .Where(c => c is not (':' or '\\' or '/')).ToArray();

    private readonly BinaryCache cache;
    private readonly ManagedAssemblySearch managed;
    private readonly Dictionary<PeSnapshot, SxsEntries> importerManifests = [];
    private readonly string applicationDirectory;
    private readonly string workingDirectory;
    private readonly string[] customFolders;
    private readonly string[] pathFolders;

    public PeSnapshot Root { get; }
    public string Processor => managed.TargetProcessor;
    public string SystemDirectory { get; }
    public SxsEntries Manifest { get; }

    public ModuleResolver(BinaryCache cache, PeSnapshot root, IEnumerable<string> customFolders = null, string workingDirectory = null)
    {
        this.cache = cache;
        managed = new ManagedAssemblySearch(cache, root);
        Root = root;
        applicationDirectory = Path.GetDirectoryName(root.Filepath);
        this.workingDirectory = workingDirectory ?? applicationDirectory;
        this.customFolders = customFolders?.ToArray() ?? [];
        // Empty PATH entries would probe the analyzer's current directory.
        pathFolders = Environment.GetEnvironmentVariable("PATH")?.Split([';'], StringSplitOptions.RemoveEmptyEntries) ?? [];
        SystemDirectory = FindPe.GetSystemPath(Processor);
        Manifest = SxsManifest.GetSxsEntries(root, Processor);
    }

    // Null means an ordinary DLL. An empty host is a registered contract unavailable on this system.
    private static string LookupApiSetLibrary(string moduleName, PeSnapshot importer)
    {
        if (!moduleName.StartsWith("api-", StringComparison.OrdinalIgnoreCase) &&
            !moduleName.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
            return null;

        return ApiSets.Lookup(Path.GetFileNameWithoutExtension(moduleName))?.GetHost(Path.GetFileName(importer.Filepath));
    }

    public ModuleResolution ResolveAssembly(PeSnapshot importer, ManagedAssemblyReference reference)
    {
        if (managed.Resolve(reference, importer) is { } assembly)
            return ModuleResolution.Resolved(assembly, ModuleSearchStrategy.ClrAssembly);

        // A facade needs the target only when a consumer requests a forwarded type.
        return ModuleResolution.Unresolved(reference.IsForwarderOnly
            ? ResolutionStatus.UnresolvedTypeForwarder : ResolutionStatus.Missing);
    }

    public ModuleResolution ResolveNativeImport(PeSnapshot importer, string name, bool delayed = false)
    {
        if (Path.GetExtension(name) == string.Empty)
            name += ".dll";

        // The immediate importer selects the API set host and its own native SxS redirects.
        var host = LookupApiSetLibrary(name, importer);
        if (host == "")
            return ModuleResolution.Unresolved(delayed ? ResolutionStatus.ApiSetWithoutHost : ResolutionStatus.Missing, host);

        return FindModule(name, host, redirects: GetImporterManifest(importer));
    }

    public ModuleResolution ResolvePInvoke(PeSnapshot importer, string name)
    {
        var host = LookupApiSetLibrary(name, importer);
        if (host == "")
            return ModuleResolution.Unresolved(ResolutionStatus.ApiSetWithoutHost, host);

        var result = FindModule(name, host, importer);
        if (result.Status != ResolutionStatus.Missing || host != null)
            return result;

        // P/Invoke probes the literal name first. Relative names can include dots.
        if ((!Path.IsPathRooted(name) || !Path.GetFileName(name).Contains(".")) &&
            !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return FindModule(name + ".dll", null, importer);

        // WindowsBase retains rights-management P/Invokes for a helper that .NET Desktop
        // doesn't ship. Keep the metadata and any real match supplied by the application.
        if (name.Equals("PresentationHost_cor3.dll", StringComparison.OrdinalIgnoreCase) &&
            importer.AssemblyName == "WindowsBase" &&
            importer.AssemblyFullName.EndsWith(", PublicKeyToken=31bf3856ad364e35", StringComparison.Ordinal))
            return ModuleResolution.Unresolved(ResolutionStatus.OptionalClrImport);

        return result;
    }

    private SxsEntries GetImporterManifest(PeSnapshot importer)
    {
        if (importer == Root || importer.IsolationAwareManifest.Length == 0)
            return null;

        // Delay imports use the same estimate, since code can change the active context at runtime.
        if (importerManifests.TryGetValue(importer, out var entries))
            return entries;
        return importerManifests[importer] = SxsManifest.GetSxsEntries(importer, Processor, isDependency: true);
    }

    private ModuleResolution FindModule(string name, string host, PeSnapshot declaringAssembly = null, SxsEntries redirects = null)
    {
        name = host ?? name;
        var missing = ModuleResolution.Unresolved(ResolutionStatus.Missing, host);

        ModuleResolution Load(string path, ModuleSearchStrategy strategy, bool allowNetmodules = false)
        {
            if (cache.GetBinary(path) is not { } module)
                return missing;

            // An absolute managed reference can also name an architecture-neutral assembly.
            var allowAnyCpu = (allowNetmodules && module.IsNetmodule) ||
                (strategy == ModuleSearchStrategy.Fullpath && declaringAssembly != null);
            if (!module.SupportsProcessor(Processor, allowAnyCpu))
                return ModuleResolution.Unresolved(ResolutionStatus.ArchitectureMismatch, host);

            return ModuleResolution.Resolved(module, host != null ? ModuleSearchStrategy.ApiSetSchema : strategy, path, host);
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
            return entry.Path == SxsEntry.UnresolvedPath ? missing : Load(entry.Path, ModuleSearchStrategy.SxS);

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
            var runtime = FindPe.GetFrameworkProbeDirectory(declaringAssembly, name, Processor);
            if (Probe(runtime, ModuleSearchStrategy.ClrRuntime) is { } framework)
                return framework;

            var directory = Path.GetDirectoryName(FindPe.GetClrAssemblyPath(Processor, declaringAssembly.Filepath));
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
            ?? missing;
    }
}
