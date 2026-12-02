#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Calibration;
using FilmSenseStudio.Data;
using FilmSenseStudio.Production;
using FilmSenseStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

using static ProductionTables;

/// <summary>
/// Factory Setup ▸ Instrument ▸ Wavelength Calibration: the view of the <see cref="WavelengthCalProcedure"/>
/// singleton — the step list, the current instruction (with the alignment graphic and progress when a step needs
/// them), this run's results as recorded in the production history, and the procedure settings (model, pad
/// starting thicknesses, which lineshape values are fitted — session edits until Save).
/// </summary>
public sealed partial class WavelengthCalProcedureView : UserControl
{
    private readonly WavelengthCalProcedure _proc = WavelengthCalProcedure.Current;

    public WavelengthCalProcedureView()
    {
        InitializeComponent();
        DataContext = _proc;
        AlignMonitor.DataContext = _proc.Measurement;
        Loaded += (_, _) =>
        {
            _proc.RecordChanged += QueueRender;
            _proc.PropertyChanged += OnProcedureChanged;
            ProductionHistory.Changed += QueueRender;
            ProductionAlarms.Changed += QueueRender;
            WvlCalProcedureSettings.Changed += OnSettingsChanged;
            RenderRun();
            BuildSettings();
        };
        Unloaded += (_, _) =>
        {
            _proc.RecordChanged -= QueueRender;
            _proc.PropertyChanged -= OnProcedureChanged;
            ProductionHistory.Changed -= QueueRender;
            ProductionAlarms.Changed -= QueueRender;
            WvlCalProcedureSettings.Changed -= OnSettingsChanged;
        };
    }

    private void OnProcedureChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WavelengthCalProcedure.InstrumentIndex) or nameof(WavelengthCalProcedure.IsRunning))
            DispatcherQueue.TryEnqueue(BuildSettings);
    }

    private void OnSettingsChanged() => DispatcherQueue.TryEnqueue(ShowSettingsState);

    private bool _renderQueued;

    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _renderQueued = false;
            RenderRun();
        });
    }

    // ---- this run's results ----------------------------------------------------------------------------

    private void RenderRun()
    {
        RunResults.Children.Clear();
        if (_proc.RecordId is not { } id) return;
        List<ProductionRecord> all;
        try { all = ProductionHistory.Records; }
        catch { return; }
        if (all.FirstOrDefault(r => r.Id == id) is not { } rec) return;

        RunResults.Children.Add(new TextBlock
        {
            Text = $"This run — {rec.Unit}, {rec.InstrumentType}{(rec.Pinhole != null ? $" ({rec.Pinhole})" : "")}, " +
                   $"{rec.Date:yyyy-MM-dd HH:mm} — {rec.ProcedureStatus ?? ""}",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 2), TextWrapping = TextWrapping.Wrap,
        });

        if (rec.Leds.Count > 0)
        {
            Title("Spectrometer calibration", rec.Stage(CalStageKind.SpectrometerCal));
            ProductionCheck.CheckResult? check = null;
            try { check = ProductionCheck.CheckRecord(rec, all); } catch (Exception ex) { AppLog.Error("Procedure view: LED check failed", ex); }
            int[] fields = ProductionCheck.CheckedFields;
            var leds = rec.Leds;
            RunResults.Children.Add(LedTable(leds.Count, (led, k) => FieldText(fields[k], leds[led][fields[k]]), check));
        }
        foreach (var stage in rec.Stages ?? new())
        {
            if (stage.Kind == CalStageKind.SpectrometerCal) continue;
            Title(stage.Kind, stage);
            if (stage.Values.Count == 0) continue;
            List<ProductionCheck.ValueCheck>? checks = null;
            try { checks = ProductionCheck.CheckStage(rec, stage, all); } catch (Exception ex) { AppLog.Error("Procedure view: stage check failed", ex); }
            RunResults.Children.Add(new ScrollViewer
            {
                Content = StageTable(stage, checks), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
        }
        if (rec.FinalLeds is { Count: > 0 } final)
        {
            Title("Final LED lineshapes", null);
            ProductionCheck.CheckResult? fc = null;
            try { fc = ProductionCheck.CheckFinalLeds(rec, all); } catch (Exception ex) { AppLog.Error("Procedure view: final check failed", ex); }
            int[] fields = ProductionCheck.FinalFields;
            RunResults.Children.Add(LedTable(final.Count, (led, k) => FieldText(fields[k], final[led][fields[k]]), fc, fields));
        }
    }

    private void Title(string text, CalStage? stage)
    {
        string flags = stage == null ? "" : string.Join(" · ", new[]
        {
            stage.Cancelled ? "cancelled" : null, stage.Failed ? "FAILED" : null, stage.OverLimit ? "over the limit" : null,
            stage.Alarm ? "outside the production limits" : null, stage.Continued ? "continued anyway" : null, stage.Note,
        }.Where(s => !string.IsNullOrEmpty(s)));
        var t = new TextBlock
        {
            Text = flags.Length > 0 ? $"{text}  ·  {flags}" : text, FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 1), TextWrapping = TextWrapping.Wrap,
        };
        // Continued: the operator went on past a problem (Continue is only offered then), e.g. a value that isn't a number.
        if (stage != null && (stage.Failed || stage.Cancelled || stage.OverLimit || stage.Alarm || stage.Continued))
            t.Foreground = ThemeBrush("SystemFillColorCriticalBrush");
        RunResults.Children.Add(t);
    }

    // ---- procedure settings --------------------------------------------------------------------------------

    private TextBlock? _settingsState;

    private void BuildSettings()
    {
        SettingsPanel.Children.Clear();
        bool editable = !_proc.IsRunning;

        // Wavelength-cal model.
        var modelText = new TextBlock { Text = WvlCalProcedureSettings.ModelPath, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var browse = new Button { Content = "Choose model…", IsEnabled = editable, Padding = new Thickness(10, 3, 10, 3) };
        browse.Click += (_, _) =>
        {
            try
            {
                IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                string start = System.IO.Path.GetDirectoryName(WvlCalProcedureSettings.ModelPath) is { Length: > 0 } d && System.IO.Directory.Exists(d)
                    ? d : WvlCalArchive.ArchiveRoot;
                var files = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Wavelength-cal model", ".mod");
                if (files.Length > 0) { WvlCalProcedureSettings.ModelPath = files[0]; BuildSettings(); }
            }
            catch (Exception ex) { AppLog.Error("Procedure settings: choosing the model failed", ex); }
        };
        var reset = new Button { Content = "Use the converted FS-1 model", IsEnabled = editable, Padding = new Thickness(10, 3, 10, 3) };
        ToolTipService.SetToolTip(reset, $"WvlCal Aniso (converted from the FS-1's WvlCal Aniso.txt), saved as {WvlCalModel.DefaultFileName} in the " +
                                         "Wavelength Cal folder on first use — open it in Analysis to view or change it.");
        reset.Click += (_, _) => { WvlCalProcedureSettings.ModelPath = WvlCalModel.DefaultPath; BuildSettings(); };
        SettingsPanel.Children.Add(Section("Wavelength-cal model"));
        SettingsPanel.Children.Add(modelText);
        SettingsPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { browse, reset } });

        // Pad starting thicknesses.
        SettingsPanel.Children.Add(Section("Pads: starting thickness (nm)"));
        var pads = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var start = WvlCalProcedureSettings.PadStartNm;
        for (int i = 0; i < start.Length; i++)
        {
            int idx = i;
            var box = new NumberBox
            {
                Header = WvlCalModel.PadNames[i], Value = start[i], Width = 110, Minimum = 100, Maximum = 20000,
                SmallChange = 10, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, IsEnabled = editable,
            };
            box.ValueChanged += (_, e) =>
            {
                if (!double.IsFinite(e.NewValue) || e.NewValue <= 0) return;
                var v = WvlCalProcedureSettings.PadStartNm;
                v[idx] = e.NewValue;
                WvlCalProcedureSettings.PadStartNm = v;
            };
            pads.Children.Add(box);
        }
        SettingsPanel.Children.Add(pads);
        SettingsPanel.Children.Add(Note("Each pad's thickness is searched within ±15 % of these values, then fitted."));

        // Lineshape values fitted (the FS-1's "Use Wvl Offset" set).
        int ledCount = _proc.IsFs8 ? 8 : 4;
        SettingsPanel.Children.Add(Section($"Lineshape values fitted ({_proc.InstrumentText})"));
        var terms = WvlCalProcedureSettings.Terms(ledCount).ToHashSet();
        int[] fields = ProductionCheck.FinalFields;
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 0 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        foreach (var _ in fields) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        for (int r = 0; r <= ledCount; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int k = 0; k < fields.Length; k++) grid.Children.Add(Cell(FieldHeader(fields[k]).Replace(" (nm)", ""), k + 1, 0, header: true));
        var nominal = FsLedDefaults.LedsFor(_proc.IsFs8);
        for (int led = 0; led < ledCount; led++)
        {
            var label = Cell($"LED {led + 1} ({nominal[led].P:0})", 0, led + 1);
            label.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(label);
            for (int k = 0; k < fields.Length; k++)
            {
                var term = new LineshapeTerm(led, fields[k]);
                var cb = new CheckBox { IsChecked = terms.Contains(term), MinWidth = 0, Padding = new Thickness(0), IsEnabled = editable };
                cb.Checked += (_, _) => SetTerm(ledCount, term, true);
                cb.Unchecked += (_, _) => SetTerm(ledCount, term, false);
                Grid.SetColumn(cb, k + 1); Grid.SetRow(cb, led + 1);
                grid.Children.Add(cb);
            }
        }
        SettingsPanel.Children.Add(grid);
        var defaults = new Button { Content = "FS-1 defaults", IsEnabled = editable, Padding = new Thickness(10, 3, 10, 3) };
        ToolTipService.SetToolTip(defaults, "The FS-1 Cal/Test page's default Use Wvl Offset terms.");
        defaults.Click += (_, _) => { WvlCalProcedureSettings.SetTerms(ledCount, WvlCalFit.DefaultTerms(ledCount)); BuildSettings(); };
        SettingsPanel.Children.Add(defaults);

        // Save.
        var save = new Button { Content = "Save", IsEnabled = editable, Padding = new Thickness(12, 3, 12, 3) };
        ToolTipService.SetToolTip(save, "Make these settings the defaults. Unsaved changes apply only until the software is restarted.");
        save.Click += (_, _) => WvlCalProcedureSettings.Save();
        _settingsState = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        SettingsPanel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { save, _settingsState } });
        SettingsPanel.Children.Add(Note("The RMSE limits and the production-check tolerances are in Factory Setup ▸ Production History ▸ Alarm settings."));
        ShowSettingsState();
    }

    private static void SetTerm(int ledCount, LineshapeTerm term, bool on)
    {
        var terms = WvlCalProcedureSettings.Terms(ledCount);
        if (on) terms.Add(term); else terms.Remove(term);
        WvlCalProcedureSettings.SetTerms(ledCount, terms);
    }

    private void ShowSettingsState()
    {
        if (_settingsState == null) return;
        bool unsaved = WvlCalProcedureSettings.Unsaved;
        _settingsState.Text = unsaved ? "Not saved" : "Saved";
        _settingsState.Foreground = ThemeBrush(unsaved ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
    }

    private static TextBlock Section(string text) =>
        new() { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };

    private static TextBlock Note(string text) =>
        new() { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("TextFillColorSecondaryBrush") };
}
