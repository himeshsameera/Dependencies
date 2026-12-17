using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Wpf.Util;

public sealed class GridViewSort(GridViewColumnHeader header, bool descending) : Adorner(header)
{
    private readonly ImageSource icon =
        (ImageSource)header.FindResource(descending ? "SortDescendingIcon" : "SortAscendingIcon");

    public static readonly DependencyProperty PropertyNameProperty =
        DependencyProperty.RegisterAttached("PropertyName", typeof(string), typeof(GridViewSort));

    public static string GetPropertyName(DependencyObject obj) => (string)obj.GetValue(PropertyNameProperty);

    public static void SetPropertyName(DependencyObject obj, string value) => obj.SetValue(PropertyNameProperty, value);

    protected override void OnRender(DrawingContext context)
    {
        var size = AdornedElement.RenderSize;
        double x = size.Width - icon.Width - 3;
        if (x >= 0)
            context.DrawImage(icon, new Rect(x, (size.Height - icon.Height) / 2, icon.Width, icon.Height));
    }
}
