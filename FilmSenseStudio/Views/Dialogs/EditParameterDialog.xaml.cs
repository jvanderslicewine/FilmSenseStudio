using System;
using System.Linq;
using FilmSenseStudio.Model;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>What the Edit Parameter dialog was closed for, instead of Apply or Cancel.</summary>
public enum ParameterCoupling
{
    None,
    /// <summary>"=" in the value box: pick a parameter to follow (the coupling list), when the dialog has no list of its own.</summary>
    Pick,
    /// <summary>Advanced Parameter Coupling: follow another through an expression.</summary>
    Advanced,
}

/// <summary>A parameter this one can be coupled to: its key, its label ("Thickness  ·  Layer 2: Cauchy") and value.</summary>
public sealed record CouplingChoice(string Key, string Name, string Label, double Value)
{
    public override string ToString() => Label;
}

/// <summary>Edits a single <see cref="Parameter"/>: value, fit bounds (Min/Max), increment, Fit and MSA flags.</summary>
public sealed partial class EditParameterDialog : ContentDialog
{
    private readonly Parameter _param;

    /// <summary>The "Parameter adjustment" slider's position: this parameter's own setting, which it takes on Apply.</summary>
    private int _scrollStepIndex;

    /// <summary>Closed to couple the parameter (nothing was applied): the caller opens the coupling list or dialog.</summary>
    public ParameterCoupling Coupling { get; private set; }

    /// <summary>
    /// Shows the coupling list at the value box (the dialog stays open); calls back with the picked parameter's key,
    /// its label and its current value. Null: "=" closes the dialog with <see cref="ParameterCoupling.Pick"/> instead.
    /// </summary>
    public Action<Microsoft.UI.Xaml.FrameworkElement, Action<string, string, double>>? PickCoupling { get; set; }

    /// <summary>What "=" can couple to, for the type-a-name search (null: "=" opens <see cref="PickCoupling"/>'s list).</summary>
    public System.Collections.Generic.IReadOnlyList<CouplingChoice>? CouplingChoices { get; set; }

    /// <summary>The parameter picked with "=" to follow (Apply was pressed): the caller couples to it. Null: none.</summary>
    public string? PickedCouplingKey { get; private set; }

    /// <summary>A grid-search step above 0 sets Fit (the default). False where the fit searches only parameters set to Fit
    /// (an element model's): the Fit box is then taken as it is, so a parameter can be held with its step kept.</summary>
    public bool StepImpliesFit { get; set; } = true;

    private string? _pendingKey;
    private double _ownValue;
    private bool _ownFit;

    /// <param name="canCouple">Offer coupling: "=" in the value box and Advanced Parameter Coupling.</param>
    public EditParameterDialog(Parameter param, bool showMsa, string unitLabel = "", bool canCouple = false)
    {
        InitializeComponent();

        _param = param;
        CoupleLink.Visibility = canCouple ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        Title = $"Edit Parameter - {param.Name}";

        ValueBox.Value = param.Value;
        MinBox.Value = param.Min;
        MaxBox.Value = param.Max;
        IncrementBox.Value = param.Increment;
        FitCheck.IsChecked = param.Fit;
        MsaCheck.IsChecked = param.IsMSA;

        _scrollStepIndex = FilmSenseStudio.Services.ScrollSensitivity.IndexOf(param.Adjustment);
        ScrollStepSlider.Value = _scrollStepIndex;
        ApplyScrollStep(_scrollStepIndex);
        MsaCheck.Visibility = showMsa ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

        if (!string.IsNullOrEmpty(unitLabel))
        {
            UnitHint.Text = $"Values are in {unitLabel}.";
            UnitHint.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        }

        // Commit any typed-but-uncommitted NumberBox text BEFORE OnPrimary reads the values (the
        // primary button does not reliably move focus first, which silently discarded edits).
        PrimaryButtonClick += (_, _) => NumberBoxCommit.CommitAll(this);
        PrimaryButtonClick += OnPrimary;
    }

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        double value = ValueBox.Value;
        double min = MinBox.Value;
        double max = MaxBox.Value;
        double inc = IncrementBox.Value;

        if (double.IsNaN(value) || double.IsNaN(min) || double.IsNaN(max))
        {
            ShowError("Value, Min and Max must be numbers.");
            args.Cancel = true;
            return;
        }

        if (max <= min)
        {
            ShowError("Max must be greater than Min.");
            args.Cancel = true;
            return;
        }

        _param.Min = min;
        _param.Max = max;
        _param.Value = value;
        // Grid-search step: >0 enables the search, 0 disables it (the box clamps to >= 0). Allow 0 so the
        // user can turn searching back off after enabling it.
        double incClamped = double.IsNaN(inc) ? _param.Increment : Math.Max(0.0, inc);
        _param.Increment = incClamped;

        bool msa = MsaCheck.IsChecked == true && MsaCheck.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
        _param.IsMSA = msa;
        // MSA does NOT imply Fit (per-sample fitting is the user's per-sample choice — e.g. a no-film
        // sample holds thickness 0 unfit). A positive grid-search step still implies Fit (the search
        // result is LM-refined, which requires the parameter in the fit), unless the caller says otherwise.
        _param.Fit = FitCheck.IsChecked == true || (StepImpliesFit && incClamped > 0);
        _param.Adjustment = FilmSenseStudio.Services.ScrollSensitivity.Steps[_scrollStepIndex];
        PickedCouplingKey = _pendingKey;
    }

    /// <summary>A parameter picked from the "=" list: shown under the value (which takes the master's), not fit.</summary>
    private void SetPendingCoupling(string key, string label, double value)
    {
        if (_pendingKey == null)
        {
            _ownValue = ValueBox.Value;
            _ownFit = FitCheck.IsChecked == true;
        }
        _pendingKey = key;
        CouplingText.Text = $"= {label}";
        ToolTipService.SetToolTip(CouplingText, $"Apply couples this parameter to {label}: it follows that value and is not fit itself.");
        CouplingRow.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        ValueBox.Value = value;
        ValueBox.IsEnabled = false;
        FitCheck.IsChecked = false;
        FitCheck.IsEnabled = false;
    }

    private void CouplingRemove_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_pendingKey == null) return;
        _pendingKey = null;
        CouplingRow.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        ValueBox.IsEnabled = true;
        ValueBox.Value = _ownValue;
        FitCheck.IsEnabled = true;
        FitCheck.IsChecked = _ownFit;
    }

    private void ScrollStepSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        var steps = FilmSenseStudio.Services.ScrollSensitivity.Steps;
        _scrollStepIndex = Math.Clamp((int)Math.Round(e.NewValue), 0, steps.Length - 1);
        ApplyScrollStep(_scrollStepIndex);
    }

    /// <summary>Shows the chosen adjustment and gives it to this dialog's own value boxes. It is this parameter's alone:
    /// Apply stores it on the parameter, and the parameter's nudges elsewhere (all modifier steps equally) follow it.</summary>
    private void ApplyScrollStep(int i)
    {
        var steps = FilmSenseStudio.Services.ScrollSensitivity.Steps;
        double mult = steps[Math.Clamp(i, 0, steps.Length - 1)];

        // This dialog's boxes use the plain NumberBox wheel (no modifier handler), so scale their
        // SmallChange directly off a 0.01 base so scrolling here matches the chosen sensitivity.
        double dialogStep = 0.01 * mult;
        ValueBox.SmallChange = dialogStep;
        MinBox.SmallChange = dialogStep;
        MaxBox.SmallChange = dialogStep;

        if (ScrollStepLabel != null)
            ScrollStepLabel.Text = $"Parameter adjustment: {mult.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}×";
    }

    private void CoupleLink_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        Coupling = ParameterCoupling.Advanced;
        Hide();
    }

    /// <summary>"=" (the = key, 187) in the value box couples, as it did in the old value boxes: caught before the box takes it.</summary>
    private void ValueBox_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if ((int)e.Key != 187 || CoupleLink.Visibility != Microsoft.UI.Xaml.Visibility.Visible) return;
        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;   // Shift+= is +
        e.Handled = true;
        if (CouplingChoices is { Count: > 0 })
        {
            // Type the name: the search box opens under the value, listing everything until something is typed.
            CouplingSearchRow.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
            CouplingSearch.Text = string.Empty;
            CouplingSearch.ItemsSource = CouplingChoices;
            CouplingSearch.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            CouplingSearch.IsSuggestionListOpen = true;
            return;
        }
        if (PickCoupling is { } pick)
        {
            pick(ValueBox, SetPendingCoupling);   // the list opens over the dialog, which stays
            return;
        }
        Coupling = ParameterCoupling.Pick;
        Hide();
    }

    /// <summary>Every parameter whose name or label has all the typed words (case ignored), names that start with
    /// the text first.</summary>
    private System.Collections.Generic.List<CouplingChoice> MatchCoupling(string text)
    {
        var all = CouplingChoices ?? Array.Empty<CouplingChoice>();
        var words = text.Split(new[] { ' ', '·', ':' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return new(all);
        return all.Where(c => words.All(w => c.Label.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => c.Name.StartsWith(words[0], StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();
    }

    private void CouplingSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        sender.ItemsSource = MatchCoupling(sender.Text);
        sender.IsSuggestionListOpen = true;
    }

    /// <summary>Enter: the chosen suggestion; else an exact label or the only match; several matches: say so.</summary>
    private void CouplingSearch_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string q = (args.QueryText ?? string.Empty).Trim();
        var choice = args.ChosenSuggestion as CouplingChoice
            ?? CouplingChoices?.FirstOrDefault(c => string.Equals(c.Label.Trim(), q, StringComparison.OrdinalIgnoreCase));
        if (choice == null)
        {
            var matches = MatchCoupling(q);
            if (matches.Count == 1) choice = matches[0];
            else
            {
                ShowError(matches.Count == 0 ? $"No parameter matches \"{q}\"; try Browse." : $"{matches.Count} parameters match \"{q}\": pick one from the list.");
                sender.ItemsSource = matches;
                sender.IsSuggestionListOpen = matches.Count > 0;
                return;
            }
        }
        ErrorText.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        CouplingSearchRow.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        SetPendingCoupling(choice.Key, choice.Label, choice.Value);
    }

    /// <summary>Esc closes the search (not the dialog).</summary>
    private void CouplingSearch_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        e.Handled = true;
        CouplingSearchRow.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        ValueBox.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
    }

    /// <summary>Browse: the list sorted by layer (the dialog stays; the pick shows in it).</summary>
    private void CouplingBrowse_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (PickCoupling is not { } pick) return;
        pick((Microsoft.UI.Xaml.FrameworkElement)sender, (key, label, value) =>
        {
            CouplingSearchRow.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
            SetPendingCoupling(key, label, value);
        });
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
    }
}
