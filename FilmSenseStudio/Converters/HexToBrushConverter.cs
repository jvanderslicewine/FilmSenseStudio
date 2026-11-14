using Microsoft.UI;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FilmSenseStudio.Converters;

/// <summary>Converts a "#RRGGBB" or "#AARRGGBB" hex string to a <see cref="SolidColorBrush"/>.</summary>
public sealed partial class HexToBrushConverter : IValueConverter
{
    public object Convert(object value, System.Type targetType, object parameter, string language)
        => new SolidColorBrush(ParseHex(value as string));

    public object ConvertBack(object value, System.Type targetType, object parameter, string language)
        => (value as SolidColorBrush)?.Color is Color c ? ToHex(c) : "#6E7681";

    public static Color ParseHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Colors.Gray;
        hex = hex.TrimStart('#');
        try
        {
            byte a = 255, r, g, b;
            if (hex.Length == 8)
            {
                a = System.Convert.ToByte(hex.Substring(0, 2), 16);
                r = System.Convert.ToByte(hex.Substring(2, 2), 16);
                g = System.Convert.ToByte(hex.Substring(4, 2), 16);
                b = System.Convert.ToByte(hex.Substring(6, 2), 16);
            }
            else if (hex.Length == 6)
            {
                r = System.Convert.ToByte(hex.Substring(0, 2), 16);
                g = System.Convert.ToByte(hex.Substring(2, 2), 16);
                b = System.Convert.ToByte(hex.Substring(4, 2), 16);
            }
            else
            {
                return Colors.Gray;
            }

            return Color.FromArgb(a, r, g, b);
        }
        catch
        {
            return Colors.Gray;
        }
    }

    private static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
