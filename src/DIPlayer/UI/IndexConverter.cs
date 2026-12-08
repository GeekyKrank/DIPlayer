using System.Globalization;
using System.Windows.Data;

namespace DIPlayer.UI;

/// <summary>Turns a zero-based ItemsControl.AlternationIndex into a 1-based row number.</summary>
public sealed class IndexConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int index ? (index + 1).ToString(CultureInfo.CurrentCulture) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
