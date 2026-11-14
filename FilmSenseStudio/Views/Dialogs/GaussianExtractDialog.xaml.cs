using System.Globalization;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>Collects the Gaussian-basis spacing (eV) for optical-constant extraction.</summary>
public sealed partial class GaussianExtractDialog : ContentDialog
{
    /// <summary>Chosen oscillator spacing in eV (broadening = 2 x spacing). Default 0.3 eV suits
    /// typical inorganic films; use 0.15 eV or finer to keep closely-spaced peaks (e.g. the organic
    /// vibronic structure ~0.17 eV apart) as separate oscillators - coarser spacing merges them.</summary>
    public double SpacingEv { get; private set; } = 0.3;

    public GaussianExtractDialog()
    {
        InitializeComponent();
        UpdateBroadening();
        SpacingBox.ValueChanged += (_, _) => UpdateBroadening();
        SpacingBox.LostFocus += (_, _) => UpdateBroadening();
        Closing += OnClosing;
    }

    /// <summary>Returns the confirmed spacing after the dialog closes with Primary.</summary>
    public bool TryGetSpacing(out double spacingEv)
    {
        if (TryReadSpacing(out spacingEv))
        {
            SpacingEv = spacingEv;
            return true;
        }

        spacingEv = SpacingEv;
        return spacingEv > 0;
    }

    private void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (args.Result != ContentDialogResult.Primary) return;

        if (!TryReadSpacing(out double spacing))
        {
            args.Cancel = true;
            return;
        }

        SpacingEv = spacing;
    }

    private void UpdateBroadening()
    {
        double v = TryReadSpacing(out double spacing) ? spacing : 0.3;
        BroadeningText.Text = string.Format(CultureInfo.InvariantCulture, "Broadening: {0:0.###} eV", 2.0 * v);
    }

    /// <summary>
    /// Reads the spacing from the NumberBox. Text is preferred because Value may not be committed
    /// until focus leaves the control when the user types a number and immediately clicks Run.
    /// </summary>
    private bool TryReadSpacing(out double spacingEv)
    {
        spacingEv = 0.3;

        string text = SpacingBox.Text?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            if (TryParseSpacing(text, CultureInfo.CurrentCulture, out spacingEv)
                || TryParseSpacing(text, CultureInfo.InvariantCulture, out spacingEv))
                return true;
        }

        double val = SpacingBox.Value;
        if (double.IsFinite(val) && val > 0)
        {
            spacingEv = val;
            return true;
        }

        return false;
    }

    private static bool TryParseSpacing(string text, CultureInfo culture, out double spacingEv)
    {
        spacingEv = 0;
        if (!double.TryParse(text, NumberStyles.Float, culture, out double v) || v <= 0)
            return false;
        spacingEv = v;
        return true;
    }
}
