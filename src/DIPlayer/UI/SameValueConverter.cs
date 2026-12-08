using System.Globalization;
using System.Windows.Data;

namespace DIPlayer.UI;

/// <summary>True when every bound value is the same non-empty string (e.g. a row's track id and the playing track id).</summary>
public sealed class SameValueConverter : IMultiValueConverter
{
    public static SameValueConverter Instance { get; } = new();
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length >= 2 && values[0] is string first && first.Length > 0 && values.Skip(1).All(value => value is string other && other == first);
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
