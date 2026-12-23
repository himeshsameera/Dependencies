using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Windows.Controls;
using System.Windows.Input;

namespace Dependencies;

public interface IFilterable
{
    string FilterName { get; }
}

[INotifyPropertyChanged]
public partial class DependencyGrid : DataGrid
{
    [ObservableProperty]
    private string filterText = "";

    public DependencyGrid()
    {
        // Copy the selected rows in the same format as the context menu, not as TSV cells.
        InputBindings.Add(new KeyBinding(CopySelectedCommand, Key.C, ModifierKeys.Control));
    }

    [RelayCommand]
    private void CopySelected() => ClipboardHelper.CopyText(string.Join("\n", SelectedItems.Cast<object>()));

    partial void OnFilterTextChanged(string value)
    {
        Items.Filter = string.IsNullOrEmpty(value) ? null :
            row => row is IFilterable item && item.FilterName.Contains(value, StringComparison.OrdinalIgnoreCase);
    }

    internal void ReplaceItems(IEnumerable<IFilterable> rows)
    {
        Items.Clear();
        Items.SortDescriptions.Clear();
        foreach (var column in Columns)
            column.SortDirection = null;
        foreach (var row in rows)
            Items.Add(row);
        RefreshView();
    }

    // WPF appends directly added items without applying the current filter or sort.
    internal void RefreshView()
    {
        if (Items.Filter != null || Items.SortDescriptions.Count != 0)
            Items.Refresh();
    }
}
