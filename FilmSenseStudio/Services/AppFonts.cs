using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Services;

/// <summary>Fonts for code-behind, read from the app's resources so the macOS build's replacements apply
/// (Consolas on Windows, Cascadia Mono on macOS).</summary>
public static class AppFonts
{
    public static FontFamily Mono =>
        Application.Current.Resources.TryGetValue("FsMonoFontFamily", out var f) && f is FontFamily family
            ? family
            : new FontFamily("Consolas");
}
