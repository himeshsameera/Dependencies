namespace Dependencies;

// The console's tree is a projection of the graph. Only the first occurrence of
// each file has children; all occurrences retain the importing edge's details.
sealed class PeDependencyItem(ModuleCacheKey key, Dependency dependency)
{
    internal ModuleCacheKey Key { get; } = key;
    internal ModuleResolution Resolution => dependency.Resolution;

    public string ModuleName => Key.Name;
    public string Filepath => Key.Filepath;
    public string SearchStrategy => Resolution.Strategy?.ToString() ??
        (Resolution.Status == ResolutionStatus.Missing ? "NOT_FOUND" : Resolution.Status.ToString());
    public bool DelayImport => dependency.Flags.HasFlag(ModuleFlag.DelayLoad);
    public List<PeDependencyItem> Dependencies { get; } = [];
}

sealed class PeDependencies
{
    private readonly Dictionary<(ModuleCacheKey, ResolutionStatus), PeDependencyItem> modules = [];

    public IEnumerable<PeDependencyItem> Modules => modules.Values;
    public PeDependencyItem Root { get; }

    public PeDependencies(BinaryCache cache, PeSnapshot application, int recursionDepth, Action<DependencyResult> warn = null)
    {
        var graph = new DependencyGraph(cache, application, includeImplicitDependencies: false);
        Root = AddModule(graph.Root);
        var first = new Dictionary<PeSnapshot, PeDependencyItem> { [application] = Root };
        foreach (var result in graph.Analyze(application, recursionDepth))
        {
            if (result.Error != null)
                warn?.Invoke(result);

            var parent = first[result.Image];
            // The console format cannot distinguish two failed bindings (native
            // and managed) with the same name and failure reason.
            foreach (var import in result.Imports.DistinctBy(d => (d.Key.Module, d.Resolution.Strategy, d.Resolution.Status)))
            {
                var item = AddModule(import);
                parent.Dependencies.Add(item);
                if (import.Image != null)
                    first.TryAdd(import.Image, item);
            }
        }
    }

    private PeDependencyItem AddModule(Dependency import)
    {
        // Preserve the first spelling in the flat listing and the tree.
        var key = (import.Key.Module, import.Resolution.Status);
        if (modules.TryGetValue(key, out var existing))
            return new PeDependencyItem(existing.Key, import);

        var item = new PeDependencyItem(import.Key.Module, import);
        modules.Add(key, item);
        return item;
    }
}
