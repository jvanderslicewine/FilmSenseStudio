using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views;

/// <summary>
/// Shift+wheel nudges a NumberBox by its SmallChange (Ctrl+Shift a tenth, Alt+Shift ten times), focused or not;
/// without Shift the wheel never changes the value: it scrolls the surrounding panel, also over a focused box (which
/// would otherwise step by itself). The Analysis panel's parameter boxes have their own scaled version of the nudge.
/// </summary>
internal static class ShiftWheel
{
    private static readonly PointerEventHandler Handler = OnWheel;
    private static readonly PointerEventHandler PlainHandler = OnPlainWheel;

    public static void Attach(params NumberBox[] boxes)
    {
        foreach (var nb in boxes) Attach(nb);
    }

    public static void Attach(NumberBox nb)
    {
        nb.RemoveHandler(UIElement.PointerWheelChangedEvent, Handler);
        // handledEventsToo: a focused NumberBox handles the wheel itself.
        nb.AddHandler(UIElement.PointerWheelChangedEvent, Handler, handledEventsToo: true);
        KeepPlainWheelScrolling(nb);
    }

    /// <summary>
    /// A plain wheel over the focused box scrolls the panel instead of stepping the value. The box steps in its own
    /// wheel handler, which an already handled wheel skips, so the wheel is caught first inside its template (there
    /// once the box has focus).
    /// </summary>
    public static void KeepPlainWheelScrolling(NumberBox nb)
    {
        nb.GotFocus -= OnGotFocus;
        nb.GotFocus += OnGotFocus;
    }

    private static void OnGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not NumberBox nb || VisualTreeHelper.GetChildrenCount(nb) == 0 || VisualTreeHelper.GetChild(nb, 0) is not UIElement root) return;
        root.RemoveHandler(UIElement.PointerWheelChangedEvent, PlainHandler);
        root.AddHandler(UIElement.PointerWheelChangedEvent, PlainHandler, handledEventsToo: false);
    }

    private static void OnPlainWheel(object sender, PointerRoutedEventArgs e)
    {
        if ((e.KeyModifiers & Windows.System.VirtualKeyModifiers.Shift) != 0) return;   // the nudge, in OnWheel
        if (sender is not DependencyObject root || VisualTreeHelper.GetParent(root) is not NumberBox nb || !HasFocusWithin(nb)) return;
        e.Handled = true;   // the box doesn't step

        var wheel = e.GetCurrentPoint(nb).Properties;
        if (wheel.IsHorizontalMouseWheel) return;
        for (var d = VisualTreeHelper.GetParent(nb); d != null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is ScrollViewer sv && sv.ScrollableHeight > 0)
            {
                // About what a notch (120) scrolls the panel by itself: three 16 px lines. Not animated, so quick
                // notches add up (an animated view change would start the next one from part way).
                sv.ChangeView(null, sv.VerticalOffset - wheel.MouseWheelDelta * 0.4, null, disableAnimation: true);
                return;
            }
        }
    }

    /// <summary>The box's text field has focus (then the box steps on the wheel by itself).</summary>
    private static bool HasFocusWithin(NumberBox nb)
    {
        if (nb.XamlRoot == null) return false;
        for (var d = FocusManager.GetFocusedElement(nb.XamlRoot) as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, nb)) return true;
        return false;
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
