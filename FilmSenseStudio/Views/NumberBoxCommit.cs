using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views;

/// <summary>
/// WinUI's NumberBox commits typed text to <see cref="NumberBox.Value"/> only on Enter or focus loss —
/// and a ContentDialog's primary/close buttons do not reliably steal focus before their click handlers
/// run, so reading .Value there (or capturing TwoWay-bound view-model state) can silently ignore the
/// user's last edit. Calling <see cref="CommitAll"/> first forces every pending edit through.
/// </summary>
internal static class NumberBoxCommit
{
    /// <summary>Commits the typed-but-uncommitted text of every NumberBox under <paramref name="root"/>.</summary>
    public static void CommitAll(DependencyObject root)
    {
        if (root == null) return;
        if (root is NumberBox nb) Commit(nb);

        // A ContentDialog's template may not be reachable by a visual-tree walk from the dialog
        // object itself (its chrome lives in a popup), which silently skipped every box and lost
        // the user's last edit on Apply/Enter. Walking the LOGICAL Content is deterministic;
        // Commit is idempotent, so visiting a box twice is harmless.
        if (root is ContentDialog { Content: DependencyObject dialogContent })
            CommitAll(dialogContent);

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            CommitAll(VisualTreeHelper.GetChild(root, i));
    }

    /// <summary>Parses the box's current text and pushes it into Value (which raises ValueChanged and
    /// drives any TwoWay binding). Unparseable/empty text is left for the NumberBox's own validation.</summary>
    public static void Commit(NumberBox nb)
    {
        if (nb == null) return;

        // NumberBox.Text is only synced when the box VALIDATES (focus loss / Enter key-UP) — but a
        // ContentDialog's default button fires on Enter key-DOWN and closes the dialog before that
        // validation ever runs, so .Text still holds the pre-edit value. The inner TextBox is the
        // live source of what the user actually typed.
        string txt = (InnerTextBox(nb)?.Text ?? nb.Text)?.Trim();
        if (string.IsNullOrEmpty(txt)) return;

        if ((double.TryParse(txt, NumberStyles.Float, CultureInfo.CurrentCulture, out double v)
             || double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            && !double.IsNaN(v) && nb.Value != v)
        {
            nb.Value = v;
        }
    }

    /// <summary>The NumberBox template's input TextBox (null before the template is applied).</summary>
    private static TextBox InnerTextBox(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox tb) return tb;
            if (InnerTextBox(child) is { } nested) return nested;
        }

        return null;
    }
}
