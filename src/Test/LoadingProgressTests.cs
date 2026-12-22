using Dependencies.Properties;
using NUnit.Framework;
using System.Collections.Specialized;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Dependencies.Test;

[TestFixture]
[NonParallelizable]
public sealed class LoadingProgressTests
{
    [Test]
    [RequiresThread(ApartmentState.STA)]
    public async Task LoadingBlocksInputUntilAnalysisCompletesAndExpansionIsSynchronous()
    {
        // Run a WPF dispatcher without showing windows or updating the user's recent files.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var test = app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                app.Resources["BooleanToVisibility"] = new BooleanToVisibilityConverter();
                void AddResources(string path) =>
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(path, UriKind.Relative) });

                AddResources("/DependenciesGui;component/Icons.xaml");
                AddResources("/DependenciesGui;component/DependencyCustomListView.xaml");
                await CheckLoadingAsync();
            }
            finally
            {
                app.Shutdown();
            }
        }).Task.Unwrap();
        app.Run();
        await test;
    }

    private static async Task CheckLoadingAsync()
    {
        var directory = Directory.CreateTempSubdirectory("Dependencies.").FullName;
        var showStatusBar = Settings.Default.ShowStatusBar;
        var recursive = Settings.Default.RecursiveAnalysisByDefault;
        var unlimited = Settings.Default.InfiniteDepth;
        try
        {
            Settings.Default.ShowStatusBar = true;
            Settings.Default.RecursiveAnalysisByDefault = false;
            Settings.Default.InfiniteDepth = true;
            var path = Path.Combine(directory, "Root.dll");
            ManagedTestImage.Write(path, Machine.Amd64, references: ["Child"]);
            ManagedTestImage.Write(Path.Combine(directory, "Child.dll"), Machine.Amd64, references: ["Grandchild"]);
            ManagedTestImage.Write(Path.Combine(directory, "Grandchild.dll"), Machine.Amd64, references: ["Leaf"]);
            ManagedTestImage.Write(Path.Combine(directory, "Leaf.dll"), Machine.Amd64, references: ["Missing"]);

            var main = new MainWindow();
            var other = new Window();
            var tab = new DependencyWindow(path);
            main.TabControl.Items.Add(tab);
            main.SelectedTab = tab;
            await Dispatcher.Yield(DispatcherPriority.DataBind);

            void CheckLoadingState(bool loading)
            {
                Assert.That(main.IsEnabled, Is.EqualTo(!loading));
                Assert.That(other.IsEnabled, Is.EqualTo(!loading));
                Assert.That(main.MainGrid.Visibility, Is.EqualTo(Visibility.Visible));
                Assert.That(main.LoadingBar.Visibility, Is.EqualTo(loading ? Visibility.Visible : Visibility.Collapsed));
                var idleVisibility = Settings.Default.ShowStatusBar ? Visibility.Visible : Visibility.Collapsed;
                Assert.That(main.AppStatusBar.Visibility, Is.EqualTo(loading ? Visibility.Hidden : idleVisibility));
            }

            CheckLoadingState(false);
            var refresh = main.RefreshCommand.ExecuteAsync(null);
            CheckLoadingState(true);
            Assert.That(main.LoadingBar.Parent, Is.SameAs(main.AppStatusBar.Parent));
            Assert.That(main.LoadingBar.Children.OfType<ProgressBar>().Single().IsIndeterminate, Is.True);
            var label = main.LoadingBar.Children.OfType<TextBlock>().Single();
            Assert.That(label.Text, Is.EqualTo("Loading"));
            Assert.That(label.HorizontalAlignment, Is.EqualTo(HorizontalAlignment.Center));
            Assert.That(label.VerticalAlignment, Is.EqualTo(VerticalAlignment.Center));
            await refresh;
            CheckLoadingState(false);

            var root = tab.DllTreeView.Items.OfType<ModuleTreeViewItem>().Single();
            var child = root.Items.OfType<ModuleTreeViewItem>().Single();
            Assert.That(child.ChildrenLoaded, Is.False);
            tab.ModulesList.FilterText = "Root.dll";
            tab.ExpandAllNodesCommand.Execute(null);
            Assert.That(child.ChildrenLoaded, Is.True);
            Assert.That(tab.Modules.Cast<DisplayModuleInfo>().Single(), Is.SameAs(root.ListEntry));
            var grandchild = child.Items.OfType<ModuleTreeViewItem>().Single();
            Assert.That(grandchild.ChildrenLoaded, Is.False);
            CheckLoadingState(false);

            var resets = 0;
            ((INotifyCollectionChanged)tab.Modules).CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset)
                    resets++;
            };
            Settings.Default.ShowStatusBar = false;
            var scan = tab.RecursiveAnalysisCommand.ExecuteAsync(root);
            CheckLoadingState(true);
            await scan;
            Assert.That(grandchild.ChildrenLoaded, Is.True);
            Assert.That(root.HasChildErrors, Is.True);
            Assert.That(resets, Is.EqualTo(1));
            Assert.That(tab.Modules.Cast<DisplayModuleInfo>().Single(), Is.SameAs(root.ListEntry));
            CheckLoadingState(false);

            // A second refresh must read the new file and discard the previous graph and warnings.
            tab.ModulesList.FilterText = "";
            ManagedTestImage.Write(path, Machine.Amd64);
            await main.RefreshCommand.ExecuteAsync(null);
            var refreshed = tab.DllTreeView.Items.OfType<ModuleTreeViewItem>().Single();
            Assert.That(refreshed.Items, Is.Empty);
            Assert.That(refreshed.HasChildErrors, Is.False);
            Assert.That(tab.Modules.Cast<DisplayModuleInfo>().Single(), Is.SameAs(refreshed.ListEntry));
            CheckLoadingState(false);

            Settings.Default.ShowStatusBar = true;
            await Assert.ThatAsync(() => MainWindow.RunWithProgressAsync(() => throw new InvalidOperationException()),
                Throws.InvalidOperationException);
            CheckLoadingState(false);
            Assert.That(main.SelectedTab, Is.SameAs(tab));
            await CheckSymbolSelectionAsync(tab, path);
            await CheckRepeatedBranchesAsync(tab, path);
            await CheckTabHeadersAsync(main, tab, path);
        }
        finally
        {
            Settings.Default.ShowStatusBar = showStatusBar;
            Settings.Default.RecursiveAnalysisByDefault = recursive;
            Settings.Default.InfiniteDepth = unlimited;
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task CheckSymbolSelectionAsync(DependencyWindow tab, string path)
    {
        ManagedTestImage.Write(path, Machine.Amd64, imports: ["Native.dll"]);
        File.Copy(TestEnvironment.TestDataPath("DevicePairingFolder.dll"), Path.Combine(Path.GetDirectoryName(path), "Native.dll"));
        await tab.InitializeViewAsync();
        var root = tab.DllTreeView.Items.Cast<ModuleTreeViewItem>().Single();
        var child = root.Items.Cast<ModuleTreeViewItem>().Single();
        var before = tab.Modules.Cast<DisplayModuleInfo>().ToArray();

        tab.ModulesList.SelectedItem = child.ListEntry;
        Assert.That(tab.ImportList.Items, Is.Not.Empty);
        Assert.That(tab.ExportList.Items, Has.Count.EqualTo(2));
        tab.ModulesList.SelectedItem = null;
        Assert.That(tab.ImportList.Items, Is.Empty);
        Assert.That(tab.ExportList.Items, Is.Empty);

        tab.ModulesList.SelectedItem = child.ListEntry;
        tab.DllTreeView.Measure(new Size(900, 600));
        root.IsSelected = true;
        Assert.That(tab.ExportList.Items, Is.Empty);
        tab.ModulesList.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, root, tab.ModulesList)
        {
            RoutedEvent = Keyboard.GotKeyboardFocusEvent
        });
        Assert.That(tab.ExportList.Items, Has.Count.EqualTo(2));
        Assert.That(tab.Modules.Cast<DisplayModuleInfo>(), Is.EqualTo(before));
        Assert.That(child.ChildrenLoaded, Is.False);
        Assert.That(child.IsExpanded, Is.False);

        child.IsExpanded = true;
        Assert.That(child.ChildrenLoaded, Is.True);
        Assert.That(tab.Modules.Count, Is.GreaterThan(before.Length));
    }

    private static async Task CheckRepeatedBranchesAsync(DependencyWindow tab, string path)
    {
        ManagedTestImage.Write(path, Machine.Amd64, references: ["Left", "Right"]);
        foreach (var name in new[] { "Left", "Right" })
            ManagedTestImage.Write(Path.Combine(Path.GetDirectoryName(path), name + ".dll"), Machine.Amd64, references: ["Shared"]);
        ManagedTestImage.Write(Path.Combine(Path.GetDirectoryName(path), "Shared.dll"), Machine.Amd64, references: ["Root", "Missing"]);
        await tab.InitializeViewAsync();
        var root = tab.DllTreeView.Items.Cast<ModuleTreeViewItem>().Single();
        var left = (ModuleTreeViewItem)root.Items[0];
        var right = (ModuleTreeViewItem)root.Items[1];

        // Discover the right-hand occurrence first, then analyze the repeated one.
        right.IsExpanded = true;
        var first = right.Items.Cast<ModuleTreeViewItem>().Single();
        left.IsExpanded = true;
        var repeated = left.Items.Cast<ModuleTreeViewItem>().Single();
        Assert.That(repeated.ListEntry, Is.SameAs(first.ListEntry));
        Assert.That(repeated.HasItems, Is.True);
        Assert.That(tab.RecursiveAnalysisCommand.CanExecute(repeated), Is.True);
        await tab.RecursiveAnalysisCommand.ExecuteAsync(repeated);
        Assert.That(repeated.ChildrenLoaded, Is.True);
        Assert.That(first.ChildrenLoaded, Is.False);
        Assert.That(left.HasChildErrors && right.HasChildErrors, Is.True);

        // The other occurrence can expand in place using the same cached analysis.
        first.IsExpanded = true;
        Assert.That(first.ChildrenLoaded, Is.True);
        Assert.That(first.Dependencies, Is.SameAs(repeated.Dependencies));
        foreach (var branch in new[] { first, repeated })
        {
            var cycle = branch.Items.Cast<ModuleTreeViewItem>().Single(item => item.IsCycle);
            Assert.That(cycle.ListEntry, Is.SameAs(root.ListEntry));
            Assert.That(cycle.ParentModule, Is.SameAs(branch));
            Assert.That(cycle.Items, Is.Empty);
            Assert.That(tab.RecursiveAnalysisCommand.CanExecute(cycle), Is.False);
        }
    }

    private static async Task CheckTabHeadersAsync(MainWindow main, DependencyWindow active, string path)
    {
        // Even tabs with identical filenames must close by identity, not by title or selection.
        var background = new DependencyWindow(path);
        main.TabControl.Items.Add(background);
        main.TabControl.Measure(new Size(1000, 700));
        await Dispatcher.Yield(DispatcherPriority.Background);
        Assert.That(main.DefaultMessage.Visibility, Is.EqualTo(Visibility.Collapsed));
        Assert.That(background.Header, Is.EqualTo(Path.GetFileName(path)));

        var button = FindVisual<Button>(background, "CloseButton");
        Assert.That(button, Is.Not.Null);
        button.Command.Execute(button.CommandParameter);
        Assert.That(main.TabControl.Items.Cast<DependencyWindow>().Single(), Is.SameAs(active));
        Assert.That(main.SelectedTab, Is.SameAs(active));

        var middleClick = ((StackPanel)FindVisual<Button>(active, "CloseButton").Parent).InputBindings[0];
        middleClick.Command.Execute(middleClick.CommandParameter);
        await Dispatcher.Yield(DispatcherPriority.DataBind);
        Assert.That(main.SelectedTab, Is.Null);
        Assert.That(main.RefreshCommand.CanExecute(null), Is.False);
        Assert.That(main.DefaultMessage.Visibility, Is.EqualTo(Visibility.Visible));
    }

    private static T FindVisual<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        if (parent is T element && element.Name == name)
            return element;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            if (FindVisual<T>(VisualTreeHelper.GetChild(parent, i), name) is { } child)
                return child;
        }
        return null;
    }
}
