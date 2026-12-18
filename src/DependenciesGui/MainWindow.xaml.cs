using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dependencies.ClrPh;
using Dependencies.Properties;
using Dragablz;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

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
    private UserSettings preferences;
    private SearchFolder searchFolder;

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

    [RelayCommand]
    public void OpenNewDependencyWindow(string filename)
    {
        var tab = new DependencyWindow(filename);
        TabControl.AddToSource(tab);
        SelectedTab = tab;
        App.AddToRecentDocuments(filename);
        PopulateRecentFiles();
    }

    [RelayCommand]
    private void Open()
    {
        var dialog = new OpenFileDialog { Filter = "Executables and DLLs|*.exe;*.dll|All files|*.*" };
        if (dialog.ShowDialog(this) == true)
            OpenNewDependencyWindow(dialog.FileName);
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
    private void OpenUserSettings()
    {
        preferences?.Close();
        preferences = new UserSettings { Owner = this };
        preferences.Show();
    }

    private bool HasTab => SelectedTab != null;

    [RelayCommand(CanExecute = nameof(HasTab))]
    private void OpenCustomizeSearchFolder()
    {
        searchFolder?.Close();
        searchFolder = new SearchFolder(SelectedTab) { Owner = this };
        searchFolder.Show();
    }

    [RelayCommand(CanExecute = nameof(HasTab))]
    private void Refresh() => SelectedTab.InitializeView();

    private void MainWindow_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var file in files)
                OpenNewDependencyWindow(file);
        }
    }
}
