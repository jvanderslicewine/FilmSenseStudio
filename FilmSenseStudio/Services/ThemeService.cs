using Microsoft.UI.Xaml;
using Windows.Storage;

namespace FilmSenseStudio.Services;

/// <summary>
/// Applies and persists the app theme. Sense Studio defaults to Dark, with an
/// optional Light mode. The chosen theme is applied to the window's root element.
/// </summary>
public static class ThemeService
{
    private const string ThemeSettingKey = "AppTheme";

    private static FrameworkElement? _root;

    /// <summary>The currently applied theme.</summary>
    public static ElementTheme CurrentTheme { get; private set; } = ElementTheme.Dark;

    /// <summary>
    /// Hooks the service to the window's root element and applies the persisted (or default) theme.
    /// </summary>
    public static void Initialize(FrameworkElement root)
    {
        _root = root;
        CurrentTheme = LoadPersistedTheme();
        Apply(CurrentTheme, persist: false);
    }

    /// <summary>
    /// Matches the application theme to the saved app theme. Code-behind looks brushes up in
    /// Application.Current.Resources, which follow the application theme (Windows' own setting by default), not the
    /// root's: on a PC in Light mode the app's default Dark look got light-theme text brushes (dark on dark).
    /// Call from the App constructor; the application theme can't change later.
    /// </summary>
    public static void ApplyToApplication(Application app)
    {
        var theme = LoadPersistedTheme();
        if (theme != ElementTheme.Default)
            app.RequestedTheme = theme == ElementTheme.Light ? ApplicationTheme.Light : ApplicationTheme.Dark;
    }

    /// <summary>Applies the given theme to the root element and persists the choice.</summary>
    public static void SetTheme(ElementTheme theme) => Apply(theme, persist: true);

    private static void Apply(ElementTheme theme, bool persist)
    {
        CurrentTheme = theme;

        if (_root is not null)
        {
            _root.RequestedTheme = theme;
        }

        if (persist)
        {
            TryPersist(theme);
        }
    }

    private static ElementTheme LoadPersistedTheme()
    {
        try
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            if (values.TryGetValue(ThemeSettingKey, out var value) &&
                value is string s &&
                Enum.TryParse<ElementTheme>(s, out var parsed))
            {
                return parsed;
            }
        }
        catch
        {
            // Unpackaged / no storage available: fall back to default.
        }

        return ElementTheme.Dark;
    }

    private static void TryPersist(ElementTheme theme)
    {
        try
        {
            ApplicationData.Current.LocalSettings.Values[ThemeSettingKey] = theme.ToString();
        }
        catch
        {
            // Ignore persistence failures (e.g. unpackaged runtime).
        }
    }
}
