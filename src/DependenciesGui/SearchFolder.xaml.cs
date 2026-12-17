using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FolderBrowserDialog = System.Windows.Forms.FolderBrowserDialog;
using DialogResult = System.Windows.Forms.DialogResult;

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
        using var dialog = new FolderBrowserDialog { SelectedPath = WorkingDirectory };
        if (dialog.ShowDialog() == DialogResult.OK)
            WorkingDirectory = dialog.SelectedPath;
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
        using var dialog = new FolderBrowserDialog { SelectedPath = SelectedFolder?.Folder ?? WorkingDirectory };
        if (dialog.ShowDialog() != DialogResult.OK)
            return;

        if (SelectedFolder?.IsEditable != true)
            NewEntry();
        SelectedFolder.Folder = dialog.SelectedPath;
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
        int index = SearchFolders.IndexOf(SelectedFolder);
        SearchFolders.Move(index, index + offset);
    }
}

public partial class SearchFolder : Window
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
    private void Save()
    {
        var paths = Folders.SearchFolders.Select(item => item.Folder).Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        bool changed = !paths.SequenceEqual(tab.CustomSearchFolders) || Folders.WorkingDirectory != tab.WorkingDirectory;
        Close();
        if (changed)
        {
            tab.CustomSearchFolders = paths;
            tab.WorkingDirectory = Folders.WorkingDirectory;
            tab.InitializeView();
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
            foreach (string path in paths.Where(Directory.Exists))
                Folders.SearchFolders.Add(new SearchFolderItem { Folder = path });
        }
        SearchFoldersList.Background = Brushes.Gainsboro;
    }
}
