using CommunityToolkit.Mvvm.Input;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Dependencies;

// Keep the search bar outside the DataGrid so it retains its native template and scrolling.
public partial class GridPane : ContentControl
{
    public GridPane()
    {
        InputBindings.Add(new KeyBinding(FindCommand, Key.F, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(ClearFilterCommand, Key.Escape, ModifierKeys.None));
    }

    [RelayCommand]
    private void Find()
    {
        var bar = (DockPanel)GetTemplateChild("SearchBar");
        bar.Visibility = Visibility.Visible;
        var box = (TextBox)GetTemplateChild("SearchBox");
        box.Focus();
        box.SelectAll();
    }

    [RelayCommand]
    private void ClearFilter()
    {
        // Clear the editor too, even if its delayed binding hasn't updated the grid yet.
        var box = (TextBox)GetTemplateChild("SearchBox");
        box.Clear();
        box.GetBindingExpression(TextBox.TextProperty).UpdateSource();
        var bar = (DockPanel)GetTemplateChild("SearchBar");
        bar.Visibility = Visibility.Collapsed;
        ((DependencyGrid)Content).Focus();
    }
}
