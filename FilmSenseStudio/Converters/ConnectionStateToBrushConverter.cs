using FilmSenseStudio.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Converters;

/// <summary>Maps an <see cref="FsConnectionState"/> to a status indicator brush.</summary>
public sealed partial class ConnectionStateToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var color = value is FsConnectionState state
            ? state switch
            {
                FsConnectionState.Connected => Colors.LimeGreen,
                FsConnectionState.Connecting => Colors.Goldenrod,
                FsConnectionState.Error => Colors.OrangeRed,
                _ => Colors.Gray,
            }
            : Colors.Gray;

        return new SolidColorBrush(color);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
