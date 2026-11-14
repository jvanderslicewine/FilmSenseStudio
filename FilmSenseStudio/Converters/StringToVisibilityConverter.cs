using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace FilmSenseStudio.Converters;

/// <summary>Visible when the bound string is non-empty; collapsed otherwise.</summary>
public sealed partial class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
