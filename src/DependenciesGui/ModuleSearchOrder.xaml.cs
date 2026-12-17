using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Data;

namespace Dependencies;

public partial class ModuleSearchOrder : Window
{
    public ModuleSearchOrder(IEnumerable<DisplayModuleInfo> modules)
    {
        InitializeComponent();
        OrderedModules.ItemsSource = modules.ToList();
        var view = CollectionViewSource.GetDefaultView(OrderedModules.ItemsSource);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DisplayModuleInfo.Location)));
        view.SortDescriptions.Add(new SortDescription(nameof(DisplayModuleInfo.Location), ListSortDirection.Ascending));
    }
}
