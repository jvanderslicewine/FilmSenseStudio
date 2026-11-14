using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FilmSenseStudio.Views;

/// <summary>
/// Shift+wheel nudges a NumberBox by its SmallChange (Ctrl+Shift a tenth, Alt+Shift ten times), focused or not;
/// without Shift the wheel is left alone so the surrounding panel scrolls. The Analysis panel's parameter boxes
/// have their own scaled version of this.
/// </summary>
internal static class ShiftWheel
{
    private static readonly PointerEventHandler Handler = OnWheel;

    public static void Attach(params NumberBox[] boxes)
    {
        foreach (var nb in boxes) Attach(nb);
    }

    public static void Attach(NumberBox nb)
    {
        nb.RemoveHandler(UIElement.PointerWheelChangedEvent, Handler);
        // handledEventsToo: a focused NumberBox handles the wheel itself.
        nb.AddHandler(UIElement.PointerWheelChangedEvent, Handler, handledEventsToo: true);
    }

    private static void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not NumberBox nb) return;
        var mods = e.KeyModifiers;
        if ((mods & Windows.System.VirtualKeyModifiers.Shift) == 0) return;
        double mult = (mods & Windows.System.VirtualKeyModifiers.Control) != 0 ? 0.1
            : (mods & Windows.System.VirtualKeyModifiers.Menu) != 0 ? 10 : 1;

        int delta = e.GetCurrentPoint(nb).Properties.MouseWheelDelta;
        if (delta == 0) return;

        // A focused box has already stepped once by itself.
        double builtIn = nb.FocusState != FocusState.Unfocused ? 1.0 : 0.0;
        double small = double.IsNaN(nb.SmallChange) || nb.SmallChange == 0 ? 1.0 : nb.SmallChange;
        double current = double.IsNaN(nb.Value) ? 0.0 : nb.Value;
        nb.Value = System.Math.Round(current + small * System.Math.Sign(delta) * (mult - builtIn), 9);
        e.Handled = true;
    }
}
