using FilmSenseStudio.Setup;
using Microsoft.UI.Xaml.Data;

namespace FilmSenseStudio.Converters;

public sealed class SetupStepStatusToGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not SetupStepStatus status) return "\uE738";

        return status switch
        {
            SetupStepStatus.Passed => "\uE73E",
            SetupStepStatus.Failed => "\uE783",
            SetupStepStatus.Skipped => "\uE748",
            SetupStepStatus.Current => "\uE768",
            _ => "\uE738",
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
