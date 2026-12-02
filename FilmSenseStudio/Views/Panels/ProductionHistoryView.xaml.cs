#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Data;
using FilmSenseStudio.Production;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

using static ProductionTables;

/// <summary>
/// Factory Setup ▸ Production History: every calibration value reported for each system, each re-checked
/// against the CURRENT production history (that system left out, as for a new calibration) — values
/// outside the production limits are red, with the average and range on hover; an RMSE over its fixed
/// Wavelength Calibration limit is red with the limit on hover.
///  • One system, All data (the default when a system is picked): each of its records, newest first — the
///    spectrometer lineshapes, every procedure step's values, and the final lineshapes.
///  • One quantity (an LED's lineshape, or a step value such as the straight-through RMSE) across every
///    record shown, by date, with the average and σ of the rows.
/// The filter choices are STATIC (kept while clicking around; the view is recreated on every navigation);
/// the single quantity is remembered across restarts (default: the LED nearest 633 nm).
/// </summary>
public sealed partial class ProductionHistoryView : UserControl
{
    private readonly ProductionHistoryViewModel _vm = new();

    public ProductionHistoryView()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.Changed += QueueRender;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProductionHistoryViewModel.AlarmsUnsaved)) ShowAlarmState();
        };
        Loaded += (_, _) => { _vm.Attach(); ShowAlarmState(); };
        Unloaded += (_, _) => _vm.Detach();
    }

    /// <summary>An unsaved alarm-setting edit shows in the caution color so it isn't missed.</summary>
    private void ShowAlarmState() =>
        AlarmStatus.Foreground = ThemeBrush(_vm.AlarmsUnsaved ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");

    private bool _renderQueued;

    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _renderQueued = false;
            Render();
        });
    }

    // ---- filters -----------------------------------------------------------------------------------------

    private enum QuantityKind { All, Led, FinalLed, StageValue }

    /// <summary>A Quantity entry: All data, an LED (spectrometer or final lineshapes) or a step value.</summary>
    private sealed record Quantity(string Key, string Label, QuantityKind Kind, double Nm = 0, string? Stage = null, string? Value = null);

    private static string? _system;               // system key (ProductionHistory.SystemKeys); null = all systems
    private static string? _type;                 // null = all instrument types ("FS-8" / "FS-4")
    private static string? _pinhole;              // null = all pinholes
    private static bool _systemAllData = true;    // one system: All data (default) or the single quantity
    private const string NoPinhole = "Pinhole not recorded";
    private const string QuantityKeySetting = "Production.HistoryQuantity";
    private const string DefaultQuantityKey = "led:633";

    private Dictionary<string, string> _systemById = new();     // record Id → system key
    private Dictionary<string, string> _systemLabels = new();   // system key → display name
    private readonly List<string> _systemChoices = new();
    private readonly List<Quantity> _quantities = new();
    private bool _populating;

    /// <summary>The single quantity last chosen (remembered across restarts).</summary>
    private static string QuantityKey
    {
        get
        {
            try
            {
                if (Windows.Storage.ApplicationData.Current.LocalSettings.Values[QuantityKeySetting] is string s) return s;
                // Before the Production History section: the remembered history wavelength.
                if (Windows.Storage.ApplicationData.Current.LocalSettings.Values["WvlCal.HistoryLedNm"] is double nm) return $"led:{nm:0}";
            }
            catch { /* no storage: default */ }
            return DefaultQuantityKey;
        }
        set
        {
            try { Windows.Storage.ApplicationData.Current.LocalSettings.Values[QuantityKeySetting] = value; }
            catch { /* not remembered */ }
        }
    }

    private void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populating) return;
        if (sender == SystemFilter)
        {
            int s = SystemFilter.SelectedIndex - 1;
            _system = s >= 0 && s < _systemChoices.Count ? _systemChoices[s] : null;
            _systemAllData = true;   // one system opens on all its data
        }
        else if (sender == TypeFilter)
            _type = TypeFilter.SelectedIndex > 0 ? TypeFilter.SelectedItem as string : null;
        else if (sender == PinholeFilter)
            _pinhole = PinholeFilter.SelectedIndex > 0 ? PinholeFilter.SelectedItem as string : null;
        else if (QuantityFilter.SelectedIndex >= 0 && QuantityFilter.SelectedIndex < _quantities.Count)
        {
            var q = _quantities[QuantityFilter.SelectedIndex];
            _systemAllData = q.Kind == QuantityKind.All;
            if (q.Kind != QuantityKind.All) QuantityKey = q.Key;
        }
        Render();
    }

    private static string PinholeKey(ProductionRecord r) => r.Pinhole ?? NoPinhole;

    private string? SystemOf(ProductionRecord r) => _systemById.GetValueOrDefault(r.Id);

    /// <summary>A record's system name ("fs20", or "fs20 (from 2026-09-28)" when the name was reused).</summary>
    private string SystemLabel(ProductionRecord r) =>
        SystemOf(r) is { } k && _systemLabels.TryGetValue(k, out var label) ? label : r.Unit;

    private List<ProductionRecord> ShownRecords() => _vm.Records
        .Where(r => (_system == null || SystemOf(r) == _system)
                    && (_type == null || r.InstrumentType == _type)
                    && (_pinhole == null || PinholeKey(r) == _pinhole))
        .OrderByDescending(r => r.Date).ToList();

    /// <summary>The index of the LED within ±10 nm of <paramref name="nm"/> (FS-8 and FS-4 alike), or -1.</summary>
    private static int LedNear(List<double[]>? leds, double nm)
    {
        if (leds == null) return -1;
        int best = -1;
        for (int i = 0; i < leds.Count; i++)
        {
            double d = Math.Abs(leds[i][ProductionCheck.FEn] - nm);
            if (d <= ProductionCheck.SeedMatchNm && (best < 0 || d < Math.Abs(leds[best][ProductionCheck.FEn] - nm))) best = i;
        }
        return best;
    }

    /// <summary>(Re)builds the dropdowns from the history: systems, types, pinholes, and the quantities the
    /// shown records have — led by "All data" when one system is selected.</summary>
    private void PopulateFilters()
    {
        _populating = true;
        try
        {
            var all = _vm.Records;
            _systemById = ProductionHistory.SystemKeys(all);
            _systemLabels = ProductionHistory.SystemLabels(_systemById.Values);
            _systemChoices.Clear();
            _systemChoices.AddRange(_systemLabels.OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase).Select(kv => kv.Key));
            int si = _system == null ? 0 : _systemChoices.IndexOf(_system) + 1;
            if (si <= 0) _system = null;
            SetItems(SystemFilter, _systemChoices.Select(k => _systemLabels[k]).Prepend("All systems").ToList(), Math.Max(0, si));

            var types = all.Select(r => r.InstrumentType).Distinct().OrderByDescending(t => t, StringComparer.Ordinal).ToList();
            int ti = _type == null ? 0 : types.IndexOf(_type) + 1;
            if (ti <= 0) _type = null;
            SetItems(TypeFilter, types.Prepend("All types").ToList(), Math.Max(0, ti));

            var pinholes = all.Select(PinholeKey).Distinct()
                .OrderBy(p => p == NoPinhole).ThenByDescending(p => p, StringComparer.Ordinal).ToList();
            int pi = _pinhole == null ? 0 : pinholes.IndexOf(_pinhole) + 1;
            if (pi <= 0) _pinhole = null;
            SetItems(PinholeFilter, pinholes.Prepend("All pinholes").ToList(), Math.Max(0, pi));

            // Quantities the shown records have.
            var shown = ShownRecords();
            _quantities.Clear();
            if (_system != null) _quantities.Add(new Quantity("all", "All data", QuantityKind.All));
            foreach (var led in FsLedDefaults.Fs8Table)
                if (shown.Any(r => LedNear(r.Leds, led.P) >= 0))
                    _quantities.Add(new Quantity($"led:{led.P:0}", $"LED {led.P:0} nm", QuantityKind.Led, led.P));
            foreach (var led in FsLedDefaults.Fs8Table)
                if (shown.Any(r => LedNear(r.FinalLeds, led.P) >= 0))
                    _quantities.Add(new Quantity($"final:{led.P:0}", $"LED {led.P:0} nm (final)", QuantityKind.FinalLed, led.P));
            foreach (var kind in CalStageKind.Order)
            {
                var names = new List<string>();
                foreach (var r in shown)
                    if (r.Stage(kind) is { } st)
                        foreach (var n in st.Values.Keys)
                            if (!names.Contains(n)) names.Add(n);
                foreach (var n in names)
                    _quantities.Add(new Quantity($"stage:{kind}|{n}", $"{CalStageKind.Short(kind)} · {n}", QuantityKind.StageValue, Stage: kind, Value: n));
            }

            int qi = _system != null && _systemAllData ? 0 : SelectedQuantityIndex();
            SetItems(QuantityFilter, _quantities.Select(q => q.Label).ToList(), _quantities.Count == 0 ? -1 : Math.Max(0, qi));
        }
        finally
        {
            _populating = false;
        }
    }

    /// <summary>The remembered single quantity: the same key, else the LED nearest its wavelength, else the
    /// first single quantity.</summary>
    private int SelectedQuantityIndex()
    {
        string key = QuantityKey;
        int i = _quantities.FindIndex(q => q.Key == key);
        if (i >= 0) return i;
        if (key.StartsWith("led:", StringComparison.Ordinal) && double.TryParse(key[4..], out double nm))
        {
            int best = -1;
            for (int j = 0; j < _quantities.Count; j++)
                if (_quantities[j].Kind == QuantityKind.Led
                    && (best < 0 || Math.Abs(_quantities[j].Nm - nm) < Math.Abs(_quantities[best].Nm - nm))) best = j;
            if (best >= 0) return best;
        }
        return _quantities.FindIndex(q => q.Kind != QuantityKind.All);
    }

    /// <summary>Replaces a dropdown's entries only when they changed (rebuilding a ComboBox inside its own
    /// SelectionChanged misbehaves), then selects <paramref name="selected"/>.</summary>
    private static void SetItems(ComboBox box, List<string> items, int selected)
    {
        if (!box.Items.Select(o => o as string).SequenceEqual(items))
        {
            box.Items.Clear();
            foreach (var s in items) box.Items.Add(s);
        }
        if (box.SelectedIndex != selected) box.SelectedIndex = selected;
    }

    // ---- rendering ---------------------------------------------------------------------------------------

    private void Render()
    {
        HistoryContent.Children.Clear();
        PopulateFilters();
        ArchivePathItem.Text = $"Folder: {_vm.ArchiveRoot}";
        var all = _vm.Records;
        int RefSystems(string instrument) => all
            .Where(r => r.IncludeInReference && r.Run.FixedMixing && r.InstrumentType == instrument)
            .Select(SystemOf).Distinct().Count();
        int fs4 = RefSystems("FS-4");
        CountText.Text = $"{all.Count} record(s) · LED reference systems: FS-8 {RefSystems("FS-8")}, FS-4 {fs4}" +
                         (fs4 < ProductionCheck.OwnHistoryMinimum ? " (FS-4 seeded from FS-8 until 3)" : "") +
                         $" · {ProductionHistory.HistoryFileName} in the Wavelength Cal folder";

        // A history file that exists but cannot be read is never overwritten: say so plainly.
        if (ProductionHistory.LoadError is { } loadError)
        {
            Note(loadError + " Nothing is written to it until it can be read again — fix or replace the file, " +
                 "or check the folder is reachable.", "SystemFillColorCriticalBrush");
            return;
        }
        if (all.Count == 0)
        {
            Note("No production history yet. Build the first references with Wavelength Calibration ▸ Fit Settings ▸ " +
                 "Simulate… (refit units' recorded spectra, then Add to history). From then on every calibration sent to an " +
                 "instrument, every Wavelength Calibration procedure run, and (in Factory Setup mode) every System " +
                 "Calibration is recorded here automatically.");
            return;
        }

        var shown = ShownRecords();
        if (shown.Count == 0)
        {
            Note("No records match these filters.");
            return;
        }

        if (_system != null && _systemAllData) { RenderSystem(shown, all); return; }
        int qi = QuantityFilter.SelectedIndex;
        if (qi < 0 || qi >= _quantities.Count) return;
        var q = _quantities[qi];
        switch (q.Kind)
        {
            case QuantityKind.Led: RenderLed(shown, all, q.Nm, final: false); break;
            case QuantityKind.FinalLed: RenderLed(shown, all, q.Nm, final: true); break;
            case QuantityKind.StageValue: RenderStageValue(shown, all, q.Stage!, q.Value!); break;
        }
    }

    private void Note(string text, string brush = "TextFillColorSecondaryBrush") =>
        HistoryContent.Children.Add(new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush(brush) });

    /// <summary>One system, all data: each record (newest first) under a line with its date, instrument,
    /// source, status, Reference flag and delete — then its LED table, its steps and its final lineshapes.</summary>
    private void RenderSystem(List<ProductionRecord> log, List<ProductionRecord> all)
    {
        for (int i = 0; i < log.Count; i++)
        {
            var rec = log[i];
            var ledCheck = rec.Leds.Count > 0 ? Safe(() => ProductionCheck.CheckRecord(rec, all), rec) : null;
            var finalCheck = Safe(() => ProductionCheck.CheckFinalLeds(rec, all), rec);
            var stageChecks = (rec.Stages ?? new()).ToDictionary(s => s, s => Safe(() => ProductionCheck.CheckStage(rec, s, all), rec));

            var head = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, i == 0 ? 0 : 16, 0, 2) };
            foreach (var w in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
            var date = Cell(rec.Date.ToString("yyyy-MM-dd HH:mm"), 0, 0, header: true);
            date.FontSize = 12;
            date.VerticalAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(date, RecordTip(rec));
            head.Children.Add(date);
            head.Children.Add(HeadText(InstrumentText(rec), 1));
            head.Children.Add(HeadText(SourceShort(rec), 2));
            var (statusText, statusBrush) = RecordStatus(rec, ledCheck, finalCheck, stageChecks);
            var status = HeadText(statusText, 3);
            status.Foreground = ThemeBrush(statusBrush);
            status.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(status, statusText);
            head.Children.Add(status);
            var include = ReferenceBox(rec, 4, 0);
            include.Content = new TextBlock { Text = "Reference", FontSize = 12 };
            head.Children.Add(include);
            head.Children.Add(DeleteButton(rec, 5, 0));
            HistoryContent.Children.Add(head);

            if (rec.Leds.Count > 0)
            {
                SubTitle("Spectrometer calibration", rec.Stage(CalStageKind.SpectrometerCal));
                var leds = rec.Leds;
                int[] fields = ProductionCheck.CheckedFields;
                HistoryContent.Children.Add(LedTable(leds.Count, (led, k) => FieldText(fields[k], leds[led][fields[k]]), ledCheck));
            }
            foreach (var kind in CalStageKind.Order)
            {
                if (kind == CalStageKind.SpectrometerCal) continue;   // shown with the LED table
                foreach (var stage in (rec.Stages ?? new()).Where(s => s.Kind == kind))
                {
                    SubTitle(stage.Kind, stage);
                    if (stage.Values.Count > 0) HistoryContent.Children.Add(StageTable(stage, stageChecks.GetValueOrDefault(stage)));
                    if (!string.IsNullOrWhiteSpace(stage.Report))
                        HistoryContent.Children.Add(new TextBlock
                        {
                            Text = stage.Report, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxWidth = 900,
                            HorizontalAlignment = HorizontalAlignment.Left, Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                        });
                }
            }
            if (rec.FinalLeds is { Count: > 0 } final)
            {
                SubTitle("Final LED lineshapes (written after the wavelength-cal fit)", null);
                int[] fields = ProductionCheck.FinalFields;
                HistoryContent.Children.Add(LedTable(final.Count, (led, k) => FieldText(fields[k], final[led][fields[k]]), finalCheck, fields));
            }
        }
    }

    /// <summary>A small heading for a record's section, with the step's time and flags.</summary>
    private void SubTitle(string title, CalStage? stage)
    {
        string flags = stage == null ? "" : string.Join(" · ", new[]
        {
            stage.Time != default ? stage.Time.ToString("HH:mm") : null,
            stage.Cancelled ? "cancelled" : null,
            stage.Failed ? "FAILED" : null,
            stage.OverLimit ? "over the limit" : null,
            stage.Alarm ? "outside the production limits" : null,
            stage.Continued ? "continued anyway" : null,
            stage.Note,
        }.Where(s => !string.IsNullOrEmpty(s)));
        var t = new TextBlock
        {
            Text = flags.Length > 0 ? $"{title}  ·  {flags}" : title,
            FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 1),
            TextWrapping = TextWrapping.Wrap,
        };
        // Continued: the operator went on past a problem (Continue is only offered then), e.g. a value that isn't a number.
        if (stage != null && (stage.Failed || stage.Cancelled || stage.OverLimit || stage.Alarm || stage.Continued))
            t.Foreground = ThemeBrush("SystemFillColorCriticalBrush");
        HistoryContent.Children.Add(t);
    }

    /// <summary>A record's status against the current production history and the limits, and its color.</summary>
    private static (string Text, string Brush) RecordStatus(ProductionRecord rec, ProductionCheck.CheckResult? led,
        ProductionCheck.CheckResult? final, Dictionary<CalStage, List<ProductionCheck.ValueCheck>?> stages)
    {
        var problems = new List<string>();
        if (led is { AnyOutside: true }) problems.Add(led.OutsideList);
        if (final is { AnyOutside: true }) problems.Add("final " + final.OutsideList);
        foreach (var (stage, checks) in stages)
        {
            if (stage.Limit is { } limit && ProductionTables.LimitedValue(stage) is { } v
                && stage.Values.TryGetValue(v, out double x) && x > limit)
                problems.Add($"{CalStageKind.Short(stage.Kind)} {v} over the limit");
            if (checks != null && ProductionCheck.OutsideList(checks) is { Length: > 0 } outside)
                problems.Add($"{CalStageKind.Short(stage.Kind)} {outside}");
            if (stage.Failed) problems.Add($"{CalStageKind.Short(stage.Kind)} failed");
        }
        string procedure = rec.ProcedureStatus is { } ps ? $"{ps} · " : "";
        if (problems.Count > 0) return ($"{procedure}Outside spec: {string.Join(", ", problems)}", "SystemFillColorCriticalBrush");
        bool anyWithin = led?.Cells.Any(c => c.State == ProductionCheck.CheckState.Within) == true
                         || stages.Values.Any(c => c?.Any(x => x.State == ProductionCheck.CheckState.Within) == true);
        if (rec.ProcedureStatus == "Cancelled") return ($"{procedure}no values outside spec", "SystemFillColorCautionBrush");
        if (anyWithin) return ($"{procedure}Within spec ✓", "SystemFillColorSuccessBrush");
        if (led is { RequiresFixedMixing: true, CandidateFixedMixing: false }) return ($"{procedure}Not checked (mixing fitted)", "TextFillColorSecondaryBrush");
        return ($"{procedure}No production limit yet", "TextFillColorSecondaryBrush");
    }

    /// <summary>One LED's parameters for every record shown (rows by date), plus the average and σ of the
    /// rows. <paramref name="final"/>: the final lineshapes (after the wavelength-cal fit) instead.</summary>
    private void RenderLed(List<ProductionRecord> log, List<ProductionRecord> all, double nominalNm, bool final)
    {
        var rows = log.Select(r => (Rec: r, Leds: final ? r.FinalLeds : r.Leds))
            .Select(x => (x.Rec, x.Leds, Led: LedNear(x.Leds, nominalNm))).Where(x => x.Led >= 0).ToList();
        if (rows.Count == 0)
        {
            Note($"No records with an LED near {nominalNm:0} nm.");
            return;
        }

        int[] fields = final ? ProductionCheck.FinalFields : ProductionCheck.CheckedFields;
        const int firstParamCol = 3;
        var grid = NewRowsGrid(firstParamCol + fields.Length + 2, rows.Count + 3);
        grid.Children.Add(Cell("Date", 0, 0, header: true));
        grid.Children.Add(Cell("System", 1, 0, header: true));
        grid.Children.Add(Cell("Instrument", 2, 0, header: true));
        for (int k = 0; k < fields.Length; k++) grid.Children.Add(FieldHeaderCell(fields[k], firstParamCol + k));
        grid.Children.Add(Cell("Reference", firstParamCol + fields.Length, 0, header: true));

        for (int i = 0; i < rows.Count; i++)
        {
            var (rec, leds, led) = rows[i];
            var check = final ? Safe(() => ProductionCheck.CheckFinalLeds(rec, all), rec) : Safe(() => ProductionCheck.CheckRecord(rec, all), rec);
            int row = i + 1;
            AddRecordCells(grid, rec, row);
            for (int k = 0; k < fields.Length; k++)
            {
                var tb = Cell(FieldText(fields[k], leds![led][fields[k]]), firstParamCol + k, row);
                MarkCheck(tb, check, led, fields[k]);
                grid.Children.Add(tb);
            }
            grid.Children.Add(ReferenceBox(rec, firstParamCol + fields.Length, row));
            grid.Children.Add(DeleteButton(rec, firstParamCol + fields.Length + 1, row));
        }

        // Average and σ of the rows shown.
        AddStatRows(grid, rows.Count + 1, Enumerable.Range(0, fields.Length).Select(k =>
        {
            int f = fields[k];
            var v = rows.Select(x => x.Leds![x.Led][f] * FieldScale(f)).ToArray();
            return (firstParamCol + k, v, FieldFormat(f), f == ProductionCheck.FAsym ? "0.000" : FieldFormat(f));
        }));
        HistoryContent.Children.Add(grid);
    }

    /// <summary>One step value for every record shown that has it (rows by date) — with the step's limit and
    /// flags — plus the average and σ of the rows.</summary>
    private void RenderStageValue(List<ProductionRecord> log, List<ProductionRecord> all, string kind, string name)
    {
        var rows = log.Select(r => (Rec: r, Stage: r.Stage(kind))).Where(x => x.Stage?.Values.ContainsKey(name) == true).ToList();
        if (rows.Count == 0)
        {
            Note($"No records with {CalStageKind.Short(kind)} · {name}.");
            return;
        }

        bool fitDiff = CalStageKind.IsFitDiff(name);
        var grid = NewRowsGrid(7, rows.Count + 3);
        grid.Children.Add(Cell("Date", 0, 0, header: true));
        grid.Children.Add(Cell("System", 1, 0, header: true));
        grid.Children.Add(Cell("Instrument", 2, 0, header: true));
        grid.Children.Add(Cell(fitDiff ? $"{name} ×1000" : name, 3, 0, header: true));
        grid.Children.Add(Cell("Step", 4, 0, header: true));
        grid.Children.Add(Cell("Reference", 5, 0, header: true));

        for (int i = 0; i < rows.Count; i++)
        {
            var (rec, stage) = rows[i];
            int row = i + 1;
            AddRecordCells(grid, rec, row);
            var checks = Safe(() => ProductionCheck.CheckStage(rec, stage!, all), rec);
            grid.Children.Add(StageValueCell(stage!, name, checks, 3, row));
            var flags = Cell(StageFlags(stage!), 4, row);
            flags.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI");
            grid.Children.Add(flags);
            grid.Children.Add(ReferenceBox(rec, 5, row));
            grid.Children.Add(DeleteButton(rec, 6, row));
        }

        string fmt = fitDiff ? "0.000" : "0.0000";
        AddStatRows(grid, rows.Count + 1, new[]
        {
            (3, rows.Select(x => x.Stage!.Values[name] * CalStageKind.Scale(name)).ToArray(), fmt, fmt),
        });
        HistoryContent.Children.Add(grid);
    }

    private static string StageFlags(CalStage s) => string.Join(", ", new[]
    {
        s.Cancelled ? "cancelled" : null, s.Failed ? "failed" : null, s.OverLimit ? "over limit" : null,
        s.Continued ? "continued anyway" : null,
    }.Where(x => x != null));

    private static Grid NewRowsGrid(int cols, int rows)
    {
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 1 };
        for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        return grid;
    }

    private void AddRecordCells(Grid grid, ProductionRecord rec, int row)
    {
        var date = Cell(rec.Date.ToString("yyyy-MM-dd HH:mm"), 0, row);
        ToolTipService.SetToolTip(date, RecordTip(rec));
        grid.Children.Add(date);
        grid.Children.Add(Cell(SystemLabel(rec), 1, row));
        grid.Children.Add(Cell(InstrumentText(rec), 2, row));
    }

    /// <summary>Average and σ rows under a rows table.</summary>
    private static void AddStatRows(Grid grid, int avgRow, IEnumerable<(int Col, double[] Values, string AvgFormat, string SdFormat)> columns)
    {
        var avgLabel = Cell("Average", 0, avgRow, header: true); avgLabel.Margin = new Thickness(0, 4, 0, 0);
        grid.Children.Add(avgLabel);
        grid.Children.Add(Cell("σ", 0, avgRow + 1, header: true));
        foreach (var (col, v, avgFmt, sdFmt) in columns)
        {
            double m = v.Average();
            double sd = v.Length > 1 ? Math.Sqrt(v.Sum(x => (x - m) * (x - m)) / (v.Length - 1)) : double.NaN;
            var a = Cell(m.ToString(avgFmt), col, avgRow);
            a.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; a.Margin = new Thickness(0, 4, 0, 0);
            grid.Children.Add(a);
            var s = Cell(double.IsFinite(sd) ? sd.ToString(sdFmt) : "—", col, avgRow + 1);
            s.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            grid.Children.Add(s);
        }
    }

    private static T? Safe<T>(Func<T?> check, ProductionRecord rec) where T : class
    {
        try { return check(); }
        catch (Exception ex)
        {
            AppLog.Error($"Production history: checking the {rec.Unit} record failed", ex);
            return null;
        }
    }

    private static TextBlock HeadText(string text, int col)
    {
        var t = new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(t, col);
        return t;
    }

    private static string InstrumentText(ProductionRecord rec) =>
        rec.InstrumentType + (rec.Pinhole is { } pin ? $" ({pin})" : "");

    private static string SourceShort(ProductionRecord rec) =>
        rec.Procedure != null ? rec.Procedure
        : rec.Source.StartsWith("Sent", StringComparison.Ordinal) ? "Sent"
        : rec.Source.StartsWith("Simulated", StringComparison.Ordinal) ? "Simulated"
        : rec.Source;

    /// <summary>Hover on a record's date: where it came from, how it was fitted, and its check when sent.</summary>
    private static string RecordTip(ProductionRecord rec) =>
        $"{rec.Source}{(rec.SourceFile != null ? $"\n{rec.SourceFile}" : "")}\nFit: {rec.Fit ?? "-"}\nApp version: {rec.AppVersion ?? "-"}" +
        (rec.Check != null ? $"\nProduction check when recorded: {rec.Check}" : "");

    /// <summary>The Reference checkbox (each system's latest ticked record is its reference).</summary>
    private CheckBox ReferenceBox(ProductionRecord rec, int col, int row)
    {
        var include = new CheckBox { IsChecked = rec.IncludeInReference, MinWidth = 0, Padding = new Thickness(4, 0, 0, 0) };
        ToolTipService.SetToolTip(include, rec.Leds.Count > 0 && !rec.Run.FixedMixing
            ? "Fitted-mixing spectrometer calibrations are never LED references (production holds the mixing fixed); its other values still count."
            : "Counts as a production reference (each system's latest ticked record is used). Untick a system that is not representative.");
        include.Checked += (_, _) => _vm.SetIncludeInReference(rec, true);
        include.Unchecked += (_, _) => _vm.SetIncludeInReference(rec, false);
        Grid.SetColumn(include, col); Grid.SetRow(include, row);
        return include;
    }

    /// <summary>The delete button for a record (asks first).</summary>
    private Button DeleteButton(ProductionRecord rec, int col, int row)
    {
        var del = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 12 },
            Padding = new Thickness(4, 2, 4, 2), Background = null, BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(del, "Delete this record from the production history");
        del.Click += async (_, _) =>
        {
            if (await ConfirmAsync("Delete record?",
                    $"Delete the {rec.Unit} record of {rec.Date:yyyy-MM-dd HH:mm} ({SourceShort(rec)}) from the production history?",
                    "Delete"))
                _vm.Delete(rec);
        };
        Grid.SetColumn(del, col); Grid.SetRow(del, row);
        return del;
    }

    private async System.Threading.Tasks.Task<bool> ConfirmAsync(string title, string message, string primary)
    {
        if (XamlRoot == null) return false;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 480 },
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // ---- menu ----------------------------------------------------------------------------------------------

    /// <summary>Clear all: factory password, then a final warning, then the whole history is cleared.</summary>
    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot == null) return;
        try
        {
            int count = _vm.Records.Count;
            if (count == 0)
            {
                await new ContentDialog
                {
                    Title = "Clear production history", Content = "The production history is already empty.",
                    CloseButtonText = "OK", XamlRoot = XamlRoot,
                }.ShowAsync();
                return;
            }

            // 1) Factory password.
            var pwBox = new PasswordBox { Header = "Factory password", MinWidth = 260 };
            var pwDialog = new ContentDialog
            {
                Title = "Clear production history",
                Content = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"This removes all {count} record(s) from the production history. Enter the factory password to continue.",
                            TextWrapping = TextWrapping.Wrap, MaxWidth = 420,
                        },
                        pwBox,
                    },
                },
                PrimaryButtonText = "Continue",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await pwDialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (pwBox.Password != FactorySetupSettings.FactoryPassword)
            {
                await new ContentDialog
                {
                    Title = "Incorrect password", Content = "The production history was not cleared.",
                    CloseButtonText = "OK", XamlRoot = XamlRoot,
                }.ShowAsync();
                return;
            }

            // 2) Final warning.
            if (!await ConfirmAsync("Production history will be cleared",
                    $"WARNING: all {count} production history record(s) will be cleared. The production check will have " +
                    "no references until the history is rebuilt (Wavelength Calibration ▸ Fit Settings ▸ Simulate…, and each " +
                    "calibration from now on).\n\nThis cannot be undone. Copy ProductionHistory.json from the Wavelength Cal " +
                    "folder first if you want a backup.",
                    "Clear history"))
                return;

            _vm.ClearAll();
        }
        catch (Exception ex)
        {
            AppLog.Error("Production history: clearing failed", ex);
            _vm.StatusText = $"Clearing the production history failed: {ex.Message}";
        }
    }

    private async void ChangeArchive_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            if (App.MainWindow is { } w)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(w));
            if (await picker.PickSingleFolderAsync() is { } folder) _vm.ArchiveRoot = folder.Path;
        }
        catch (Exception ex)
        {
            AppLog.Error("Production history: choosing the folder failed", ex);
        }
    }

    private void OpenArchive_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string root = _vm.ArchiveRoot;
            System.IO.Directory.CreateDirectory(root);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("Production history: opening the folder failed", ex);
        }
    }
}
