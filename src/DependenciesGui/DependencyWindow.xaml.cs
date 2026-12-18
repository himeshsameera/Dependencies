using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.Properties;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Dependencies;

[INotifyPropertyChanged]
public sealed partial class ModuleTreeViewItem : TreeViewItem
{
    internal ModuleTreeViewItem(DisplayModuleInfo listEntry, ModuleTreeViewItem parent = null, ModuleData import = null)
    {
        ListEntry = listEntry;
        ParentModule = parent;

        // A required import takes precedence in the shared list, but only on its own branch in the tree.
        Module = listEntry;
        if (import?.Flags.HasFlag(ModuleFlag.NotFound) == true)
        {
            if (import.Flags.HasFlag(ModuleFlag.DelayLoad))
                Module = new DisplayModuleInfo(import);
            else
                listEntry.Flags &= ~ModuleFlag.DelayLoad;
        }

        Header = DataContext = Module;
        if (Module.HasErrors && parent != null)
            parent.HasChildErrors = true;
    }

    public ModuleTreeViewItem ParentModule { get; }
    public DisplayModuleInfo ListEntry { get; }
    public DisplayModuleInfo Module { get; }
    internal bool ChildrenLoaded { get; set; }

    internal bool MatchesListEntry(DisplayModuleInfo entry) => ListEntry == entry && Module.HasErrors == entry.HasErrors;

    [ObservableProperty]
    private bool hasChildErrors;

    partial void OnHasChildErrorsChanged(bool value)
    {
        if (value)
        {
            Module.Flags |= ModuleFlag.ChildrenError;
            if (ParentModule != null)
                ParentModule.HasChildErrors = true;
        }
    }

    internal IEnumerable<PeSnapshot> Ancestors()
    {
        for (var node = ParentModule; node != null; node = node.ParentModule)
            yield return node.Module.Data.Image;
    }

    internal bool IsCycle => Ancestors().Contains(Module.Data.Image);
}

[INotifyPropertyChanged]
public sealed partial class DependencyWindow : TabItem, IDisposable
{
    private static readonly Task<Dispatcher> AnalysisThread = StartAnalysisThread();
    private readonly string filename;
    private readonly Dictionary<ModuleCacheKey, DisplayModuleInfo> modules = new();
    private CancellationTokenSource refresh;
    private DependencyAnalysis analysis;
    private int selectionVersion;
    private bool warnedAboutAppV;

    [ObservableProperty]
    private string statusBarMessage;

    public ItemCollection Modules => ModulesList.Items;
    public string WorkingDirectory { get; set; }
    public List<string> CustomSearchFolders { get; set; } = [];

    // Serialize all tabs, expansion requests and module lookups on one background thread.
    private static Task<Dispatcher> StartAnalysisThread()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        })
        { IsBackground = true, Name = "Dependency analysis" }.Start();
        return ready.Task;
    }

    public DependencyWindow(string filename)
    {
        InitializeComponent();
        ResizeElemGrid.DataContext = this;
        this.filename = Path.GetFullPath(filename);
        Header = new CustomHeaderViewModel(Path.GetFileName(filename));
        WorkingDirectory = Path.GetDirectoryName(this.filename);
        InitializeView();
    }

    public void Dispose() => CancelAnalysis();

    private void CancelAnalysis()
    {
        refresh?.Cancel();
        refresh?.Dispose();
        refresh = null;
    }

    public void InitializeView()
    {
        CancelAnalysis();
        refresh = new CancellationTokenSource();
        analysis = null;
        warnedAboutAppV = false;
        modules.Clear();
        Modules.Clear();
        DllTreeView.Items.Clear();
        UpdateLists(null);
        _ = PopulateTreeAsync(null, Settings.Default.RecursiveAnalysisByDefault ? RecursiveDepth : 1);
    }

    private DisplayModuleInfo AddModule(ModuleData data)
    {
        var key = new ModuleCacheKey(data.Name, data.Filepath);
        if (!modules.TryGetValue(key, out var module))
        {
            module = new DisplayModuleInfo(data);
            modules.Add(key, module);
            Modules.Add(module);
        }
        else
        {
            module.Flags |= data.Flags & ModuleFlag.MissingImports;
        }
        return module;
    }

    private static int RecursiveDepth => Settings.Default.InfiniteDepth
        ? DependencyTraversal.UnlimitedDepth : Math.Max(1, Settings.Default.TreeDepth);

    private static bool CanAnalyze(ModuleTreeViewItem node) => node?.Module.Data.Image != null && !node.IsCycle;

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private Task RecursiveAnalysisAsync(ModuleTreeViewItem node) => PopulateTreeAsync(node, RecursiveDepth);

    private async Task PopulateTreeAsync(ModuleTreeViewItem start, int depth)
    {
        var token = refresh.Token;
        var path = start?.Module.Filepath ?? filename;
        StatusBarMessage = $"Analyzing {path}";
        try
        {
            var worker = await AnalysisThread;
            if (start == null)
            {
                var folders = CustomSearchFolders.ToArray();
                var directory = WorkingDirectory;
                var opened = await worker.InvokeAsync(() => DependencyAnalysis.Open(filename, folders, directory),
                    DispatcherPriority.Normal, token);
                token.ThrowIfCancellationRequested();
                if (opened == null)
                {
                    StatusBarMessage = File.Exists(filename)
                        ? $"{filename} is not a valid PE-COFF file." : $"{filename} is not present on disk.";
                    MessageBox.Show(StatusBarMessage, "Invalid PE");
                    return;
                }

                analysis = opened;
                start = new ModuleTreeViewItem(AddModule(opened.Root)) { IsExpanded = true };
                DllTreeView.Items.Add(start);
            }

            var current = analysis;
            var image = start.Module.Data.Image;
            var ancestors = start.Ancestors().ToArray();
            var nodes = new Dictionary<PeSnapshot, ModuleTreeViewItem> { [image] = start };
            string error = null;
            await worker.InvokeAsync(() =>
            {
                foreach (var result in current.Analyze(image, depth, ancestors, token))
                {
                    error ??= result.Error;
                    // Keep the walk on the worker. Only touch WPF controls on their dispatcher.
                    Dispatcher.Invoke(() => PopulateChildren(nodes, result), DispatcherPriority.Background, token);
                }
            }, DispatcherPriority.Normal, token);

            if (!token.IsCancellationRequested)
                StatusBarMessage = error == null ? $"Loaded {path}." : $"Incomplete analysis of {path}. {error}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A refresh superseded this request.
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                StatusBarMessage = $"Incomplete analysis of {path}. {ex.Message}";
        }
    }

    private void PopulateChildren(Dictionary<PeSnapshot, ModuleTreeViewItem> nodes, DependencyResult result)
    {
        var parent = nodes[result.Image];
        var imports = result.Imports;
        if (!warnedAboutAppV && (imports.ContainsKey("AppvIsvSubsystems32.dll") || imports.ContainsKey("AppvIsvSubsystems64.dll")))
        {
            warnedAboutAppV = true;
            MessageBox.Show("This binary uses App-V. Its virtual search directories and PATH can affect the results.",
                "App-V ISV disclaimer");
        }

        if (!parent.ChildrenLoaded)
        {
            parent.Expanded -= ExpandOnDemand;
            parent.Items.Clear();
            parent.Module.Dependencies = result;
            foreach (var data in imports.Values)
            {
                var node = new ModuleTreeViewItem(AddModule(data), parent, data);
                parent.Items.Add(node);
                if ((data.Imports.Count > 0 || data.IsClr) && !node.IsCycle)
                {
                    // Keep unvisited and repeated branches available for manual expansion.
                    node.Items.Add(new TreeViewItem());
                    node.Expanded += ExpandOnDemand;
                }
            }
            parent.ChildrenLoaded = true;
        }

        // Match the worker's first occurrence of each image without rebuilding open branches.
        foreach (ModuleTreeViewItem child in parent.Items)
        {
            if (child.Module.Data.Image is { } image)
                nodes.TryAdd(image, child);
        }
    }

    private void ExpandOnDemand(object sender, RoutedEventArgs e)
    {
        if (sender is ModuleTreeViewItem node && node == e.OriginalSource)
        {
            node.Expanded -= ExpandOnDemand;
            _ = PopulateTreeAsync(node, 1);
        }
    }

    private void OnModuleViewSelectedItemChanged(object sender, MouseButtonEventArgs e)
    {
        if (ModulesList.SelectedItem is DisplayModuleInfo selected)
            UpdateLists(selected);
    }

    private void OnTreeViewSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not ModuleTreeViewItem node)
        {
            UpdateLists(null);
            return;
        }

        UpdateLists(node.Module, node.ParentModule?.Module);
    }

    private void UpdateLists(DisplayModuleInfo selected, DisplayModuleInfo parent = null)
    {
        var version = ++selectionVersion;
        ImportList.Items.Clear();
        if (selected == null)
        {
            ExportList.Items.Clear();
            return;
        }

        ExportList.SetExports(selected.Data.Exports);
        if (parent != null)
            ImportList.SetImports(selected.Data, parent.Dependencies);
        else if (selected.Data.Imports.Count > 0)
            _ = ShowImportsAsync(selected, version);
    }

    private async Task ShowImportsAsync(DisplayModuleInfo selected, int version)
    {
        if (selected.Dependencies == null)
        {
            var current = analysis;
            var token = refresh.Token;
            try
            {
                var worker = await AnalysisThread;
                var result = await worker.InvokeAsync(() => current.GetDependencies(selected.Data.Image),
                    DispatcherPriority.Normal, token);
                if (token.IsCancellationRequested || version != selectionVersion)
                    return;

                selected.Dependencies = result;
                foreach (var dll in selected.Data.Imports)
                {
                    if (result.Imports.TryGetValue(dll.Name, out var module) && module.Filepath != null)
                        AddModule(module);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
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
        while (pending.Count > 0)
        {
            var node = pending.Dequeue();
            yield return node;
            foreach (var child in node.Items.OfType<ModuleTreeViewItem>())
                pending.Enqueue(child);
        }
    }

    [RelayCommand]
    private void FindModuleInTree(DisplayModuleInfo module)
    {
        var node = EnumerateNodes().FirstOrDefault(item => item.MatchesListEntry(module));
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
