using Dependencies.Properties;
using NUnit.Framework;
using System.Collections.Specialized;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Windows;
using System.Windows.Controls;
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
                AddResources("/Dragablz;component/Themes/Generic.xaml");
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
        try
        {
            Settings.Default.ShowStatusBar = true;
            var path = Path.Combine(directory, "Root.dll");
            ManagedTestImage.Write(path, Machine.Amd64, references: ["Child"]);
            ManagedTestImage.Write(Path.Combine(directory, "Child.dll"), Machine.Amd64, references: ["Grandchild"]);
            ManagedTestImage.Write(Path.Combine(directory, "Grandchild.dll"), Machine.Amd64, references: ["Leaf"]);
            ManagedTestImage.Write(Path.Combine(directory, "Leaf.dll"), Machine.Amd64, references: ["Missing"]);

            var main = new MainWindow();
            var other = new Window();
            var tab = new DependencyWindow(path);
            main.TabControl.AddToSource(tab);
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
        }
        finally
        {
            Settings.Default.ShowStatusBar = showStatusBar;
            Directory.Delete(directory, recursive: true);
        }
    }
}
