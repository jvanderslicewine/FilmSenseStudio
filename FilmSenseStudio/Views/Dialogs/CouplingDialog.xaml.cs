using System.Collections.Generic;
using FilmSenseStudio.Optimization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Custom parameter coupling: pick any master parameter (including other MSA samples' parameters) and
/// an expression f(x) — linear or equation-based — where x is the master's value. Plain "x" means
/// equality. Returns the chosen master key via <see cref="ResultKey"/> and the (normalized) expression
/// via <see cref="ResultExpression"/> (null for plain equality).
/// </summary>
public sealed partial class CouplingDialog : ContentDialog
{
    public string? ResultKey { get; private set; }
    public string? ResultExpression { get; private set; }

    /// <param name="candidates">Master candidates: (coupling key, display label), cross-sample entries first.</param>
    /// <param name="currentKey">The parameter's current CoupledTo (preselected when present).</param>
    /// <param name="currentExpression">The parameter's current expression (shown when present).</param>
    public CouplingDialog(IReadOnlyList<(string Key, string Label)> candidates, string? currentKey, string? currentExpression)
    {
        InitializeComponent();

        int select = -1;
        for (int i = 0; i < candidates.Count; i++)
        {
            MasterBox.Items.Add(new ComboBoxItem { Content = candidates[i].Label, Tag = candidates[i].Key });
            if (currentKey != null && candidates[i].Key == currentKey) select = i;
        }
        if (select >= 0) MasterBox.SelectedIndex = select;
        else if (MasterBox.Items.Count > 0) MasterBox.SelectedIndex = 0;

        if (!string.IsNullOrWhiteSpace(currentExpression))
            ExpressionBox.Text = currentExpression;

        PrimaryButtonClick += OnPrimary;
    }

    private void ExpressionBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Live validation feedback while typing (Apply re-validates).
        string expr = ExpressionBox.Text?.Trim() ?? string.Empty;
        bool ok = expr.Length == 0 || CouplingMath.IsValid(expr);
        ErrorText.Text = ok ? string.Empty : "Expression does not parse.";
        ErrorText.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (MasterBox.SelectedItem is not ComboBoxItem item || item.Tag is not string key)
        {
            ErrorText.Text = "Choose a master parameter to couple to.";
            ErrorText.Visibility = Visibility.Visible;
            args.Cancel = true;
            return;
        }

        string expr = ExpressionBox.Text?.Trim() ?? string.Empty;
        if (expr.Length == 0 || expr == "x")
        {
            ResultKey = key;
            ResultExpression = null;   // plain equality
            return;
        }

        if (!CouplingMath.IsValid(expr))
        {
            ErrorText.Text = "Expression does not parse. Use x for the master's value, e.g. 2*x + 10.";
            ErrorText.Visibility = Visibility.Visible;
            args.Cancel = true;
            return;
        }

        ResultKey = key;
        ResultExpression = expr;
    }
}
