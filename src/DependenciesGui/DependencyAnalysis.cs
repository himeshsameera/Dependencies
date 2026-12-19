using Dependencies.ClrPh;
using Microsoft.Win32;
using System.IO;

namespace Dependencies;

internal sealed class DependencyResult(PeSnapshot image)
{
    private readonly HashSet<PeImport> missing = [];
    private readonly Dictionary<ModuleListKey, ModuleData> imports = [];

    public PeSnapshot Image { get; } = image;
    public IReadOnlyCollection<ModuleData> Imports => imports.Values;
    // PE descriptors are grouped by name. Managed assemblies with the same name can live at different paths.
    public Dictionary<string, ModuleData> NativeImports { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IEnumerable<ModuleData> ListedNativeImports => NativeImports.Values.Where(IsListedNativeImport);
    public string Error { get; set; }

    public void AddModule(ModuleData module) => imports.TryAdd(module.ListKey, module);

    // A hostless optional contract still has symbols to display in the import table.
    private static bool IsListedNativeImport(ModuleData module) => module.Location != ModuleSearchStrategy.ApiSetWithoutHost;

    // Keep symbol matches with the importer. Different parents can request different exports of the same DLL.
    public bool IsFound(PeImport import) => !missing.Contains(import);

    public void AddNativeImport(ModuleData module, IEnumerable<PeImportDll> descriptors)
    {
        NativeImports.Add(module.Name, module);
        foreach (var descriptor in descriptors)
        {
            if (descriptor.GetUnreadableEntryCount() > 0)
            {
                Error ??= $"Some imports from {descriptor.Name} are unreadable in {Image.Filepath}.";
                module.Flags |= ModuleFlag.UnreadableImports;
            }

            foreach (var (import, found) in BinaryCache.LookupImports(descriptor, module.Exports))
            {
                if (found)
                    continue;

                missing.Add(import);
                if (module.Filepath != null)
                    module.Flags |= ModuleFlag.MissingImports;
            }
        }
        if (IsListedNativeImport(module))
            AddModule(module);
    }
}

// One analysis per refresh. Only the analysis thread uses the resolver and its cache.
internal sealed class DependencyAnalysis
{
    private readonly ManagedAssemblySearch managed;
    private readonly ModuleResolver resolver;
    private readonly Dictionary<PeSnapshot, DependencyResult> results = [];

    public ModuleData Root { get; }

    public static DependencyAnalysis Open(string filename, IEnumerable<string> customFolders, string workingDirectory)
    {
        var cache = new BinaryCache(manifestRoot: filename);
        return cache.GetBinary(filename) is { } root
            ? new DependencyAnalysis(cache, root, customFolders, workingDirectory) : null;
    }

    private DependencyAnalysis(BinaryCache cache, PeSnapshot root, IEnumerable<string> customFolders, string workingDirectory)
    {
        managed = new ManagedAssemblySearch(cache, root);
        resolver = new ModuleResolver(cache, root, customFolders, workingDirectory);
        var flags = resolver.Manifest.HasError ? ModuleFlag.SXSManifestError : ModuleFlag.NoFlag;
        Root = new ModuleData(Path.GetFileName(root.Filepath), root, ModuleSearchStrategy.ROOT, flags,
            isAssemblyReference: root.IsClr);
    }

    public IEnumerable<DependencyResult> Analyze(PeSnapshot start, int depth, IEnumerable<PeSnapshot> ancestors,
        CancellationToken cancellationToken)
    {
        var images = DependencyTraversal.BreadthFirst(start, depth, image => image.Filepath, Children,
            ancestors.Select(image => image.Filepath), cancellationToken);
        return images.Select(GetDependencies);

        IEnumerable<PeSnapshot> Children(PeSnapshot parent)
        {
            foreach (var module in GetDependencies(parent).Imports)
            {
                if (module.Image is { } image && (image.Imports.Count > 0 || image.IsClr))
                    yield return image;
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
        catch (Exception ex)
        {
            // Keep native imports already found if reading CLR metadata fails.
            result.Error = ex.Message;
        }

        return results[image] = result;
    }

    private void CollectDependencies(DependencyResult result)
    {
        var image = result.Image;
        // A DLL can have several descriptors with different casing and distinct symbols.
        foreach (var group in image.Imports.GroupBy(dll => dll.Name, StringComparer.OrdinalIgnoreCase))
        {
            var delayed = group.All(dll => dll.IsDelayLoad());
            var match = resolver.ResolveImport(group.Key, !delayed, image.Filepath);
            result.AddNativeImport(new ModuleData(group.Key, match.Module, match.Strategy,
                delayed ? ModuleFlag.DelayLoad : 0, image.Filepath), group);
        }

        var user32 = Path.Combine(resolver.SystemDirectory, "user32.dll");
        if (result.Imports.Any(module => string.Equals(module.Filepath, user32, StringComparison.OrdinalIgnoreCase)))
            AddAppInitDlls(result);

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

            var result = resolver.ResolveImport(name);
            if (!result.IsMissingOptionalImport)
            {
                var strategy = result.Module == null ? result.Strategy : ModuleSearchStrategy.AppInitDLL;
                dependencies.AddModule(new ModuleData(name, result.Module, strategy));
            }
        }
    }

    private void AddClrImports(DependencyResult dependencies)
    {
        var image = dependencies.Image;
        var moduleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // File rows belong to the declaring assembly, including when it is opened directly.
        foreach (var (path, module) in image.AssemblyFiles)
        {
            var name = Path.GetFileName(path);
            moduleNames.Add(name);
            dependencies.AddModule(module != null && !module.SupportsProcessor(resolver.Processor, allowAnyCpu: true)
                ? new ModuleData(name, null, ModuleSearchStrategy.ArchitectureMismatch, isAssemblyReference: true)
                : new ModuleData(name, module, ModuleSearchStrategy.ClrAssembly, isAssemblyReference: true));
        }

        foreach (var (reference, assembly) in managed.ResolveReferences(image))
        {
            var name = Path.GetFileName(assembly?.Filepath ?? reference.Name);
            // A facade such as System.Data needs the target only when a consumer requests a forwarded type.
            var strategy = assembly == null && reference.IsForwarderOnly
                ? ModuleSearchStrategy.UnresolvedTypeForwarder : ModuleSearchStrategy.ClrAssembly;
            dependencies.AddModule(new ModuleData(name, assembly, strategy, isAssemblyReference: true));
        }

        // Only a File row identifies a ModuleRef ahead of resolution. P/Invokes can
        // share a name with an AssemblyRef or bind differently from a PE import.
        foreach (var name in image.GetExternalModules(resolver.Processor))
        {
            if (!moduleNames.Add(name))
                continue;

            var result = resolver.ResolveImport(name, importerPath: image.Filepath, isManaged: true);
            if (result.IsMissingOptionalImport)
                continue;

            var strategy = result.Module == null || result.Strategy == ModuleSearchStrategy.ApiSetSchema
                ? result.Strategy : ModuleSearchStrategy.ClrAssembly;
            dependencies.AddModule(new ModuleData(name, result.Module, strategy, importerPath: image.Filepath));
        }
    }
}
