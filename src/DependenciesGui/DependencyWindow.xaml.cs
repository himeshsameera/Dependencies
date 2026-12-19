using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.Properties;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Dependencies;

public sealed class ModuleTreeViewItem : TreeViewItem
{
    // One snapshot per resolved file in this tree, even when several import names share a host.
    private sealed class TreeWarnings
    {
        private readonly Dictionary<PeSnapshot, List<ModuleTreeViewItem>> waiting = [];
        private readonly HashSet<PeSnapshot> warned = [];

        public void Register(ModuleTreeViewItem node)
        {
            if (node.Module.Data.Image is not { } image)
                return;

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

            // Queue each file once, including when two DLLs depend on each other.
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

    internal ModuleTreeViewItem(DisplayModuleInfo listEntry, ModuleTreeViewItem parent = null, ModuleData import = null)
    {
        ListEntry = listEntry;
        ParentModule = parent;

        Module = new DisplayModuleInfo(import ?? listEntry.Data);
        Header = DataContext = Module;
        warnings = parent?.warnings ?? new TreeWarnings();
        warnings.Register(this);

        // A missing export affects only the importer that requested it. Share the
        // warning from that importer upwards, keeping this import's error local.
        if ((Module.HasErrors || HasChildErrors) && parent?.Module.Data.Image is { } importer)
            warnings.Report(importer);
    }

    public ModuleTreeViewItem ParentModule { get; }
    public DisplayModuleInfo ListEntry { get; }
    public DisplayModuleInfo Module { get; }
    public bool HasChildErrors => Module.HasChildErrors;
    internal bool ChildrenLoaded => Module.Dependencies != null;

    internal static ModuleTreeViewItem FindListEntry(IEnumerable<ModuleTreeViewItem> nodes, DisplayModuleInfo entry)
    {
        // The list can already reflect an error from a branch that has not been expanded yet.
        ModuleTreeViewItem fallback = null;
        foreach (var node in nodes)
        {
            if (node.ListEntry != entry)
                continue;
            if (node.Module.HasErrors == entry.HasErrors)
                return node;
            fallback ??= node;
        }
        return fallback;
    }

    private void MarkChildError()
    {
        Module.Flags |= ModuleFlag.ChildrenError;
        ListEntry.Flags |= ModuleFlag.ChildrenError;
    }

    internal IEnumerable<PeSnapshot> Ancestors()
    {
        for (var node = ParentModule; node != null; node = node.ParentModule)
            yield return node.Module.Data.Image;
    }

    internal bool IsCycle => Ancestors().Contains(Module.Data.Image);
}

[INotifyPropertyChanged]
public sealed partial class DependencyWindow : TabItem
{
    private readonly string filename;
    private readonly Dictionary<ModuleListKey, DisplayModuleInfo> modules = [];
    private DependencyAnalysis analysis;
    private bool warnedAboutAppV;

    [ObservableProperty]
    private string statusBarMessage;

    public ItemCollection Modules => ModulesList.Items;
    public string WorkingDirectory { get; set; }
    public List<string> CustomSearchFolders { get; set; } = [];

    public DependencyWindow(string filename)
    {
        InitializeComponent();
        ResizeElemGrid.DataContext = this;
        this.filename = Path.GetFullPath(filename);
        Header = new CustomHeaderViewModel(Path.GetFileName(filename));
        WorkingDirectory = Path.GetDirectoryName(this.filename);
    }

    internal Task InitializeViewAsync()
    {
        analysis = null;
        warnedAboutAppV = false;
        modules.Clear();
        Modules.Clear();
        DllTreeView.Items.Clear();
        UpdateLists(null);
        return PopulateTreeAsync(null, Settings.Default.RecursiveAnalysisByDefault ? RecursiveDepth : 1);
    }

    private DisplayModuleInfo AddModule(ModuleData data)
    {
        var key = data.ListKey;
        if (!modules.TryGetValue(key, out var module))
        {
            module = new DisplayModuleInfo(data);
            modules.Add(key, module);
            Modules.Add(module);
        }
        else
        {
            module.IncludeImport(data);
        }
        return module;
    }

    private static int RecursiveDepth => Settings.Default.InfiniteDepth
        ? DependencyTraversal.UnlimitedDepth : Math.Max(1, Settings.Default.TreeDepth);

    private static bool CanAnalyze(ModuleTreeViewItem node) => node?.Module.Data.Image != null && !node.IsCycle;

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private Task RecursiveAnalysisAsync(ModuleTreeViewItem node) =>
        MainWindow.RunWithProgressAsync(() => PopulateTreeAsync(node, RecursiveDepth));

    private async Task PopulateTreeAsync(ModuleTreeViewItem start, int depth)
    {
        var path = start?.Module.Filepath ?? filename;
        StatusBarMessage = $"Analyzing {path}";
        try
        {
            if (start == null)
            {
                var folders = CustomSearchFolders;
                var directory = WorkingDirectory;
                analysis = await Task.Run(() => DependencyAnalysis.Open(filename, folders, directory));
                if (analysis == null)
                {
                    StatusBarMessage = File.Exists(filename)
                        ? $"{filename} is not a valid PE-COFF file." : $"{filename} is not present on disk.";
                    MessageBox.Show(StatusBarMessage, "Invalid PE");
                    return;
                }

                start = new ModuleTreeViewItem(AddModule(analysis.Root)) { IsExpanded = true };
                DllTreeView.Items.Add(start);
            }

            var image = start.Module.Data.Image;
            var ancestors = start.Ancestors().ToArray();
            var results = await Task.Run(() => analysis.Analyze(image, depth, ancestors));
            ApplyResults(start, results);
        }
        catch (Exception ex)
        {
            SetAnalysisStatus(path, ex.Message);
        }
    }

    private void SetAnalysisStatus(string path, string error) =>
        StatusBarMessage = error == null ? $"Loaded {path}." : $"Incomplete analysis of {path}. {error}";

    private void ApplyResults(ModuleTreeViewItem start, IEnumerable<DependencyResult> results)
    {
        // The walk visits parents first and only expands the first occurrence of each image.
        var nodes = new Dictionary<PeSnapshot, ModuleTreeViewItem> { [start.Module.Data.Image] = start };
        string error = null;
        foreach (var result in results)
        {
            error ??= result.Error;
            var parent = nodes[result.Image];
            PopulateChildren(parent, result);
            foreach (ModuleTreeViewItem child in parent.Items)
            {
                if (child.Module.Data.Image is { } image)
                    nodes.TryAdd(image, child);
            }
        }
        ModulesList.RefreshFilter();
        SetAnalysisStatus(start.Module.Filepath, error);
    }

    private void PopulateChildren(ModuleTreeViewItem parent, DependencyResult result)
    {
        if (parent.ChildrenLoaded)
            return;

        var imports = result.Imports;
        if (!warnedAboutAppV && imports.Any(module =>
            module.Name.Equals("AppvIsvSubsystems32.dll", StringComparison.OrdinalIgnoreCase) ||
            module.Name.Equals("AppvIsvSubsystems64.dll", StringComparison.OrdinalIgnoreCase)))
        {
            warnedAboutAppV = true;
            MessageBox.Show("This binary uses App-V. Its virtual search directories and PATH can affect the results.",
                "App-V ISV disclaimer");
        }

        parent.Items.Clear();
        foreach (var data in imports)
        {
            var node = new ModuleTreeViewItem(AddModule(data), parent, data);
            parent.Items.Add(node);
            if (data.CanExpand && !node.IsCycle)
            {
                // Keep unvisited and repeated branches available for manual expansion.
                node.Items.Add(new TreeViewItem { IsEnabled = false });
                node.Expanded += ExpandOnDemand;
            }
        }
        parent.Expanded -= ExpandOnDemand;
        parent.Module.Dependencies = parent.ListEntry.Dependencies = result;
    }

    private void ExpandOnDemand(object sender, RoutedEventArgs e)
    {
        if (sender is not ModuleTreeViewItem node || node != e.OriginalSource)
            return;

        try
        {
            var result = analysis.GetDependencies(node.Module.Data.Image);
            PopulateChildren(node, result);
            ModulesList.RefreshFilter();
            SetAnalysisStatus(node.Module.Filepath, result.Error);
        }
        catch (Exception ex)
        {
            SetAnalysisStatus(node.Module.Filepath, ex.Message);
        }
    }

    private void OnModuleViewSelectedItemChanged(object sender, MouseButtonEventArgs e)
    {
        if (ModulesList.SelectedItem is DisplayModuleInfo selected)
            UpdateLists(selected);
    }

    private void OnTreeViewSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        var node = e.NewValue as ModuleTreeViewItem;
        if (node?.ParentModule is { } parent)
            UpdateLists(node.Module, parent.Module.Dependencies);
        else
            UpdateLists(node?.ListEntry);
    }

    private void UpdateLists(DisplayModuleInfo selected, DependencyResult parent = null)
    {
        ImportList.Items.Clear();
        if (selected == null)
        {
            ExportList.Items.Clear();
            return;
        }

        ExportList.SetExports(selected.Data.Exports);
        if (parent != null)
            ImportList.SetImports(selected.Data, parent);
        else if (selected.Data.Imports.Count > 0)
            ShowImports(selected);
    }

    private void ShowImports(DisplayModuleInfo selected)
    {
        if (selected.Dependencies == null)
        {
            selected.Dependencies = analysis.GetDependencies(selected.Data.Image);
            foreach (var module in selected.Dependencies.ListedNativeImports)
                AddModule(module);
            ModulesList.RefreshFilter();
        }
        ImportList.SetRootImports(selected.Dependencies);
    }

    [RelayCommand]
    private void ExpandAllNodes() => SetExpanded(true);

    [RelayCommand]
    private void CollapseAllNodes() => SetExpanded(false);

    private void SetExpanded(bool expanded)
    {
        foreach (var node in EnumerateNodes())
            node.IsExpanded = expanded;
    }

    private IEnumerable<ModuleTreeViewItem> EnumerateNodes()
    {
        var pending = new Queue<ModuleTreeViewItem>(DllTreeView.Items.OfType<ModuleTreeViewItem>());
        while (pending.TryDequeue(out var node))
        {
            // Queue existing children before the caller can expand this node and add more.
            foreach (var child in node.Items.OfType<ModuleTreeViewItem>())
                pending.Enqueue(child);
            yield return node;
        }
    }

    [RelayCommand]
    private void FindModuleInTree(DisplayModuleInfo module)
    {
        var node = ModuleTreeViewItem.FindListEntry(EnumerateNodes(), module);
        if (node == null)
            return;

        for (var parent = node.ParentModule; parent != null; parent = parent.ParentModule)
            parent.IsExpanded = true;

        node.IsSelected = true;
        node.BringIntoView();
        node.Focus();
    }

    [RelayCommand]
    private void FindModuleInList(DisplayModuleInfo module)
    {
        if (module == null)
            return;

        ModulesList.SelectedItem = module;
        ModulesList.ScrollIntoView(module);
    }

    [RelayCommand]
    private void ConfigureSearchOrder() => new ModuleSearchOrder(modules.Values) { Owner = Window.GetWindow(this) }.ShowDialog();
}
