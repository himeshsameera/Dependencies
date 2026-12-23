using Dependencies.ClrPh;
using Microsoft.Win32;

namespace Dependencies;

[Flags]
public enum ModuleFlag
{
    NoFlag = 0,
    DelayLoad = 1,
    MissingImports = 2,
    UnreadableImports = 4,
    SXSManifestError = 8
}

public readonly record struct DependencyKey(ModuleCacheKey Module, bool IsAssemblyReference,
    ResolutionStatus Status, string FailedHost);

// A snapshot is shared by all its importers. Delay loading, symbol errors and the
// chosen API set host belong to the incoming dependency, not to that snapshot.
public sealed class Dependency(string name, ModuleResolution resolution, ModuleFlag flags = 0,
    bool isAssemblyReference = false)
{
    public string Name { get; } = name;
    public ModuleResolution Resolution { get; } = resolution;
    public PeSnapshot Image => Resolution.Module;
    public string Filepath => Resolution.Filepath;
    public bool CanExpand => Image != null && (Image.Imports.Count > 0 || Image.IsClr);
    public bool IsAssemblyReference { get; } = isAssemblyReference;
    public ModuleFlag Flags { get; internal set; } = flags;

    // Keep distinct bindings even if a managed reference and a native import share a name.
    public DependencyKey Key { get; } = new(new ModuleCacheKey(name, resolution.Filepath), isAssemblyReference,
        resolution.Status, resolution.Module == null ? resolution.Host?.ToUpperInvariant() : null);
}

public sealed class DependencyResult(PeSnapshot image)
{
    private readonly HashSet<PeImport> missing = [];
    private readonly Dictionary<(DependencyKey, ModuleSearchStrategy?), Dependency> imports = [];
    private readonly Dictionary<string, Dependency> nativeImports = new(StringComparer.OrdinalIgnoreCase);

    public PeSnapshot Image { get; } = image;
    public IReadOnlyCollection<Dependency> Imports => imports.Values;
    public IReadOnlyDictionary<string, Dependency> NativeImports => nativeImports;
    public string Error { get; internal set; }

    internal void AddModule(Dependency module)
    {
        if (!module.Resolution.IsMissingOptionalImport)
            imports.TryAdd((module.Key, module.Resolution.Strategy), module);
    }

    // Keep descriptor order, including nonconsecutive imports of the same DLL.
    // A managed or implicit dependency with the same name is not the native edge.
    public IEnumerable<(PeImport Import, Dependency Module, bool Found)> GetNativeImports(Dependency module = null)
    {
        foreach (var descriptor in Image.Imports)
        {
            if (!nativeImports.TryGetValue(descriptor.Name, out var resolved) || (module != null && resolved != module))
                continue;

            foreach (var import in descriptor.ImportList)
                yield return (import, resolved, !missing.Contains(import));
        }
    }

    internal static bool MatchesImport(PeExport export, string name, int ordinal, bool byOrdinal) =>
        byOrdinal ? export.Ordinal == ordinal : export.Name == name || export.ForwardedName == name;

    internal void AddNativeImport(Dependency module, IEnumerable<PeImportDll> descriptors)
    {
        // Even a hostless optional contract has symbols to display in the import table.
        nativeImports.Add(module.Name, module);
        var exports = module.Image?.Exports ?? [];
        foreach (var descriptor in descriptors)
        {
            if (descriptor.GetUnreadableEntryCount() > 0)
            {
                Error ??= $"Some imports from {descriptor.Name} are unreadable in {Image.Filepath}.";
                module.Flags |= ModuleFlag.UnreadableImports;
            }

            foreach (var import in descriptor.ImportList)
            {
                if (exports.Any(export => MatchesImport(export, import.Name, import.Ordinal, import.ImportByOrdinal)))
                    continue;

                missing.Add(import);
                if (module.Image != null)
                    module.Flags |= ModuleFlag.MissingImports;
            }
        }
        AddModule(module);
    }
}

// One graph per analysis or refresh. Each vertex is a cached snapshot; its
// outgoing dependencies are computed only when visited or inspected.
public sealed class DependencyGraph
{
    public const int UnlimitedDepth = 0;

    private readonly ModuleResolver resolver;
    private readonly bool includeImplicitDependencies;
    private readonly Dictionary<PeSnapshot, DependencyResult> results = [];

    public Dependency Root { get; }

    public static DependencyGraph Open(string filename, IEnumerable<string> customFolders = null, string workingDirectory = null)
    {
        var cache = new BinaryCache(manifestRoot: filename);
        return cache.GetBinary(filename) is { } root
            ? new DependencyGraph(cache, root, customFolders, workingDirectory) : null;
    }

    public DependencyGraph(BinaryCache cache, PeSnapshot root, IEnumerable<string> customFolders = null,
        string workingDirectory = null, bool includeImplicitDependencies = true)
    {
        resolver = new ModuleResolver(cache, root, customFolders, workingDirectory);
        this.includeImplicitDependencies = includeImplicitDependencies;
        var flags = resolver.Manifest.HasError ? ModuleFlag.SXSManifestError : ModuleFlag.NoFlag;
        Root = new Dependency(Path.GetFileName(root.Filepath), ModuleResolution.Resolved(root, ModuleSearchStrategy.ROOT),
            flags, isAssemblyReference: root.IsClr);
    }

    // Visit each file on its shortest path. Depth 1 analyzes the starting file's direct imports.
    public IEnumerable<DependencyResult> Analyze(PeSnapshot start, int depth, IEnumerable<PeSnapshot> ancestors = null)
    {
        var visited = new HashSet<PeSnapshot>(ancestors ?? []) { start };
        var pending = new Queue<(PeSnapshot Image, int Level)>();
        pending.Enqueue((start, 1));
        while (pending.TryDequeue(out var item))
        {
            var result = GetDependencies(item.Image);
            yield return result;

            if (depth > 0 && item.Level >= depth)
                continue;

            foreach (var child in result.Imports)
            {
                if (child.CanExpand && visited.Add(child.Image))
                    pending.Enqueue((child.Image, item.Level + 1));
            }
        }
    }

    public DependencyResult GetDependencies(PeSnapshot image)
    {
        if (results.TryGetValue(image, out var result))
            return result;

        result = new DependencyResult(image);
        try
        {
            CollectDependencies(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or BadImageFormatException)
        {
            // Keep native imports already found if reading CLR metadata fails.
            result.Error = ex.Message;
        }

        return results[image] = result;
    }

    private void CollectDependencies(DependencyResult result)
    {
        var image = result.Image;
        // A regular descriptor takes precedence over delayed descriptors of the same DLL.
        foreach (var group in image.Imports.GroupBy(dll => dll.Name, StringComparer.OrdinalIgnoreCase))
        {
            var delayed = group.All(dll => dll.IsDelayLoad());
            var match = resolver.ResolveNativeImport(image, group.Key, delayed);
            result.AddNativeImport(new Dependency(group.Key, match, delayed ? ModuleFlag.DelayLoad : 0), group);
        }

        if (includeImplicitDependencies)
        {
            var user32 = Path.Combine(resolver.SystemDirectory, "user32.dll");
            if (result.Imports.Any(module => string.Equals(module.Filepath, user32, StringComparison.OrdinalIgnoreCase)))
                AddAppInitDlls(result);
        }

        if (image.HasManagedMetadataError)
            result.Error = $"Could not read CLR metadata for {image.Filepath}. Managed dependencies are unavailable.";
        else if (image.IsClr)
            AddClrImports(result);
    }

    private void AddAppInitDlls(DependencyResult dependencies)
    {
        var path = resolver.Processor switch
        {
            "arm" => @"SOFTWARE\WowAA32Node\Microsoft\Windows NT\CurrentVersion\Windows",
            "x86" => @"SOFTWARE\Wow6432Node\Microsoft\Windows NT\CurrentVersion\Windows",
            _ => @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows"
        };
        using var key = Registry.LocalMachine.OpenSubKey(path);
        if (key?.GetValue("LoadAppInit_DLLs") is not int enabled || enabled == 0 ||
            key.GetValue("AppInit_DLLs") is not string names)
            return;

        foreach (var name in names.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (dependencies.NativeImports.ContainsKey(name))
                continue;

            var result = resolver.ResolveNativeImport(resolver.Root, name, delayed: true);
            if (result.Module != null)
                result = ModuleResolution.Resolved(result.Module, ModuleSearchStrategy.AppInitDLL, result.Filepath, result.Host);
            dependencies.AddModule(new Dependency(name, result));
        }
    }

    private void AddClrImports(DependencyResult dependencies)
    {
        var image = dependencies.Image;
        var moduleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // File rows identify owned netmodules even without a corresponding ModuleRef.
        if (includeImplicitDependencies)
        {
            foreach (var (path, module) in image.AssemblyFiles)
            {
                var name = Path.GetFileName(path);
                moduleNames.Add(name);
                var part = module switch
                {
                    null => ModuleResolution.Unresolved(ResolutionStatus.Missing),
                    _ when !module.SupportsProcessor(resolver.Processor, allowAnyCpu: true) =>
                        ModuleResolution.Unresolved(ResolutionStatus.ArchitectureMismatch),
                    _ => ModuleResolution.Resolved(module, ModuleSearchStrategy.ClrAssembly)
                };
                dependencies.AddModule(new Dependency(name, part, isAssemblyReference: true));
            }
        }

        foreach (var reference in image.GetAssemblyReferences(resolver.Processor))
        {
            var result = resolver.ResolveAssembly(image, reference);
            var name = Path.GetFileName(result.Filepath ?? reference.Name);
            dependencies.AddModule(new Dependency(name, result, isAssemblyReference: true));
        }

        foreach (var name in image.GetExternalModules(resolver.Processor))
        {
            if (moduleNames.Add(name))
                dependencies.AddModule(new Dependency(name, resolver.ResolvePInvoke(image, name)));
        }
    }
}
