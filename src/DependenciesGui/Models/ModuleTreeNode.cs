using CommunityToolkit.Mvvm.ComponentModel;

namespace Dependencies;

public sealed partial class ModuleTreeNode : ObservableObject
{
    // Occurrences expand independently, but a dependency error below a file
    // affects every branch that imports it, including branches added later.
    private sealed class TreeWarnings
    {
        private readonly Dictionary<PeSnapshot, List<ModuleTreeNode>> waiting = [];
        private readonly HashSet<PeSnapshot> warned = [];

        public void Register(PeSnapshot image, ModuleTreeNode node)
        {
            if (warned.Contains(image))
            {
                node.MarkChildError();
                return;
            }

            if (!waiting.TryGetValue(image, out var nodes))
                waiting.Add(image, nodes = []);
            nodes.Add(node);
        }

        public void Report(PeSnapshot image)
        {
            if (!warned.Add(image))
                return;

            // Visit each file once, including when two DLLs depend on each other.
            var pending = new Queue<PeSnapshot>();
            pending.Enqueue(image);
            while (pending.TryDequeue(out var current))
            {
                if (!waiting.Remove(current, out var nodes))
                    continue;

                foreach (var node in nodes)
                {
                    node.MarkChildError();
                    if (node.ParentModule?.Module.Data.Image is { } importer && warned.Add(importer))
                        pending.Enqueue(importer);
                }
            }
        }
    }

    private readonly TreeWarnings warnings;
    private readonly Action<ModuleTreeNode> expand;

    internal ModuleTreeNode(DisplayModuleInfo listEntry, ModuleTreeNode parent = null, Dependency import = null,
        Action<ModuleTreeNode> expand = null)
    {
        ListEntry = listEntry;
        ParentModule = parent;
        Module = new DisplayModuleInfo(import ?? listEntry.Data);
        this.expand = parent?.expand ?? expand;
        warnings = parent?.warnings ?? new TreeWarnings();
        if (Module.Data.Image is { } image)
        {
            IsCycle = Ancestors().Contains(image);
            warnings.Register(image, this);
        }

        // The root is populated by the initial analysis. Only expandable children load on demand.
        if (parent != null && !IsCycle && Module.Data.CanExpand)
            Children = null;

        // Missing symbols are errors only on the edge that requested them.
        if ((Module.HasErrors || HasChildErrors) && parent?.Module.Data.Image is { } importer)
            warnings.Report(importer);
    }

    public ModuleTreeNode ParentModule { get; }
    internal bool IsCycle { get; }
    public DisplayModuleInfo ListEntry { get; }
    public DisplayModuleInfo Module { get; }
    public bool HasChildErrors => Module.HasChildErrors;
    internal DependencyResult Dependencies { get; private set; }
    internal bool ChildrenLoaded => Dependencies != null;

    // Null means undiscovered; an empty list is a leaf.
    public IReadOnlyList<ModuleTreeNode> Children { get; private set; } = [];

    [ObservableProperty]
    private bool isExpanded;

    [ObservableProperty]
    private bool isSelected;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && Children == null)
            expand?.Invoke(this);
    }

    internal void Populate(DependencyResult result, Func<Dependency, DisplayModuleInfo> addModule)
    {
        Children = result.Imports.Select(data => new ModuleTreeNode(addModule(data), this, data)).ToArray();
        Dependencies = result;
        OnPropertyChanged(nameof(Children));
    }

    private void MarkChildError() => Module.HasChildErrors = ListEntry.HasChildErrors = true;

    internal static ModuleTreeNode FindListEntry(IEnumerable<ModuleTreeNode> roots, DisplayModuleInfo entry) =>
        Traverse(roots).FirstOrDefault(node => node.ListEntry == entry && node.Module.HasErrors == entry.HasErrors);

    internal IEnumerable<PeSnapshot> Ancestors()
    {
        for (var node = ParentModule; node != null; node = node.ParentModule)
            yield return node.Module.Data.Image;
    }

    internal static IEnumerable<ModuleTreeNode> Traverse(IEnumerable<ModuleTreeNode> roots)
    {
        var pending = new Queue<ModuleTreeNode>(roots);
        while (pending.TryDequeue(out var node))
        {
            // Expand All visits only the nodes that existed before it started.
            foreach (var child in node.Children ?? [])
                pending.Enqueue(child);
            yield return node;
        }
    }
}
