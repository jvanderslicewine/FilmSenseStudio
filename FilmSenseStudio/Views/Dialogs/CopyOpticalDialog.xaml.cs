using FilmSenseStudio.Analysis;
using FilmSenseStudio.Services;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Dialogs;

public sealed partial class CopyOpticalDialog : ContentDialog
{
    private readonly double[]? _measuredNm;

    /// <summary>Selected wavelengths in nm, or null if cancelled / invalid.</summary>
    public double[]? ResultWavelengthsNm { get; private set; }

    public CopyOpticalDialog(double[]? measuredNm)
    {
        InitializeComponent();

        _measuredNm = measuredNm;
        MeasuredRadio.IsEnabled = measuredNm is { Length: > 0 };

        UnitHint.Text = $"Wavelengths in {UnitConverter.WavelengthSuffix}.";

        // Defaults from the measured range (in display units).
        double loNm = measuredNm is { Length: > 0 } ? measuredNm[0] : 250;
        double hiNm = measuredNm is { Length: > 0 } ? measuredNm[^1] : 1000;
        MinBox.Value = UnitConverter.WavelengthToDisplay(loNm);
        MaxBox.Value = UnitConverter.WavelengthToDisplay(hiNm);
        StepBox.Value = UnitConverter.WavelengthToDisplay(2.0) is var s && s > 0 ? s : 2.0;

        // Commit typed-but-uncommitted NumberBox text BEFORE OnPrimary reads the values.
        PrimaryButtonClick += (_, _) => NumberBoxCommit.CommitAll(this);
        PrimaryButtonClick += OnPrimary;
    }

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (MeasuredRadio.IsChecked == true)
        {
            ResultWavelengthsNm = _measuredNm;
            return;
        }

        double minNm = UnitConverter.WavelengthToCanonical(MinBox.Value);
        double maxNm = UnitConverter.WavelengthToCanonical(MaxBox.Value);
        double stepNm = UnitConverter.WavelengthToCanonical(StepBox.Value);

        if (double.IsNaN(minNm) || double.IsNaN(maxNm) || double.IsNaN(stepNm) || maxNm <= minNm || stepNm <= 0)
        {
            args.Cancel = true;
            return;
        }

        ResultWavelengthsNm = AnalysisSession.BuildGrid(minNm, maxNm, stepNm);
    }
}
