using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Dependencies;

public sealed class IconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is IconKind icon ? Application.Current.TryFindResource(icon) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
