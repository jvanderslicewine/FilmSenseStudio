using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace FilmSenseStudio.Converters;

/// <summary>Converts a <see cref="bool"/> to <see cref="Visibility"/>. Pass parameter "Invert" to negate.</summary>
public sealed partial class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool flag = value is bool b && b;
        if (parameter is string s && string.Equals(s, "Invert", StringComparison.OrdinalIgnoreCase))
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Visibility v && v == Visibility.Visible;
}
