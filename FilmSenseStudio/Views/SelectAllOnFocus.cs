using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace FilmSenseStudio.Views;

/// <summary>
/// Clicking (or tabbing) into a text or number box selects its whole text, so typing replaces the value without
/// deleting it first. Keyboard / programmatic focus selects ~40 ms later (the box places its caret after GotFocus); a
/// click selects on its pointer RELEASE, which is what would otherwise drop the caret — only for the click that focused
/// the box, so later clicks still position the caret normally.
/// </summary>
internal static class SelectAllOnFocus
{
    public static void Attach(params Control[] boxes)
    {
        foreach (var box in boxes) Attach(box);
    }

    /// <summary>A TextBox, or a NumberBox: its text is in its template's TextBox, whose focus and pointer events bubble up.</summary>
    public static void Attach(Control box)
    {
        TextBox? focused = null;
        bool focusClick = false;
        box.GotFocus += async (_, e) =>
        {
            if (e.OriginalSource is not TextBox tb) return;
            focused = tb;
            focusClick = tb.FocusState == FocusState.Pointer;
            if (focusClick) return;   // selected on the pointer release below
            await Task.Delay(40);
            if (tb.FocusState != FocusState.Unfocused) tb.SelectAll();
        };
        box.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            if (!focusClick) return;
            focusClick = false;
            focused?.SelectAll();
        }), handledEventsToo: true);
        box.LostFocus += (_, _) => focusClick = false;
    }
}
