using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;

namespace FilmSenseStudio.Services;

/// <summary>
/// The hints that pop up when the pointer rests on a control (tool tips): shown by default, and switched off for the
/// whole app by one setting (Options, "Show hints"). Off is an implicit ToolTip style in the application's resources
/// that collapses every tool tip as it opens; on removes it. Both take effect at once, for tool tips made before and
/// after the change (checked in a stand-alone window: string tips, ToolTip elements, controls made later).
/// </summary>
public static class HintService
{
    private const string Key = "ShowHints";
    private static Style? _hidden;

    /// <summary>Whether hints are shown. Saved, and applied at once.</summary>
    public static bool ShowHints
    {
        get => _show;
        set
        {
            _show = value;
            try { ApplicationData.Current.LocalSettings.Values[Key] = value; }
            catch { /* no settings storage (unpackaged run): the choice lasts for this run */ }
            Apply();
        }
    }
    private static bool _show = true;

    /// <summary>Reads the saved choice and applies it. Call after the application's resources are loaded.</summary>
    public static void Initialize()
    {
        try
        {
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(Key, out var v) && v is bool b) _show = b;
        }
        catch { /* no settings storage: hints stay on */ }
        Apply();
    }

    private static void Apply()
    {
        try
        {
            var resources = Application.Current.Resources;
            if (_show)
            {
                resources.Remove(typeof(ToolTip));
                return;
            }
            if (_hidden == null)
            {
                _hidden = new Style(typeof(ToolTip));
                _hidden.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed));
            }
            resources[typeof(ToolTip)] = _hidden;
        }
        catch (System.Exception ex)
        {
            AppLog.Warn("Hints: the setting could not be applied. " + ex.Message);
        }
    }
}
