using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.ClrPh;
using Dependencies.Properties;

namespace Dependencies;

[INotifyPropertyChanged]
public partial class ModuleTreeViewItem : TreeViewItem
{
    internal ModuleTreeViewItem(DisplayModuleInfo module, ModuleTreeViewItem parent = null)
    {
        Module = module;
        ParentModule = parent;
        Header = DataContext = module;
        if (module.HasErrors && parent != null)
            parent.HasChildErrors = true;
    }

    public ModuleTreeViewItem ParentModule { get; }
    public DisplayModuleInfo Module { get; }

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

    internal bool IsRecursive()
    {
        for (var node = ParentModule; node != null; node = node.ParentModule)
        {
            if (string.Equals(node.Module.Filepath, Module.Filepath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

[INotifyPropertyChanged]
public partial class DependencyWindow : TabItem
{
    private readonly string filename;
    private readonly Dictionary<ModuleCacheKey, DisplayModuleInfo> modules = new();
    private DependencyAnalysis analysis;
    private DisplayModuleInfo rootModule;
    private Dictionary<string, ModuleData> rootImports;
    private bool warnedAboutAppV;
    private readonly BinaryCache cache;

    [ObservableProperty]
    private string statusBarMessage;

    public ItemCollection Modules => ModulesList.Items;
    public string WorkingDirectory { get; set; }
    public List<string> CustomSearchFolders { get; set; } = [];

    public DependencyWindow(string filename, BinaryCache cache)
    {
        InitializeComponent();
        this.cache = cache;
        ResizeElemGrid.DataContext = this;
        this.filename = Path.GetFullPath(filename);
        Header = new CustomHeaderViewModel(Path.GetFileName(filename));
        WorkingDirectory = Path.GetDirectoryName(this.filename);
        InitializeView();
    }

    public void InitializeView()
    {
        using var root = cache.GetBinary(filename);
        if (root.Module is not { } pe)
        {
            StatusBarMessage = File.Exists(filename)
                ? $"{filename} is not a valid PE-COFF file." : $"{filename} is not present on disk.";
            MessageBox.Show(StatusBarMessage, "Invalid PE");
            return;
        }

        analysis = new DependencyAnalysis(cache, pe, CustomSearchFolders, WorkingDirectory);
        warnedAboutAppV = false;
        modules.Clear();
        Modules.Clear();
        DllTreeView.Items.Clear();
        UpdateLists(null);

        var flags = analysis.HasManifestError ? ModuleFlag.SXSManifestError : ModuleFlag.NoFlag;
        rootModule = AddModule(new ModuleData(Path.GetFileName(filename), pe, ModuleSearchStrategy.ROOT, flags));
        rootImports = null;
        _ = PopulateTreeAsync();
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

    internal ModuleData LoadImport(PeImportDll dll, ModuleData importer)
    {
        if (importer == rootModule.Data && rootImports != null)
            return rootImports.TryGetValue(dll.Name, out var module) ? module : null;

        var data = analysis.ResolveImport(dll.Name, dll.IsDelayLoad(), importer.Filepath);
        return data?.Filepath == null ? data : AddModule(data).Data;
    }

    private async Task PopulateTreeAsync(ModuleTreeViewItem parent = null, int depth = 0)
    {
        var current = analysis;
        var image = (parent?.Module ?? rootModule).Data;
        StatusBarMessage = $"Analyzing {image.Filepath}";
        Dictionary<string, ModuleData> imports = new(StringComparer.OrdinalIgnoreCase);
        string error = null;
        try
        {
            await Task.Run(() => current.CollectDependencies(image, imports));
        }
        catch (Exception ex)
        {
            // Keep native imports already found if reading CLR metadata fails.
            error = ex.Message;
        }

        // A refresh may have started a new analysis while this worker was running.
        if (current != analysis)
            return;

        if (!warnedAboutAppV && (imports.ContainsKey("AppvIsvSubsystems32.dll") || imports.ContainsKey("AppvIsvSubsystems64.dll")))
        {
            warnedAboutAppV = true;
            MessageBox.Show("This binary uses App-V. Its virtual search directories and PATH can affect the results.",
                "App-V ISV disclaimer");
        }

        if (parent == null)
        {
            rootImports = imports;
            parent = new ModuleTreeViewItem(rootModule);
            DllTreeView.Items.Add(parent);
            parent.IsExpanded = true;
        }
        else
        {
            parent.Items.Clear();
        }

        foreach (var data in imports.Values)
        {
            bool first = !modules.ContainsKey(new ModuleCacheKey(data.Name, data.Filepath));
            var node = new ModuleTreeViewItem(AddModule(data), parent);
            parent.Items.Add(node);

            if (node.IsRecursive() || (data.Imports.Count == 0 && !data.IsClr))
                continue;

            bool recurse = Settings.Default.TreeBuildBehaviour switch
            {
                nameof(TreeBuildMode.Recursive) => true,
                nameof(TreeBuildMode.RecursiveOnlyOnDirectImports) => (data.Flags & (ModuleFlag.ApiSet | ModuleFlag.DelayLoad)) == 0,
                _ => false
            };

            // A placeholder keeps the expander visible until the first expansion.
            node.Items.Add(new TreeViewItem());
            if (first && recurse && depth < Settings.Default.TreeDepth)
                _ = PopulateTreeAsync(node, depth + 1);
            else
                node.Expanded += ExpandOnDemand;
        }
        StatusBarMessage = error == null ? $"Loaded {image.Filepath}." : $"Incomplete analysis of {image.Filepath}. {error}";
    }

    private void ExpandOnDemand(object sender, RoutedEventArgs e)
    {
        if (sender is ModuleTreeViewItem node && node == e.OriginalSource)
        {
            node.Expanded -= ExpandOnDemand;
            _ = PopulateTreeAsync(node);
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

        if (node.Module.Filepath is { } path && !File.Exists(path))
        {
            MessageBox.Show($"Could not find {path} on disk. Refresh the window with F5.");
            UpdateLists(null);
            return;
        }

        UpdateLists(node.Module, node.ParentModule?.Module);
    }

    private void UpdateLists(DisplayModuleInfo selected, DisplayModuleInfo parent = null)
    {
        if (selected == null)
        {
            ImportList.Items.Clear();
            ExportList.Items.Clear();
            return;
        }

        if (parent == null)
            ImportList.SetRootImports(selected.Data, this);
        else
            ImportList.SetImports(selected.Data, parent.Data);

        ExportList.SetExports(selected.Data.Exports);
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
        var node = EnumerateNodes().FirstOrDefault(item => item.Module == module);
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
