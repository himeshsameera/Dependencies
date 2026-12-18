using Dependencies.ClrPh;
using Microsoft.Win32;
using System.IO;

namespace Dependencies;

internal sealed class DependencyResult(PeSnapshot image)
{
    private readonly HashSet<PeImport> missing = [];

    public PeSnapshot Image { get; } = image;
    public Dictionary<string, ModuleData> Imports { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Error { get; set; }

    // Keep symbol matches with the importer. Different parents can request different exports of the same DLL.
    public bool IsFound(PeImport import) => !missing.Contains(import);

    public void AddImport(ModuleData module, IEnumerable<PeImportDll> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            foreach (var (import, found) in BinaryCache.LookupImports(descriptor, module.Exports))
            {
                if (found)
                    continue;

                missing.Add(import);
                if (module.Filepath != null)
                    module.Flags |= ModuleFlag.MissingImports;
            }
        }
        Imports.Add(module.Name, module);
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
        var cache = new BinaryCache();
        return cache.GetBinary(filename) is { } root
            ? new DependencyAnalysis(cache, root, customFolders, workingDirectory) : null;
    }

    private DependencyAnalysis(BinaryCache cache, PeSnapshot root, IEnumerable<string> customFolders, string workingDirectory)
    {
        managed = new ManagedAssemblySearch(cache, root);
        resolver = new ModuleResolver(cache, root, customFolders, workingDirectory);
        var flags = resolver.Manifest.HasError ? ModuleFlag.SXSManifestError : ModuleFlag.NoFlag;
        Root = new ModuleData(Path.GetFileName(root.Filepath), root, ModuleSearchStrategy.ROOT, flags);
    }

    public IEnumerable<DependencyResult> Analyze(PeSnapshot start, int depth, IEnumerable<PeSnapshot> ancestors,
        CancellationToken cancellationToken)
    {
        var images = DependencyTraversal.BreadthFirst(start, depth, image => image.Filepath, Children,
            ancestors.Select(image => image.Filepath), cancellationToken);
        return images.Select(GetDependencies);

        IEnumerable<PeSnapshot> Children(PeSnapshot parent)
        {
            foreach (var module in GetDependencies(parent).Imports.Values)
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

    private ModuleData ResolveImport(string name, bool delayLoad, string importerPath)
    {
        var result = resolver.ResolveImport(name, !delayLoad, importerPath);
        return result.IsMissingOptionalImport ? null :
            new ModuleData(name, result.Module, result.Strategy, delayLoad ? ModuleFlag.DelayLoad : 0, importerPath);
    }

    private void CollectDependencies(DependencyResult result)
    {
        var image = result.Image;
        var modules = result.Imports;
        // A DLL can have several descriptors with different casing and distinct symbols.
        foreach (var group in image.Imports.GroupBy(dll => dll.Name, StringComparer.OrdinalIgnoreCase))
        {
            var module = ResolveImport(group.Key, group.All(dll => dll.IsDelayLoad()), image.Filepath);
            if (module != null)
                result.AddImport(module, group);
        }

        var user32 = Path.Combine(resolver.SystemDirectory, "user32.dll");
        if (modules.Values.Any(module => string.Equals(module.Filepath, user32, StringComparison.OrdinalIgnoreCase)))
            AddAppInitDlls(modules);

        if (image.IsClr)
            AddClrImports(modules, image);
    }

    private void AddAppInitDlls(Dictionary<string, ModuleData> modules)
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
            if (modules.ContainsKey(name))
                continue;

            var result = resolver.ResolveImport(name);
            if (!result.IsMissingOptionalImport)
                modules.Add(name, new ModuleData(name, result.Module, ModuleSearchStrategy.AppInitDLL));
        }
    }

    private void AddClrImports(Dictionary<string, ModuleData> modules, PeSnapshot image)
    {
        foreach (var reference in image.AssemblyReferences)
        {
            var assembly = managed.Resolve(reference);
            AddAssemblyFile(assembly?.Filepath ?? reference.Name, assembly);
            if (assembly == null)
                continue;

            foreach (var (path, module) in assembly.AssemblyFiles)
                AddAssemblyFile(path, module);
        }

        void AddAssemblyFile(string path, PeSnapshot module)
        {
            var name = Path.GetFileName(path);
            if (!modules.ContainsKey(name))
                modules.Add(name, new ModuleData(name, module, ModuleSearchStrategy.ClrAssembly));
        }

        foreach (var name in image.ExternalModules)
        {
            if (modules.ContainsKey(name))
                continue;

            var result = resolver.ResolveImport(name, importerPath: image.Filepath, isManaged: true);
            if (result.IsMissingOptionalImport)
                continue;

            var strategy = result.Strategy == ModuleSearchStrategy.ApiSetSchema
                ? result.Strategy : ModuleSearchStrategy.ClrAssembly;
            modules.Add(name, new ModuleData(name, result.Module, strategy, importerPath: image.Filepath));
        }
    }
}
