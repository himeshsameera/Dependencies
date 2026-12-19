using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Dependencies;

public sealed partial class SearchFolderItem : ObservableObject
{
    [ObservableProperty]
    private string folder;

    [ObservableProperty]
    private bool isEditable;
}

public sealed partial class SearchFolderViewModel : ObservableObject
{
    public ObservableCollection<SearchFolderItem> SearchFolders { get; }

    [ObservableProperty]
    private string workingDirectory;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditEntryCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteEntryCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveDownCommand))]
    private SearchFolderItem selectedFolder;

    public SearchFolderViewModel(string workingDirectory, IEnumerable<string> folders)
    {
        WorkingDirectory = workingDirectory;
        SearchFolders = new(folders.Select(folder => new SearchFolderItem { Folder = folder }));
        SearchFolders.CollectionChanged += (_, _) => UpdateMoveCommands();
    }

    partial void OnSelectedFolderChanged(SearchFolderItem oldValue, SearchFolderItem newValue)
    {
        if (oldValue != null)
            oldValue.IsEditable = false;
    }

    private bool HasSelection => SelectedFolder != null;
    private bool CanMoveUp => HasSelection && SearchFolders.IndexOf(SelectedFolder) > 0;
    private bool CanMoveDown => HasSelection && SearchFolders.IndexOf(SelectedFolder) < SearchFolders.Count - 1;

    private void UpdateMoveCommands()
    {
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ChangeWorkingDirectory()
    {
        var dialog = new OpenFolderDialog { InitialDirectory = WorkingDirectory };
        if (dialog.ShowDialog() == true)
            WorkingDirectory = dialog.FolderName;
    }

    [RelayCommand]
    private void NewEntry()
    {
        var item = new SearchFolderItem { IsEditable = true };
        SearchFolders.Add(item);
        SelectedFolder = item;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void EditEntry() => SelectedFolder.IsEditable = true;

    [RelayCommand]
    private void BrowseEntry()
    {
        var dialog = new OpenFolderDialog { InitialDirectory = SelectedFolder?.Folder ?? WorkingDirectory };
        if (dialog.ShowDialog() != true)
            return;

        if (SelectedFolder?.IsEditable != true)
            NewEntry();
        SelectedFolder.Folder = dialog.FolderName;
        SelectedFolder.IsEditable = false;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void DeleteEntry()
    {
        var item = SelectedFolder;
        SelectedFolder = null;
        SearchFolders.Remove(item);
    }

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown() => Move(1);

    private void Move(int offset)
    {
        var index = SearchFolders.IndexOf(SelectedFolder);
        SearchFolders.Move(index, index + offset);
    }
}

public sealed partial class SearchFolder : Window
{
    private readonly DependencyWindow tab;
    public SearchFolderViewModel Folders { get; }

    public SearchFolder(DependencyWindow tab)
    {
        this.tab = tab;
        Folders = new(tab.WorkingDirectory, tab.CustomSearchFolders);
        InitializeComponent();
        DataContext = this;
    }

    [RelayCommand]
    private void Cancel() => Close();

    [RelayCommand]
    private async Task SaveAsync()
    {
        var paths = Folders.SearchFolders.Select(item => item.Folder).Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        var changed = !paths.SequenceEqual(tab.CustomSearchFolders) || Folders.WorkingDirectory != tab.WorkingDirectory;
        Close();
        if (changed)
        {
            tab.CustomSearchFolders = paths;
            tab.WorkingDirectory = Folders.WorkingDirectory;
            await MainWindow.RunWithLoadingScreenAsync(tab.InitializeViewAsync);
        }
    }

    private void SearchFoldersList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Folders.EditEntryCommand.CanExecute(null))
            Folders.EditEntryCommand.Execute(null);
    }

    private void SearchFolder_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        SearchFoldersList.Background = Brushes.LightGray;
    }

    private void SearchFolder_DragLeave(object sender, DragEventArgs e) => SearchFoldersList.Background = Brushes.Gainsboro;

    private void SearchFolder_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            foreach (var path in paths.Where(Directory.Exists))
                Folders.SearchFolders.Add(new SearchFolderItem { Folder = path });
        }
        SearchFoldersList.Background = Brushes.Gainsboro;
    }
}
