using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.ClrPh;
using Dependencies.Properties;
using Dragablz;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Dependencies;

public sealed class DependenciesInterTabClient : DefaultInterTabClient
{
    // Keep the original window open after its last tab closes.
    public override TabEmptiedResponse TabEmptiedHandler(TabablzControl tabControl, Window window) =>
        window is MainWindow { IsMaster: true }
            ? TabEmptiedResponse.DoNothing : TabEmptiedResponse.CloseWindowOrLayoutBranch;
}

public sealed class RecentMenuItem(string path, IRelayCommand<string> openCommand)
{
    public string Filepath { get; } = path;
    public string Filename => Path.GetFileName(Filepath);
    public IRelayCommand<string> OpenCommand { get; } = openCommand;
}

[INotifyPropertyChanged]
public sealed partial class MainWindow : Window
{
    private About about;

    public bool IsMaster { get; set; }
    public ObservableCollection<RecentMenuItem> RecentFiles { get; } = [];
    public static ItemActionCallback CloseTab { get; } = args => (args.DragablzItem.DataContext as DependencyWindow)?.Dispose();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenCustomizeSearchFolderCommand))]
    private DependencyWindow selectedTab;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Dependencies ({Phlib.GetClrPhArch()})";
        DataContext = this;
        PopulateRecentFiles();
    }

    private void PopulateRecentFiles()
    {
        RecentFiles.Clear();
        foreach (var path in Settings.Default.RecentFiles)
        {
            if (!string.IsNullOrEmpty(path))
                RecentFiles.Add(new RecentMenuItem(path, OpenNewDependencyWindowCommand));
        }
    }

    internal static async Task RunWithLoadingScreenAsync(Func<Task> load)
    {
        // All windows, including detached tabs, share the same analysis worker.
        var windows = Application.Current.Windows.OfType<Window>().Where(window => window.IsEnabled).ToArray();
        try
        {
            foreach (var window in windows)
                SetLoading(window, true);

            // Let WPF render the loading screen before opening a file or rebuilding the tree.
            await Dispatcher.Yield(DispatcherPriority.Background);
            await load();
        }
        finally
        {
            foreach (var window in windows)
                SetLoading(window, false);
        }
    }

    private static void SetLoading(Window window, bool loading)
    {
        window.IsEnabled = !loading;
        if (window is MainWindow main)
        {
            main.MainGrid.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
            main.LoadingScreen.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    [RelayCommand]
    public Task OpenNewDependencyWindowAsync(string filename) => OpenFilesAsync([filename]);

    private Task OpenFilesAsync(string[] files) => RunWithLoadingScreenAsync(async () =>
    {
        foreach (var filename in files)
        {
            var tab = new DependencyWindow(filename);
            TabControl.AddToSource(tab);
            SelectedTab = tab;
            App.AddToRecentDocuments(filename);
            await tab.InitializeViewAsync();
        }
        PopulateRecentFiles();
    });

    [RelayCommand]
    private async Task OpenAsync()
    {
        var dialog = new OpenFileDialog { Filter = "Executables and DLLs|*.exe;*.dll|All files|*.*" };
        if (dialog.ShowDialog(this) == true)
            await OpenNewDependencyWindowAsync(dialog.FileName);
    }

    [RelayCommand]
    private static void Exit() => Application.Current.Shutdown();

    [RelayCommand]
    private static void ToggleFullPath() => Settings.Default.FullPath = !Settings.Default.FullPath;

    [RelayCommand]
    private static void ToggleUndecorate() => Settings.Default.Undecorate = !Settings.Default.Undecorate;

    [RelayCommand]
    private void OpenAbout()
    {
        about?.Close();
        about = new About { Owner = this };
        about.Show();
    }

    [RelayCommand]
    private void OpenUserSettings() => new UserSettings { Owner = this }.ShowDialog();

    private bool HasTab => SelectedTab != null;

    [RelayCommand(CanExecute = nameof(HasTab))]
    private void OpenCustomizeSearchFolder() => new SearchFolder(SelectedTab) { Owner = this }.ShowDialog();

    [RelayCommand(CanExecute = nameof(HasTab))]
    private Task RefreshAsync() => RunWithLoadingScreenAsync(SelectedTab.InitializeViewAsync);

    private async void MainWindow_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            await OpenFilesAsync(files);
    }
}
