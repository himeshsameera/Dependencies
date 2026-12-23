using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.Properties;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Dependencies;

[INotifyPropertyChanged]
public sealed partial class DependencyWindow : TabItem
{
    private readonly string filename;
    private readonly Dictionary<DependencyKey, DisplayModuleInfo> modules = [];
    private DependencyGraph analysis;
    private DisplayModuleInfo symbolSource;
    private bool warnedAboutAppV;

    [ObservableProperty]
    private string statusBarMessage;

    public ItemCollection Modules => ModulesList.Items;
    public ObservableCollection<ModuleTreeNode> Roots { get; } = [];
    public string WorkingDirectory { get; set; }
    public List<string> CustomSearchFolders { get; set; } = [];

    public DependencyWindow(string filename)
    {
        InitializeComponent();
        ResizeElemGrid.DataContext = this;
        DllTreeView.SelectedItemChanged += OnSymbolSourceChanged;
        DllTreeView.GotKeyboardFocus += OnSymbolSourceChanged;
        ModulesList.SelectionChanged += OnSymbolSourceChanged;
        ModulesList.GotKeyboardFocus += OnSymbolSourceChanged;
        this.filename = Path.GetFullPath(filename);
        Header = Path.GetFileName(filename);
        WorkingDirectory = Path.GetDirectoryName(this.filename);
    }

    internal async Task InitializeViewAsync()
    {
        analysis = null;
        warnedAboutAppV = false;
        modules.Clear();
        Modules.Clear();
        Roots.Clear();
        UpdateLists(null);

        var depth = Settings.Default.RecursiveAnalysisByDefault ? RecursiveDepth : 1;
        var root = await OpenRootAsync();
        if (root != null)
            await PopulateTreeAsync(root, depth);
    }

    private async Task<ModuleTreeNode> OpenRootAsync()
    {
        StatusBarMessage = $"Analyzing {filename}";
        try
        {
            var folders = CustomSearchFolders;
            var directory = WorkingDirectory;
            analysis = await Task.Run(() => DependencyGraph.Open(filename, folders, directory));
            if (analysis == null)
            {
                StatusBarMessage = File.Exists(filename)
                    ? $"{filename} is not a valid PE-COFF file." : $"{filename} is not present on disk.";
                MessageBox.Show(StatusBarMessage, "Invalid PE");
                return null;
            }

            var root = new ModuleTreeNode(AddModule(analysis.Root), expand: ExpandOnDemand) { IsExpanded = true };
            Roots.Add(root);
            return root;
        }
        catch (Exception ex)
        {
            SetAnalysisStatus(filename, ex.Message);
            return null;
        }
    }

    private DisplayModuleInfo AddModule(Dependency data)
    {
        var key = data.Key;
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
        ? DependencyGraph.UnlimitedDepth : Math.Max(1, Settings.Default.TreeDepth);

    private static bool CanAnalyze(ModuleTreeNode node) => node?.Module.Data.Image != null && !node.IsCycle;

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private Task RecursiveAnalysisAsync(ModuleTreeNode node) =>
        MainWindow.RunWithProgressAsync(() => PopulateTreeAsync(node, RecursiveDepth));

    private async Task PopulateTreeAsync(ModuleTreeNode start, int depth)
    {
        var path = start.Module.Filepath;
        StatusBarMessage = $"Analyzing {path}";
        try
        {
            var image = start.Module.Data.Image;
            var ancestors = start.Ancestors().ToArray();
            var results = await Task.Run(() => analysis.Analyze(image, depth, ancestors).ToArray());
            ApplyResults(start, results);
        }
        catch (Exception ex)
        {
            SetAnalysisStatus(path, ex.Message);
        }
    }

    private void SetAnalysisStatus(string path, string error) =>
        StatusBarMessage = error == null ? $"Loaded {path}." : $"Incomplete analysis of {path}. {error}";

    private void ApplyResults(ModuleTreeNode start, IEnumerable<DependencyResult> results)
    {
        // The graph visits each file once per walk. Populate the matching node
        // within this branch, leaving other occurrences available for expansion.
        var nodes = new Dictionary<PeSnapshot, ModuleTreeNode> { [start.Module.Data.Image] = start };
        string error = null;
        foreach (var result in results)
        {
            error ??= result.Error;
            var parent = nodes[result.Image];
            PopulateChildren(parent, result);
            foreach (var child in parent.Children)
            {
                if (child.Module.Data.Image is { } image)
                    nodes.TryAdd(image, child);
            }
        }
        ModulesList.RefreshView();
        SetAnalysisStatus(start.Module.Filepath, error);
    }

    private void PopulateChildren(ModuleTreeNode parent, DependencyResult result)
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

        parent.Populate(result, AddModule);
    }

    private void ExpandOnDemand(ModuleTreeNode node)
    {
        try
        {
            var result = analysis.GetDependencies(node.Module.Data.Image);
            PopulateChildren(node, result);
            ModulesList.RefreshView();
            SetAnalysisStatus(node.Module.Filepath, result.Error);
        }
        catch (Exception ex)
        {
            node.IsExpanded = false;
            SetAnalysisStatus(node.Module.Filepath, ex.Message);
        }
    }

    private void OnSymbolSourceChanged(object sender, RoutedEventArgs e)
    {
        if (analysis == null)
            return;

        // Both views retain their selection. Returning focus to the same row must
        // restore its symbols without expanding the tree or changing the module list.
        var selected = ModulesList.SelectedItem as DisplayModuleInfo;
        if (DllTreeView.SelectedItem is ModuleTreeNode node && (sender == DllTreeView || selected == null))
            UpdateLists(node.Module, node.ParentModule?.Dependencies);
        else
            UpdateLists(selected);
    }

    private void UpdateLists(DisplayModuleInfo selected, DependencyResult parent = null)
    {
        if (symbolSource == selected)
            return;
        symbolSource = selected;
        if (selected == null)
            ExportList.Items.Clear();
        else
            ExportList.SetExports(selected.Data.Image?.Exports ?? []);

        if (parent != null)
            ImportList.SetImports(parent, selected.Data);
        else if (selected?.Data.Image is { Imports.Count: > 0 } image)
            ImportList.SetImports(analysis.GetDependencies(image));
        else
            ImportList.Items.Clear();
    }

    [RelayCommand]
    private void ExpandAllNodes() => SetExpanded(true);

    [RelayCommand]
    private void CollapseAllNodes() => SetExpanded(false);

    private void SetExpanded(bool expanded)
    {
        foreach (var node in ModuleTreeNode.Traverse(Roots))
        {
            if (node.Children is not { Count: 0 })
                node.IsExpanded = expanded;
        }
    }

    [RelayCommand]
    private void FindModuleInTree(DisplayModuleInfo module)
    {
        var node = ModuleTreeNode.FindListEntry(Roots, module);
        if (node == null)
            return;

        for (var parent = node.ParentModule; parent != null; parent = parent.ParentModule)
            parent.IsExpanded = true;

        node.IsSelected = true;
        // Realize newly expanded containers before the tree forwards focus to its selection.
        DllTreeView.UpdateLayout();
        DllTreeView.Focus();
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
