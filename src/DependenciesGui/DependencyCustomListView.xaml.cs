using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Wpf.Util;

namespace Dependencies;

public interface IFilterable
{
    string FilterName { get; }
}

[INotifyPropertyChanged]
public partial class DependencyCustomListView : ListView
{
    private GridViewSort sortGlyph;

    [ObservableProperty]
    private string filterText = "";

    [ObservableProperty]
    private bool isSearchVisible;

    public DependencyCustomListView()
    {
        AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(SortColumn));
        InputBindings.Add(new KeyBinding(CopySelectedCommand, Key.C, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(FindCommand, Key.F, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(ClearFilterCommand, Key.Escape, ModifierKeys.None));
    }

    partial void OnFilterTextChanged(string value)
    {
        Items.Filter = string.IsNullOrEmpty(value) ? null :
            row => row is IFilterable item && item.FilterName.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal void ReplaceItems(IEnumerable<IFilterable> rows)
    {
        Items.Clear();
        ClearSort();
        foreach (var row in rows)
            Items.Add(row);
        RefreshFilter();
    }

    // WPF can leave newly added rows unfiltered until the item collection is refreshed.
    internal void RefreshFilter()
    {
        if (Items.Filter != null)
            Items.Refresh();
    }

    [RelayCommand]
    private void Find()
    {
        IsSearchVisible = true;
        if (GetTemplateChild("SearchBox") is TextBox box)
        {
            box.Focus();
            box.SelectAll();
        }
    }

    [RelayCommand]
    private void ClearFilter()
    {
        FilterText = "";
        IsSearchVisible = false;
        Focus();
    }

    [RelayCommand]
    private void CopySelected() => ClipboardHelper.CopyText(string.Join("\n", SelectedItems.Cast<object>()));

    private void SortColumn(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } header ||
            GridViewSort.GetPropertyName(column) is not { Length: > 0 } property)
            return;

        var descending = Items.SortDescriptions.Count > 0 &&
            Items.SortDescriptions[0] == new SortDescription(property, ListSortDirection.Ascending);
        ClearSort();
        Items.SortDescriptions.Add(new SortDescription(property,
            descending ? ListSortDirection.Descending : ListSortDirection.Ascending));
        sortGlyph = new GridViewSort(header, descending) { IsHitTestVisible = false };
        AdornerLayer.GetAdornerLayer(header)?.Add(sortGlyph);
    }

    public void ClearSort()
    {
        Items.SortDescriptions.Clear();
        if (sortGlyph != null)
        {
            AdornerLayer.GetAdornerLayer(sortGlyph.AdornedElement)?.Remove(sortGlyph);
            sortGlyph = null;
        }
    }
}
