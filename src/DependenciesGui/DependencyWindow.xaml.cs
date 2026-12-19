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
                node.HasChildErrors = true;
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
                    node.HasChildErrors = true;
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
    internal bool ChildrenLoaded { get; set; }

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

    [ObservableProperty]
    private bool hasChildErrors;

    partial void OnHasChildErrorsChanged(bool value)
    {
        if (value)
        {
            Module.Flags |= ModuleFlag.ChildrenError;
            ListEntry.Flags |= ModuleFlag.ChildrenError;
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
    private readonly Dictionary<ModuleListKey, DisplayModuleInfo> modules = new();
    private CancellationTokenSource refresh;
    private Dispatcher worker;
    private DependencyAnalysis analysis;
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
    }

    public void Dispose() => CancelAnalysis();

    private void CancelAnalysis()
    {
        refresh?.Cancel();
        refresh?.Dispose();
        refresh = null;
    }

    internal Task InitializeViewAsync()
    {
        CancelAnalysis();
        refresh = new CancellationTokenSource();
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
        MainWindow.RunWithLoadingScreenAsync(() => PopulateTreeAsync(node, RecursiveDepth));

    private async Task PopulateTreeAsync(ModuleTreeViewItem start, int depth)
    {
        var token = refresh.Token;
        var path = start?.Module.Filepath ?? filename;
        StatusBarMessage = $"Analyzing {path}";
        try
        {
            if (start == null)
            {
                var folders = CustomSearchFolders.ToArray();
                var directory = WorkingDirectory;
                worker = await AnalysisThread;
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

            var image = start.Module.Data.Image;
            var nodes = new Dictionary<PeSnapshot, ModuleTreeViewItem> { [image] = start };
            var results = analysis.Analyze(image, depth, start.Ancestors().ToArray(), token);
            var error = await RunAnalysisAsync(results,
                result => Dispatcher.InvokeAsync(() => PopulateChildren(nodes, result), DispatcherPriority.Background, token).Task,
                token);

            if (!token.IsCancellationRequested)
                SetAnalysisStatus(path, error);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A refresh superseded this request.
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                SetAnalysisStatus(path, ex.Message);
        }
    }

    private void SetAnalysisStatus(string path, string error) =>
        StatusBarMessage = error == null ? $"Loaded {path}." : $"Incomplete analysis of {path}. {error}";

    internal static async Task<string> RunAnalysisAsync(IEnumerable<DependencyResult> results,
        Func<DependencyResult, Task> display, CancellationToken token)
    {
        // Yield between modules so the dispatcher can keep the loading screen animated.
        var worker = await AnalysisThread;
        using var walk = results.GetEnumerator();
        string error = null;
        while (await worker.InvokeAsync(walk.MoveNext, DispatcherPriority.Normal, token))
        {
            error ??= walk.Current.Error;
            await display(walk.Current);
        }
        return error;
    }

    private void PopulateChildren(Dictionary<PeSnapshot, ModuleTreeViewItem> nodes, DependencyResult result)
    {
        var parent = nodes[result.Image];
        PopulateChildren(parent, result);

        // Match the worker's first occurrence of each image without rebuilding open branches.
        foreach (ModuleTreeViewItem child in parent.Items)
        {
            if (child.Module.Data.Image is { } image)
                nodes.TryAdd(image, child);
        }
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

        parent.Expanded -= ExpandOnDemand;
        parent.Items.Clear();
        parent.Module.Dependencies = parent.ListEntry.Dependencies = result;
        foreach (var data in imports)
        {
            var node = new ModuleTreeViewItem(AddModule(data), parent, data);
            parent.Items.Add(node);
            if ((data.Imports.Count > 0 || data.IsClr) && !node.IsCycle)
            {
                // Keep unvisited and repeated branches available for manual expansion.
                node.Items.Add(new TreeViewItem { IsEnabled = false });
                node.Expanded += ExpandOnDemand;
            }
        }
        ModulesList.RefreshFilter();
        parent.ChildrenLoaded = true;
    }

    // A single lookup never calls back into WPF. Wait for it before accepting more input.
    private DependencyResult GetDependencies(PeSnapshot image) =>
        worker.Invoke(() => analysis.GetDependencies(image));

    private void ExpandOnDemand(object sender, RoutedEventArgs e)
    {
        if (sender is not ModuleTreeViewItem node || node != e.OriginalSource)
            return;

        try
        {
            var result = GetDependencies(node.Module.Data.Image);
            PopulateChildren(node, result);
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
        if (e.NewValue is not ModuleTreeViewItem node)
        {
            UpdateLists(null);
            return;
        }

        UpdateLists(node.Module, node.ParentModule?.Module);
    }

    private void UpdateLists(DisplayModuleInfo selected, DisplayModuleInfo parent = null)
    {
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
            ShowImports(selected);
    }

    private void ShowImports(DisplayModuleInfo selected)
    {
        if (selected.Dependencies == null)
        {
            selected.Dependencies = GetDependencies(selected.Data.Image);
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
        // Expanding a node populates its children synchronously. Only expand the original nodes.
        foreach (var node in EnumerateNodes().ToArray())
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
