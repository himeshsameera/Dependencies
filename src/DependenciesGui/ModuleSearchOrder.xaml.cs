using System.Windows;
using System.Windows.Data;

namespace Dependencies;

public sealed partial class ModuleSearchOrder : Window
{
    public ModuleSearchOrder(IEnumerable<DisplayModuleInfo> modules)
    {
        InitializeComponent();
        OrderedModules.ItemsSource = modules.OrderBy(module => module.Data.Resolution.SearchOrder).ToList();
        var view = CollectionViewSource.GetDefaultView(OrderedModules.ItemsSource);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DisplayModuleInfo.Location)));
    }
}
