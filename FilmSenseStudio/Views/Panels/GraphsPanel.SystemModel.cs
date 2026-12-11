#nullable enable
using System.Linq;
using FilmSenseStudio.SystemModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// System Model mode in the Graphs panel: the chip strip (System, BS1..BS4), the record slider (the time-point slider
/// re-used for the file's records), the Dynamic tab's values vs record time or temperature, and the Matrix tab (the
/// system matrix and its inverse, <see cref="Controls.SystemMatrixView"/>).
/// </summary>
public sealed partial class GraphsPanel
{
    /// <summary>Trajectory plots are hidden, not removed: set to false to bring the Trajectory button back.</summary>
    private const bool TrajectoryHidden = true;

    private SystemModelState? _systemShown;

    private void OnSystemModelChanged()
    {
        // A new simulation opens on the Matrix tab (there is no measurement to plot).
        var s = _session.CurrentSystemModel;
        if (!ReferenceEquals(s, _systemShown))
        {
            _systemShown = s;
            if (s?.Data.IsSimulation == true)
            {
                SetTabShown(TabMatrix, true);
                PlotSelector.SelectedItem = TabMatrix;
            }
        }
        RebuildSystemChips();
        RefreshAll();
        if (DynamicPlot.Visibility == Visibility.Visible)
        {
            RebuildDynamicControls();
            RefreshDynamicPlot();
        }
    }

    private void OnSystemBatchChanged()
    {
        if (DynamicPlot.Visibility != Visibility.Visible) return;
        RebuildDynamicControls();
        RefreshDynamicPlot();
    }

    /// <summary>Chips and controls that only exist in (or make no sense in) System Model mode.</summary>
    private void SyncSystemChrome()
    {
        bool system = _session.IsSystemMode;
        SystemChipsBar.Visibility = system ? Visibility.Visible : Visibility.Collapsed;
        SetTabShown(TabMatrix, system);
        // A Mueller matrix measurement's Data Type (Spectral tab; it has N, C, S as well as its elements); its elements
        // have no trajectory, its N, C, S do.
        bool muellerType = _session.MeasuredIsMuellerNcs && PlotSelector.SelectedItem == TabSpectral;
        DataTypeCombo.Visibility = muellerType ? Visibility.Visible : Visibility.Collapsed;
        if (muellerType && DataTypeCombo.SelectedIndex != (_vm.MuellerElements ? 1 : 0))
        {
            _syncingDataType = true;
            DataTypeCombo.SelectedIndex = _vm.MuellerElements ? 1 : 0;
            _syncingDataType = false;
        }
        bool elements = _vm.ShowsMuellerElements;
        // Trajectory plots are hidden (TrajectoryHidden): the button is never shown; everything behind it is kept.
        bool noTrajectory = TrajectoryHidden || system || elements || _vm.MeasuredIsPsiOnly;   // Psi-only data: its Delta, C, S are placeholders
        TrajectoryToggle.Visibility = noTrajectory ? Visibility.Collapsed : Visibility.Visible;
        if (noTrajectory && _vm.IsTrajectory) _vm.IsTrajectory = false;
        SystemXAxisCombo.Visibility = system && PlotSelector.SelectedItem == TabDynamic ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Rebuilds the chip strip when its chips changed (labels show a beam splitter's full Mueller form);
    /// otherwise only re-checks the selected chip (a chip click must not remove its own button).</summary>
    private void RebuildSystemChips()
    {
        var s = _session.CurrentSystemModel;
        var labels = s == null ? new System.Collections.Generic.List<string>()
            : new[] { "System" }.Concat(s.BeamSplitters.Select(c => c.Form == BeamSplitterForm.Full ? $"{c.Name} (full)" : c.Name)).ToList();
        var current = SystemChipsBar.Children.OfType<ToggleButton>().Select(b => (b.Content as TextBlock)?.Text ?? string.Empty).ToList();
        if (!labels.SequenceEqual(current))
        {
            SystemChipsBar.Children.Clear();
            for (int i = 0; i < labels.Count; i++)
            {
                int chip = i - 1;
                var b = new ToggleButton
                {
                    MinHeight = 28,
                    Padding = new Thickness(10, 2, 10, 2),
                    Content = new TextBlock { FontSize = 12, Text = labels[i] },
                    Tag = chip,
                };
                ToolTipService.SetToolTip(b, chip < 0
                    ? "System parameters: compensator, lens, detector rotation, gains, and the beam splitters' angles and azimuths."
                    : $"BS{chip + 1}: the beam splitter's plate (substrate and films), edited in the layer editor. Right-click for its Mueller form and LED averaging.");
                b.Click += (_, _) =>
                {
                    _session.SelectSystemChip(chip);   // ignored while a system fit runs: the checks go back to the active chip
                    SyncSystemChipChecks();
                };
                if (chip >= 0) b.ContextFlyout = MakeBeamSplitterMenu(chip);
                SystemChipsBar.Children.Add(b);
            }
        }
        SyncSystemChipChecks();
    }

    private void SyncSystemChipChecks()
    {
        foreach (var b in SystemChipsBar.Children.OfType<ToggleButton>())
            b.IsChecked = b.Tag is int chip && chip == _session.SystemActiveChip;
    }

    private MenuFlyout MakeBeamSplitterMenu(int k)
    {
        var fs1 = new RadioMenuFlyoutItem { Text = "Mueller matrix: FS-1 compatible (no phase)", GroupName = $"BsForm{k}" };
        var full = new RadioMenuFlyoutItem { Text = "Mueller matrix: full (phase and depolarization)", GroupName = $"BsForm{k}" };
        var average = new ToggleMenuFlyoutItem { Text = "Average over the LED spectrum (WvlCal lineshape)" };
        var reset = new MenuFlyoutItem { Text = "Reset to bare fused silica" };

        BeamSplitterChip? Chip() => _session.CurrentSystemModel is { } s && k < s.BeamSplitters.Count ? s.BeamSplitters[k] : null;
        fs1.Click += (_, _) => { if (Chip() is { } c) _session.SetBeamSplitterOptions(k, BeamSplitterForm.Fs1Compatible, c.AverageOverLed); };
        full.Click += (_, _) => { if (Chip() is { } c) _session.SetBeamSplitterOptions(k, BeamSplitterForm.Full, c.AverageOverLed); };
        average.Click += (_, _) => { if (Chip() is { } c) _session.SetBeamSplitterOptions(k, c.Form, average.IsChecked); };
        reset.Click += (_, _) => _session.ResetBeamSplitter(k);

        var menu = new MenuFlyout();
        menu.Items.Add(fs1);
        menu.Items.Add(full);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(average);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(reset);
        menu.Opening += (_, _) =>
        {
            if (Chip() is not { } c) return;
            fs1.IsChecked = c.Form == BeamSplitterForm.Fs1Compatible;
            full.IsChecked = c.Form == BeamSplitterForm.Full;
            average.IsChecked = c.AverageOverLed;
            // A system fit under way uses the chip's form and plate until it ends.
            bool idle = !_session.IsSystemFitRunning;
            fs1.IsEnabled = full.IsEnabled = reset.IsEnabled = idle;
            average.IsEnabled = idle && _session.CurrentSystemModel?.Data.Lineshapes != null;
        };
        return menu;
    }

    /// <summary>The time-point slider selects the record (Spectral and Dynamic tabs, files with several records).</summary>
    private void RefreshSystemRecordSlider()
    {
        var s = _session.CurrentSystemModel;
        int count = s?.Data.Records.Count ?? 0;
        bool onTab = PlotSelector.SelectedItem == TabSpectral || PlotSelector.SelectedItem == TabDynamic;
        bool show = count > 1 && onTab;
        DynamicPointSlider.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DynamicPointLabel.Visibility = DynamicPointSlider.Visibility;
        if (PlayCaptureButton.IsChecked == true) PlayCaptureButton.IsChecked = false;
        PlayCaptureButton.Visibility = Visibility.Collapsed;
        if (!show || s == null) return;

        _syncingDynamic = true;
        try
        {
            DynamicPointSlider.Maximum = count - 1;
            DynamicPointSlider.Value = s.RecordIndex;
            UpdateSystemRecordLabel();
        }
        finally { _syncingDynamic = false; }
    }

    private void UpdateSystemRecordLabel()
    {
        var s = _session.CurrentSystemModel;
        if (s == null) return;
        var r = s.Record;
        string temp = double.IsFinite(r.Temperature) ? $" · {r.Temperature:0.0} °C" : string.Empty;
        DynamicPointLabel.Text = $"{r.TimeHours:0.##} h{temp}  ({s.RecordIndex + 1}/{s.Data.Records.Count})";
    }

    private void RebuildSystemDynamicControls()
    {
        var s = _session.CurrentSystemModel;
        if (s == null) return;
        _vm.RefreshDataParameters();   // the Dynamic tab's menu: its selection set IsDynamicMode

        _syncingDynamic = true;
        try
        {
            // The λ dropdown picks LEDs; nothing selected = every LED.
            var labels = s.Data.Wavelengths.Select(w => $"{w:0} nm").ToList();
            bool same = DynamicWavelengthList.Items.Count == labels.Count
                && labels.Select((l, i) => Equals(DynamicWavelengthList.Items[i], l)).All(x => x);
            if (!same)
            {
                DynamicWavelengthList.Items.Clear();
                foreach (var l in labels) DynamicWavelengthList.Items.Add(l);
            }
            string p = _vm.SelectedDataParameter ?? string.Empty;
            bool perLed = p is not ("Temperature" or "Source temperature" or "Align X" or "Align Y");
            DynamicWavelengthButton.Visibility = DynamicPlot.Visibility == Visibility.Visible && perLed
                ? Visibility.Visible : Visibility.Collapsed;
            UpdateDynamicWavelengthButtonText();
        }
        finally { _syncingDynamic = false; }
        RefreshSystemRecordSlider();
    }

    private void RefreshSystemDynamicPlot()
    {
        var s = _session.CurrentSystemModel;
        if (s == null) return;
        var (series, xTitle, title) = _vm.BuildSystemDynamicSeries(_vm.SelectedDataParameter, SelectedDynamicWavelengths());

        // Cursor at the selected record.
        DynamicPlot.XReferenceLines.Clear();
        var r = s.Record;
        double x = _vm.SystemXAxis switch { 1 => r.Temperature, 2 => r.SourceTemperature, _ => r.TimeHours };
        if (s.Data.Records.Count > 1 && double.IsFinite(x))
            DynamicPlot.XReferenceLines.Add((x, $"record {s.RecordIndex + 1}", null));

        DynamicPlot.EmptyAxes = Controls.EmptyAxesSpec.Generic(xTitle);
        DynamicPlot.SetSeriesAndRedraw(series, xTitle, title);
    }

    /// <summary>A plain click on the plot vs time selects the nearest record.</summary>
    private void SelectSystemRecordAt(PointerRoutedEventArgs e)
    {
        var s = _session.CurrentSystemModel;
        if (s == null || _vm.SystemXAxis != 0 || s.Data.Records.Count < 2) return;
        var pos = e.GetCurrentPoint(DynamicPlot).Position;
        if (!DynamicPlot.TryGetDataAtControlPoint(pos, out double dataX, out _) || RefusedWhileBusy(DynamicPlot)) return;
        _session.SetSystemRecord(NearestTimeIndex(s.Data.Records.Select(rec => rec.TimeHours).ToArray(), dataX));
    }

    private void SystemXAxisCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm == null || DynamicPlot == null) return;
        _vm.SystemXAxis = SystemXAxisCombo.SelectedIndex;
        if (DynamicPlot.Visibility == Visibility.Visible) RefreshDynamicPlot();
    }
}
