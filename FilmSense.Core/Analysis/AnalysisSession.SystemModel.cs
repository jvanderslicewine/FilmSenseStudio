#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Model;
using FilmSenseStudio.SystemModel;
using Newtonsoft.Json;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// System Model mode: an instrument-matrix file (STcal_auto.txt, STcal_diag.txt, RScal_diag.txt) is analysed with the
/// Gen4 detector-optics model instead of a sample model. The session holds the data, the System chip (the system
/// parameters) and four beam-splitter chips; selecting a beam-splitter chip makes its plate model
/// <see cref="Model"/>, so the layer editor edits it unchanged. The chips are not samples of <see cref="Store"/>.
/// Opening any other data leaves the mode and brings back the model that was open before.
/// </summary>
public sealed partial class AnalysisSession
{
    public SystemModelState? CurrentSystemModel { get; private set; }
    public SystemModelEngine? SystemEngine { get; private set; }
    public bool IsSystemMode => CurrentSystemModel != null;

    /// <summary>The chip being edited: -1 = System, 0..3 = BS1..BS4.</summary>
    public int SystemActiveChip { get; private set; } = -1;

    /// <summary>Model matrix per LED from the last generate (16 values, row-major, normalized to [0,0]).</summary>
    public double[][] SystemGenerated { get; private set; } = Array.Empty<double[]>();

    /// <summary>RMSE per LED for the current parameters and record (FS-1 definition), from the last generate.</summary>
    public double[] SystemLedFitDiff { get; private set; } = Array.Empty<double>();

    /// <summary>RMSE over the included LEDs for the current parameters and record.</summary>
    public double SystemFitDiff { get; private set; } = double.NaN;

    /// <summary>Raised when system data loads or clears, the chip or record changes, or a fit changed the setup
    /// (parameter modes or fit flags) - hosts rebuild their system views.</summary>
    public event EventHandler? SystemModelChanged;

    /// <summary>Raised when a Fit-all-records result is stored or cleared.</summary>
    public event EventHandler? SystemBatchChanged;

    // The sample model and its history, put aside while System Model data is open.
    private ModelObject? _modelBeforeSystem;
    private List<ModelSnapshot>? _historyBeforeSystem;
    private bool _systemFitRunning;

    /// <summary>True while a system fit (one record or all of them) runs on a worker: the chips, their Mueller forms and
    /// plates stay as the fit has them until it ends.</summary>
    public bool IsSystemFitRunning => _systemFitRunning;

    // System parameters and data round-trip with plain JSON; Replace rebuilds each Parameter through its
    // constructor (keeping its name) instead of filling the defaults' instances.
    private static readonly JsonSerializerSettings SystemJsonSettings = new() { ObjectCreationHandling = ObjectCreationHandling.Replace };

    /// <summary>Opens an instrument-matrix file (or a simulation, <see cref="InstrumentMatrixData.CreateSimulation"/>)
    /// into System Model mode, with the most recent record selected. The data's wavelengths must already be set.</summary>
    public void OpenSystemModelData(InstrumentMatrixData data)
    {
        RefuseWhileBusy();   // the Analysis panel ends a running fit first (EndOperationAsync)
        if (data.Records.Count == 0) throw new InvalidOperationException("The file has no calibration records.");
        if (data.Wavelengths.Length != data.LedCount) throw new InvalidOperationException("The LED wavelengths are not set.");
        var state = SystemModelState.Create(data);
        state.RecordIndex = data.Records.Count - 1;
        EnterSystemMode(state, System.IO.Path.GetFileName(data.FilePath), activeChip: -1);
    }

    private void EnterSystemMode(SystemModelState state, string fileName, int activeChip)
    {
        ClearMap();   // leaves map, dynamic and any previous system data (restoring the pre-system model)
        _modelBeforeSystem = Model;
        _historyBeforeSystem = History.ToList();
        History.Clear();
        Store.Clear();
        MeasuredData = null;
        GeneratedData = null;
        SmoothGeneratedData = null;
        PerSampleGenerated.Clear();
        PerSampleGeneratedIntensity.Clear();
        PerSampleSmoothGenerated.Clear();
        ClearNkComparisonsSilently();
        LastFileName = fileName;
        _lastOutcome = null;

        CurrentSystemModel = state;
        SystemEngine = new SystemModelEngine(state);
        SystemActiveChip = Math.Clamp(activeChip, -1, state.BeamSplitters.Count - 1);
        Model = SystemActiveChip < 0 ? new ModelObject() : state.BeamSplitters[SystemActiveChip].Model;

        MeasuredChanged?.Invoke(this, EventArgs.Empty);
        SamplesChanged?.Invoke(this, EventArgs.Empty);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        RaiseModelChangedWithoutUndo();
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        SystemBatchChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
    }

    /// <summary>Leaves System Model mode (any other data load), restoring the model and history open before it.</summary>
    private void ClearSystemModel()
    {
        if (CurrentSystemModel == null) return;
        CurrentSystemModel = null;
        SystemEngine = null;
        SystemActiveChip = -1;
        SystemGenerated = Array.Empty<double[]>();
        SystemLedFitDiff = Array.Empty<double>();
        SystemFitDiff = double.NaN;
        Model = _modelBeforeSystem ?? new ModelObject();
        _modelBeforeSystem = null;
        History.Clear();
        if (_historyBeforeSystem != null) History.AddRange(_historyBeforeSystem);
        _historyBeforeSystem = null;
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        RaiseModelChangedWithoutUndo();
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        SystemBatchChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---- Project save / open and fit snapshots -----------------------------------------------------------

    /// <summary>The System Model part of a project: the data, the setup and the last Fit-all-records result.</summary>
    private SystemModelProject CaptureSystemProject()
    {
        var s = CurrentSystemModel!;
        return new SystemModelProject
        {
            DataJson = JsonConvert.SerializeObject(s.Data, SystemJsonSettings),
            RecordIndex = s.RecordIndex,
            ActiveChip = SystemActiveChip,
            SetupJson = CaptureSystemSetupJson(s),
            BatchJson = s.LastBatch != null ? JsonConvert.SerializeObject(s.LastBatch, SystemJsonSettings) : null,
        };
    }

    private void OpenSystemProject(ProjectData project)
    {
        var p = project.SystemAnalysis;
        var data = JsonConvert.DeserializeObject<InstrumentMatrixData>(p.DataJson ?? string.Empty)
            ?? throw new InvalidOperationException("The project's System Model data could not be read.");
        var state = SystemModelState.Create(data);
        state.RecordIndex = Math.Clamp(p.RecordIndex, 0, Math.Max(0, data.Records.Count - 1));
        if (!string.IsNullOrEmpty(p.SetupJson)) ApplySystemSetupJson(state, p.SetupJson, keepFitFlags: false);
        if (!string.IsNullOrEmpty(p.BatchJson)) state.LastBatch = JsonConvert.DeserializeObject<SystemBatchResult>(p.BatchJson, SystemJsonSettings);

        EnterSystemMode(state, project.LastFileName ?? string.Empty, p.ActiveChip);
        if (!double.IsNaN(project.LastFitMse))
        {
            _lastOutcome = new FitOutcome(true, project.LastFitMse, project.LastFitParameters.Select(q => (q.Name, q.Value)).ToList());
            FitCompleted?.Invoke(this, _lastOutcome);
        }
    }

    /// <summary>System parameters (values, modes, fit flags, limits), included LEDs and the beam-splitter chips.</summary>
    private static string CaptureSystemSetupJson(SystemModelState s) => JsonConvert.SerializeObject(new SystemSetup
    {
        ParametersJson = JsonConvert.SerializeObject(s.Parameters, SystemJsonSettings),
        IncludedLeds = (bool[])s.IncludedLeds.Clone(),
        Chips = s.BeamSplitters.Select(c => new SystemChipSetup
        {
            Name = c.Name,
            Form = c.Form,
            AverageOverLed = c.AverageOverLed,
            ModelJson = JsonConvert.SerializeObject(c.Model, ModelJsonSettings),
        }).ToList(),
    }, SystemJsonSettings);

    /// <summary>
    /// Applies a saved setup to <paramref name="s"/>: values and modes copy into the existing parameters (the editors stay
    /// bound to them) and the chips get the saved plates. <paramref name="keepFitFlags"/> keeps the current Fit flags,
    /// as resetting to a model-history state does.
    /// </summary>
    private static void ApplySystemSetupJson(SystemModelState s, string json, bool keepFitFlags)
    {
        var setup = JsonConvert.DeserializeObject<SystemSetup>(json, SystemJsonSettings);
        if (setup == null) return;
        var saved = string.IsNullOrEmpty(setup.ParametersJson) ? null : JsonConvert.DeserializeObject<SystemParameters>(setup.ParametersJson, SystemJsonSettings);
        if (saved != null)
        {
            var byKey = saved.All.ToDictionary(p => p.Key);
            foreach (var p in s.Parameters.All)
            {
                if (!byKey.TryGetValue(p.Key, out var q)) continue;
                p.Mode = q.Mode;
                p.Order = q.Order;
                Copy(q.Shared, p.Shared);
                for (int i = 0; i < p.PerLed.Count && i < q.PerLed.Count; i++) Copy(q.PerLed[i], p.PerLed[i]);
                for (int k = 0; k < p.Coeffs.Count && k < q.Coeffs.Count; k++) Copy(q.Coeffs[k], p.Coeffs[k]);
            }
        }
        if (setup.IncludedLeds?.Length == s.IncludedLeds.Length) s.IncludedLeds = setup.IncludedLeds;
        for (int k = 0; k < s.BeamSplitters.Count && k < (setup.Chips?.Count ?? 0); k++)
        {
            var c = s.BeamSplitters[k];
            var cs = setup.Chips![k];
            var model = string.IsNullOrEmpty(cs.ModelJson) ? null : JsonConvert.DeserializeObject<ModelObject>(cs.ModelJson, ModelJsonSettings);
            if (model != null)
            {
                if (keepFitFlags) ApplyFitConfig(model, CaptureFitConfig(c.Model));
                c.Model = model;
            }
            c.Form = cs.Form;
            c.AverageOverLed = cs.AverageOverLed;
        }

        void Copy(Parameter from, Parameter to)
        {
            to.SetValueSilently(from.Value);
            to.Min = from.Min;
            to.Max = from.Max;
            if (!keepFitFlags) to.Fit = from.Fit;
        }
    }

    /// <summary>A model-history entry for the whole System Model setup (all chips and the system parameters).</summary>
    private void CaptureSystemSnapshot(string label, double mse)
    {
        var s = CurrentSystemModel;
        if (s == null) return;
        History.Add(new ModelSnapshot { Label = label, Mse = mse, SystemSetupJson = CaptureSystemSetupJson(s) });
        while (History.Count > MaxHistory) History.RemoveAt(0);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Resets to a System Model history entry (values and chip plates; the current Fit flags are kept).</summary>
    private void RestoreSystemSnapshot(ModelSnapshot snapshot)
    {
        var s = CurrentSystemModel;
        if (s == null || string.IsNullOrEmpty(snapshot.SystemSetupJson)) return;
        ApplySystemSetupJson(s, snapshot.SystemSetupJson, keepFitFlags: true);
        if (SystemActiveChip >= 0)
        {
            Model = s.BeamSplitters[SystemActiveChip].Model;
            RaiseModelChangedWithoutUndo();
        }
        NotifySystemValuesChanged();
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
    }

    /// <summary>Selects the chip to edit: -1 = System, 0..3 = a beam splitter (its plate model becomes <see cref="Model"/>).</summary>
    public void SelectSystemChip(int chip)
    {
        var s = CurrentSystemModel;
        if (s == null || _systemFitRunning) return;
        chip = Math.Clamp(chip, -1, s.BeamSplitters.Count - 1);
        if (chip == SystemActiveChip) return;
        SystemActiveChip = chip;
        Model = chip < 0 ? new ModelObject() : s.BeamSplitters[chip].Model;
        OpticalPropertiesLayerIndex = -1;
        ClearNkComparisonsSilently();
        RaiseModelChangedWithoutUndo();
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
    }

    /// <summary>Selects a record of the time series. After Fit all records, the parameters move to that record's
    /// fitted values.</summary>
    public void SetSystemRecord(int index)
    {
        var s = CurrentSystemModel;
        if (s == null || SystemEngine == null || _systemFitRunning) return;
        index = Math.Clamp(index, 0, s.Data.Records.Count - 1);
        if (index == s.RecordIndex) return;
        s.RecordIndex = index;
        if (s.LastBatch != null && index < s.LastBatch.Completed)
        {
            SystemEngine.ApplyBatchRecord(s.LastBatch, index);
            NotifySystemValuesChanged();
        }
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
    }

    /// <summary>Removes one record from the time series (e.g. a disturbed calibration), with its Fit-all-records
    /// results. The other records keep their results as fitted. A series keeps at least two records.</summary>
    public void DeleteSystemRecord(int index)
    {
        var s = CurrentSystemModel;
        if (s == null || SystemEngine == null || _systemFitRunning || index < 0 || index >= s.Data.Records.Count
            || s.Data.Records.Count <= 2) return;

        s.Data.Records.RemoveAt(index);
        if (s.LastBatch is { } b)
        {
            double[] Without(double[] a) => index < a.Length ? a.Where((_, k) => k != index).ToArray() : a;
            s.LastBatch = new SystemBatchResult
            {
                TimeHours = Without(b.TimeHours), Temperature = Without(b.Temperature),
                SourceTemperature = Without(b.SourceTemperature), FitDiff = Without(b.FitDiff),
                Series = b.Series.ToDictionary(kv => kv.Key, kv => Without(kv.Value)),
                Fs1Series = b.Fs1Series.ToDictionary(kv => kv.Key, kv => Without(kv.Value)),
                Method = b.Method,
                Completed = index < b.Completed ? b.Completed - 1 : b.Completed,
            };
        }

        int sel = s.RecordIndex > index ? s.RecordIndex - 1 : s.RecordIndex;
        s.RecordIndex = Math.Clamp(sel, 0, s.Data.Records.Count - 1);
        if (s.LastBatch != null && s.RecordIndex < s.LastBatch.Completed)
        {
            SystemEngine.ApplyBatchRecord(s.LastBatch, s.RecordIndex);
            NotifySystemValuesChanged();
        }
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        SystemBatchChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
    }

    /// <summary>Selects which LEDs take part in fits (not while a system fit runs: it fits the LEDs it started with).</summary>
    public void SetSystemLedIncluded(int led, bool included)
    {
        var s = CurrentSystemModel;
        if (s == null || _systemFitRunning || led < 0 || led >= s.IncludedLeds.Length || s.IncludedLeds[led] == included) return;
        s.IncludedLeds[led] = included;
        GenerateSystem();
    }

    /// <summary>Changes a system parameter's wavelength dependence (values carry over) and regenerates. Not while a system
    /// fit runs: it fits the parameter's values as it started.</summary>
    public void SetSystemParameterMode(SpectralParameter p, SpectralMode mode, int order = -1)
    {
        var s = CurrentSystemModel;
        if (s == null || _systemFitRunning) return;
        if (order >= 0 && mode == SpectralMode.Parameterized && p.Mode == SpectralMode.Parameterized && order != p.Order)
        {
            var current = s.Data.Wavelengths.Select((w, i) => p.Value(i, w)).ToArray();
            bool fit = p.Active().Any(a => a.P.Fit);
            p.Order = order;
            p.FitSeries(s.Data.Wavelengths, current);
            for (int k = 0; k < p.Coeffs.Count; k++) p.Coeffs[k].Fit = fit && k <= order;
        }
        else
        {
            if (order >= 0) p.Order = order;
            p.SetMode(mode, s.Data.Wavelengths);
        }
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
    }

    /// <summary>Puts every system parameter back to FS-1's starting value and fit flag, per LED (not while a system fit
    /// runs).</summary>
    public void ResetSystemParameters()
    {
        var s = CurrentSystemModel;
        if (s == null || _systemFitRunning) return;
        foreach (var p in s.Parameters.All)
        {
            p.SetMode(SpectralMode.PerLed, s.Data.Wavelengths);
            p.Reset();
        }
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
    }

    /// <summary>Replaces a beam-splitter chip's plate with bare fused silica (FS-1's beam splitter).</summary>
    public void ResetBeamSplitter(int chip)
    {
        var s = CurrentSystemModel;
        if (s == null || _systemFitRunning || chip < 0 || chip >= s.BeamSplitters.Count) return;
        s.BeamSplitters[chip].Model = BeamSplitterChip.CreateBareModel();
        if (chip == SystemActiveChip)
        {
            Model = s.BeamSplitters[chip].Model;
            ModelChanged?.Invoke(this, EventArgs.Empty);
        }
        GenerateSystem();
    }

    /// <summary>Sets a beam splitter's Mueller form and LED handling, then regenerates.</summary>
    public void SetBeamSplitterOptions(int chip, BeamSplitterForm form, bool averageOverLed)
    {
        var s = CurrentSystemModel;
        if (s == null || _systemFitRunning || chip < 0 || chip >= s.BeamSplitters.Count) return;
        var c = s.BeamSplitters[chip];
        if (c.Form == form && c.AverageOverLed == averageOverLed) return;
        c.Form = form;
        c.AverageOverLed = averageOverLed;
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
    }

    /// <summary>Computes the model matrices for the current record and parameters.</summary>
    private void GenerateSystem()
    {
        var s = CurrentSystemModel;
        var e = SystemEngine;
        if (s == null || e == null || _systemFitRunning) return;
        int n = s.LedCount;
        var gen = new double[n][];
        var fd = Enumerable.Repeat(double.NaN, n).ToArray();
        double ss = 0;
        int used = 0;
        try
        {
            e.RebuildOptics();
            for (int i = 0; i < n; i++)
            {
                gen[i] = e.LedMatrix(i);
                var meas = s.Record.Matrices[i];
                double led = 0;
                for (int k = 0; k < 16; k++) led += Sq(meas[k / 4, k % 4] - gen[i][k]);
                fd[i] = Math.Sqrt(led / 16);
                if (s.IncludedLeds[i]) { ss += led; used += 16; }
            }
        }
        catch
        {
            // A broken chip setup (e.g. a coupling to a removed layer) shows no model rather than failing the UI.
            gen = new double[n][];
        }
        SystemGenerated = gen;
        SystemLedFitDiff = fd;
        SystemFitDiff = used > 0 ? Math.Sqrt(ss / used) : double.NaN;
        ComputeOpticalProperties();
        GeneratedChanged?.Invoke(this, EventArgs.Empty);

        static double Sq(double x) => x * x;
    }

    /// <summary>
    /// Fits the current record: the joint fit (all included LEDs together, with the current modes, fit flags and chip
    /// setups) or FS-1's own per-LED sequence. RMSE is reported ×1000 like every other FS Studio fit.
    /// </summary>
    public async Task<FitOutcome> FitSystemAsync(bool fs1Sequence, CancellationToken ct = default)
    {
        // The session's one operation, also when the System Model view's Fit starts it (the toolbar Fit holds it already):
        // an undo, a history reset or a model swap is refused until it ends, instead of changing the chips under it.
        using var op = TryBeginOperation();
        var s = CurrentSystemModel;
        var e = SystemEngine;
        if (op == null || s == null || e == null || _systemFitRunning) return new FitOutcome(false, double.NaN, Array.Empty<(string, double)>());
        ct = op.Cancellable(ct);
        if (s.Data.IsSimulation)
        {
            s.LastFit = new SystemFitResult
            {
                Method = fs1Sequence ? "FS-1 fit sequence" : "Joint fit", FitDiff = double.NaN,
                Error = "a simulation has no measured matrices to fit. Open System Model Data to fit a calibration.",
            };
            return new FitOutcome(false, double.NaN, Array.Empty<(string, double)>());
        }

        CaptureSystemSnapshot(fs1Sequence ? "Before FS-1 fit" : "Before fit", SystemFitDiff * 1000);
        if (fs1Sequence) e.PrepareFs1Sequence();   // its notifying setters stay on the UI thread
        SystemFitResult result;
        _systemFitRunning = true;
        try
        {
            result = await Task.Run(() => fs1Sequence ? e.FitFs1Sequence(e.LoggedRotDetStart(), ct) : e.FitJoint(ct));
        }
        catch (Exception ex)
        {
            result = new SystemFitResult { Method = fs1Sequence ? "FS-1 fit sequence" : "Joint fit", Error = ex.Message, FitDiff = double.NaN };
        }
        finally
        {
            _systemFitRunning = false;
        }

        s.LastFit = result;
        NotifySystemValuesChanged();
        if (fs1Sequence) SystemModelChanged?.Invoke(this, EventArgs.Empty);   // modes and fit flags were reset
        GenerateSystem();

        var outcome = ToFitOutcome(result, s.Data.Wavelengths);
        CaptureSystemSnapshot(fs1Sequence ? "After FS-1 fit" : "After fit", outcome.Mse);
        _lastOutcome = outcome;
        FitCompleted?.Invoke(this, outcome);
        return outcome;
    }

    /// <summary>Fits every record in turn (see <see cref="SystemModelEngine.FitAllRecords"/>), reporting the number
    /// done. The result is kept for the plots vs time and temperature; the last fitted record stays selected.</summary>
    public async Task<SystemBatchResult?> FitAllSystemRecordsAsync(bool fs1Sequence, IProgress<int>? progress, CancellationToken ct)
    {
        using var op = TryBeginOperation();   // (as FitSystemAsync)
        var s = CurrentSystemModel;
        var e = SystemEngine;
        if (op == null || s == null || e == null || _systemFitRunning || s.Data.IsSimulation) return null;
        ct = op.Cancellable(ct);

        CaptureSystemSnapshot("Before fit all records", SystemFitDiff * 1000);
        if (fs1Sequence) e.PrepareFs1Sequence();
        SystemBatchResult batch;
        _systemFitRunning = true;
        try
        {
            batch = await Task.Run(() => e.FitAllRecords(fs1Sequence, progress, ct));
        }
        finally
        {
            _systemFitRunning = false;
        }

        s.LastBatch = batch;
        if (batch.Completed > 0) s.RecordIndex = batch.Completed - 1;
        NotifySystemValuesChanged();
        SystemModelChanged?.Invoke(this, EventArgs.Empty);
        SystemBatchChanged?.Invoke(this, EventArgs.Empty);
        GenerateSystem();
        CaptureSystemSnapshot("After fit all records (last record)", SystemFitDiff * 1000);
        return batch;
    }

    private static FitOutcome ToFitOutcome(SystemFitResult r, double[] wavelengths)
    {
        var pars = r.Values.Select(v => (v.Name, v.Value)).ToList();
        var errors = new Dictionary<string, double>();
        foreach (var v in r.Values)
            if (double.IsFinite(v.Error)) errors[v.Name] = v.Error;
        var perLed = new Dictionary<string, double>();
        for (int i = 0; i < r.LedFitDiff.Length && i < wavelengths.Length; i++)
            if (double.IsFinite(r.LedFitDiff[i])) perLed[$"{wavelengths[i]:0} nm"] = r.LedFitDiff[i] * 1000;
        bool ok = !r.Cancelled && double.IsFinite(r.FitDiff);
        return new FitOutcome(ok, r.FitDiff * 1000, pars, errors, perLed.Count > 1 ? perLed : null);
    }

    /// <summary>Fits write values silently; tell the bound editors (system rows and the chip layer editor).</summary>
    private void NotifySystemValuesChanged()
    {
        if (SystemEngine == null) return;
        foreach (var p in SystemEngine.KeyedParameters().Values)
            p.OnPropertyChanged(nameof(Parameter.Value));
    }

    /// <summary>A mode or chip switch replaces <see cref="Model"/> without being an edit: raise ModelChanged
    /// without recording an undo entry, and restart the undo baseline from the new model.</summary>
    private void RaiseModelChangedWithoutUndo()
    {
        _restoringUndo = true;
        try { ModelChanged?.Invoke(this, EventArgs.Empty); }
        finally { _restoringUndo = false; }
        _undoBaseline = CaptureModelUndoState();
    }

    /// <summary>A model installed while a beam-splitter chip is being edited (Open Model, undo) becomes that chip's plate.</summary>
    private void SyncSystemChipModel()
    {
        if (CurrentSystemModel is { } s && SystemActiveChip >= 0 && SystemActiveChip < s.BeamSplitters.Count && Model != null)
            s.BeamSplitters[SystemActiveChip].Model = Model;
    }
}
