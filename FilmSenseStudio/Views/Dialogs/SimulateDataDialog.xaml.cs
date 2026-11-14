#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Data;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Collects simulation parameters: data type (ellipsometric / reflection / transmission),
/// wavelength set (Film Sense FS-4 / FS-8 presets or a custom min/max/increment range), and the
/// angle-of-incidence range (default 65 to 65 by 10, i.e. a single angle).
/// </summary>
public sealed partial class SimulateDataDialog : ContentDialog
{
    public SimulateDataDialog()
    {
        InitializeComponent();

        // The wavelength/angle values are read AFTER the dialog closes (BuildWavelengths/BuildAngles);
        // commit any typed-but-uncommitted NumberBox text when Simulate is pressed so a value typed
        // without Enter/tab is not silently ignored.
        PrimaryButtonClick += (_, _) => NumberBoxCommit.CommitAll(this);
    }

    private void WavelengthSetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Index 0 = Custom range (default), 1 = FS-8, 2 = FS-4.
        if (CustomRangePanel != null)
            CustomRangePanel.Visibility = WavelengthSetCombo.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>True when the user wants a dynamic (time-series) simulation that sweeps the model's
    /// Min/Max/Increment parameters over time, rather than a single static spectrum.</summary>
    public bool IsDynamicSimulation => DynamicToggle.IsChecked == true;

    public SampleDataType SelectedDataType => DataTypeCombo.SelectedIndex switch
    {
        1 or 3 => SampleDataType.Reflection,
        2 or 4 => SampleDataType.Transmission,
        _ => SampleDataType.Ellipsometry,
    };

    /// <summary>Polarized simulation: p- and s-channels kept separate (Rp/Rs or Tp/Ts).</summary>
    public bool IsPolarized => DataTypeCombo.SelectedIndex is 3 or 4;

    /// <summary>Amplitude coefficients (|r|, |t| = sqrt of intensity) instead of intensity.</summary>
    public bool AmplitudeChannels => IsPolarized && AmplitudeToggle.IsChecked == true;

    private void DataTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AmplitudeToggle != null)
            AmplitudeToggle.Visibility = IsPolarized ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<LedLineshape> SelectedPresetLeds()
    {
        // The shared factory table (FsLedDefaults) already deep-clones and orders UV-first.
        return WavelengthSetCombo.SelectedIndex switch
        {
            1 => FsLedDefaults.LedsFor(isFs8: true),
            2 => FsLedDefaults.LedsFor(isFs8: false),
            _ => null,   // 0 = Custom range (no instrument preset)
        };
    }

    /// <summary>Wavelength grid from the chosen preset or custom range; null when invalid.</summary>
    public double[] BuildWavelengths()
    {
        switch (WavelengthSetCombo.SelectedIndex)
        {
            case 1: // FS-8
            case 2: // FS-4
                return SelectedPresetLeds().Select(ls => ls.P).ToArray();
            default: // 0 = Custom range
                double min = WlMinBox.Value, max = WlMaxBox.Value, step = WlStepBox.Value;
                if (!double.IsFinite(min) || !double.IsFinite(max) || !double.IsFinite(step)
                    || step <= 0 || max < min)
                    return null;

                var list = new List<double>();
                for (double w = min; w <= max + 1e-9 && list.Count < 100000; w += step)
                    list.Add(Math.Round(w, 6));
                return list.Count > 0 ? list.ToArray() : null;
        }
    }

    /// <summary>
    /// Measured LED spectral lineshapes for the FS-4 / FS-8 presets, so simulated data behaves
    /// like real instrument data: the model's LED correction applies during simulation and in
    /// later fits. Custom wavelength ranges represent an ideal source (null). Entries are cloned
    /// so callers can never mutate the shared table.
    /// </summary>
    public List<LedLineshape> BuildLineshapes() => SelectedPresetLeds();   // already cloned by FsLedDefaults

    /// <summary>Angle list from start/stop/step (always includes the start angle); null when invalid.</summary>
    public List<double> BuildAngles()
    {
        double start = AngleStartBox.Value, stop = AngleStopBox.Value, step = AngleStepBox.Value;
        if (!double.IsFinite(start) || !double.IsFinite(stop)) return null;
        if (!double.IsFinite(step) || step <= 0) step = 10;

        if (stop < start) (start, stop) = (stop, start);

        // No practical cap on the angle count — 0..90 by 0.1 is a legitimate sweep. The bound
        // below only stops runaway inputs (a near-zero step would enqueue millions of forward
        // computations); index-based stepping keeps the endpoint exact (no accumulation drift).
        int count = (int)Math.Floor((stop - start) / step + 1e-9) + 1;
        count = Math.Clamp(count, 1, 100_000);

        var angles = new List<double>(count);
        for (int i = 0; i < count; i++)
            angles.Add(Math.Round(start + i * step, 4));
        return angles;
    }
}
