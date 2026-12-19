using NUnit.Framework;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Windows;
using System.Windows.Controls;

namespace Dependencies.Test;

[TestFixture]
[NonParallelizable]
public sealed class LoadingScreenTests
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
        try
        {
            var path = Path.Combine(directory, "Root.dll");
            ManagedTestImage.Write(path, Machine.Amd64, references: ["Child"]);
            ManagedTestImage.Write(Path.Combine(directory, "Child.dll"), Machine.Amd64, references: ["Grandchild"]);
            ManagedTestImage.Write(Path.Combine(directory, "Grandchild.dll"), Machine.Amd64, references: ["Missing"]);

            var main = new MainWindow();
            var other = new Window();
            using var tab = new DependencyWindow(path);
            main.TabControl.AddToSource(tab);
            main.SelectedTab = tab;

            void CheckScreen(bool loading)
            {
                Assert.That(main.IsEnabled, Is.EqualTo(!loading));
                Assert.That(other.IsEnabled, Is.EqualTo(!loading));
                Assert.That(main.MainGrid.Visibility, Is.EqualTo(loading ? Visibility.Collapsed : Visibility.Visible));
                Assert.That(main.LoadingScreen.Visibility, Is.EqualTo(loading ? Visibility.Visible : Visibility.Collapsed));
            }

            var refresh = main.RefreshCommand.ExecuteAsync(null);
            CheckScreen(true);
            Assert.That(main.LoadingScreen.Children.OfType<TextBlock>().Single().Text, Is.EqualTo("Loading..."));
            Assert.That(main.LoadingScreen.Children.OfType<ProgressBar>().Single().IsIndeterminate, Is.True);
            await refresh;
            CheckScreen(false);

            var root = tab.DllTreeView.Items.OfType<ModuleTreeViewItem>().Single();
            var child = root.Items.OfType<ModuleTreeViewItem>().Single();
            Assert.That(child.ChildrenLoaded, Is.False);
            tab.ExpandAllNodesCommand.Execute(null);
            Assert.That(child.ChildrenLoaded, Is.True);
            var grandchild = child.Items.OfType<ModuleTreeViewItem>().Single();
            Assert.That(grandchild.ChildrenLoaded, Is.False);
            CheckScreen(false);

            var scan = tab.RecursiveAnalysisCommand.ExecuteAsync(root);
            CheckScreen(true);
            await scan;
            Assert.That(grandchild.ChildrenLoaded, Is.True);
            CheckScreen(false);

            await Assert.ThatAsync(() => MainWindow.RunWithLoadingScreenAsync(() => throw new InvalidOperationException()),
                Throws.InvalidOperationException);
            CheckScreen(false);
            Assert.That(main.SelectedTab, Is.SameAs(tab));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
