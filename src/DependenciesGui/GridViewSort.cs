using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Wpf.Util;

public sealed class GridViewSort(GridViewColumnHeader header, bool descending) : Adorner(header)
{
    public static readonly DependencyProperty PropertyNameProperty =
        DependencyProperty.RegisterAttached("PropertyName", typeof(string), typeof(GridViewSort));

    public static string GetPropertyName(DependencyObject obj) => (string)obj.GetValue(PropertyNameProperty);

    public static void SetPropertyName(DependencyObject obj, string value) => obj.SetValue(PropertyNameProperty, value);

    protected override void OnRender(DrawingContext context)
    {
        double x = AdornedElement.RenderSize.Width - 13;
        double y = AdornedElement.RenderSize.Height / 2;
        double offset = descending ? -2.5 : 2.5;
        var triangle = new StreamGeometry();
        using (var path = triangle.Open())
        {
            path.BeginFigure(new Point(x, y + offset), true, true);
            path.LineTo(new Point(x + 10, y + offset), true, false);
            path.LineTo(new Point(x + 5, y - offset), true, false);
        }
        context.DrawGeometry(Brushes.LightGray, new Pen(Brushes.Gray, 1), triangle);
    }
}
