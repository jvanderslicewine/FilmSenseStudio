#nullable enable
using System;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>The sample model a Mueller matrix measurement is compared with on the Mueller views.</summary>
public enum MuellerModelKind
{
    /// <summary>No model: the measurement alone.</summary>
    None = 0,

    /// <summary>The layer model's matrix for the measurement (<see cref="LayerMuellerModel"/>): the 4×4 model's with
    /// Mueller matrix modeling, else the isotropic matrix of its generated N, C, S. (The name is from when it was only
    /// the second.)</summary>
    Isotropic = 1,

    /// <summary>A linear diattenuating retarder fitted to the matrix (<see cref="PolarizerFit"/>).</summary>
    Polarizer = 2,

    /// <summary>A waveplate fitted to the matrix: a linear retarder with optical rotation and dephasing (<see cref="WaveplateFit"/>).</summary>
    Waveplate = 3,

    /// <summary>The Analysis window's element model (a retarder or a polarizer, <see cref="AnalysisSession.Element"/>): at the
    /// LEDs band-averaged, smooth as an LED centred at each wavelength would read it.</summary>
    Element = 4,
}

/// <summary>With <see cref="AnalysisSession.MuellerChanged"/>: the measurement on the Mueller views is another one because another
/// sample of the set is on screen (several Mueller matrix files open together), not because a measurement loaded: the
/// views keep their tab and their zoom.</summary>
public sealed class MuellerSampleShownEventArgs : EventArgs
{
    public static readonly MuellerSampleShownEventArgs Instance = new();
}

/// <summary>A Mueller matrix measurement on screen (the Graphs panel's Mueller tab). It is also the measured data, as
/// N, C, S: per LED its isotropic sample, as High accuracy measures it (<see cref="MuellerData.ToEllipsometryData"/>), with
/// the matrix tied to them, so the usual fit works on it: to the matrix's elements with Mueller matrix modeling, to N, C, S
/// with standard modeling. A straight-through measurement is the same in transmission (the model's backside block and
/// transmission are on while it is the data). Loading one clears the screen as a new measurement does, and any other data
/// loaded clears it. Several opened together are the samples of one set, each with its matrix: the Mueller
/// views show the active sample's (<see cref="FollowMeasuredMueller"/>).</summary>
public sealed partial class AnalysisSession
{
    public MuellerData? CurrentMueller { get; private set; }

    /// <summary>Raised when <see cref="CurrentMueller"/> is set or cleared; with <see cref="MuellerSampleShownEventArgs"/> when
    /// it is another sample's measurement of the set on screen.</summary>
    public event EventHandler? MuellerChanged;

    /// <summary>The measured data are the current Mueller measurement's N, C, S.</summary>
    public bool MeasuredIsMuellerNcs => CurrentMueller is not null && MeasuredData is not null;

    // The user's model choice for the current measurement; null = the default.
    private MuellerModelKind? _muellerModelChoice;

    /// <summary>The model the Mueller views (the Mueller Matrix tab and the Spectral tab's elements) compare the measurement
    /// with: the user's choice, by default <see cref="MuellerModelKind.Isotropic"/> (the layer model) where the data carry
    /// N, C, S and <see cref="MuellerModelKind.None"/> otherwise. Kept here, not in a view, so it stays as the user clicks around; a
    /// Mueller measurement loaded goes back to the default.</summary>
    public MuellerModelKind MuellerModel =>
        _muellerModelChoice is { } choice && (choice != MuellerModelKind.Isotropic || MeasuredIsMuellerNcs)
            && (choice != MuellerModelKind.Element || IsElementMode) ? choice
        : IsElementMode && CurrentMueller is not null ? MuellerModelKind.Element
        : MeasuredIsMuellerNcs ? MuellerModelKind.Isotropic : MuellerModelKind.None;

    /// <summary>The polarizer fit to the current measurement, made when the Polarizer model is first chosen for it; null
    /// before (or when no LED was solved).</summary>
    public PolarizerFit? MuellerPolarizerFit { get; private set; }

    /// <summary>The waveplate fit to the current measurement, made when the Waveplate model is first chosen for it (and again
    /// when its axis dispersion is turned on or off); null before (or when no LED was solved).</summary>
    public WaveplateFit? MuellerWaveplateFit { get; private set; }

    /// <summary>The waveplate fit gives each LED its own axis (<see cref="WaveplateFit.Fit"/>'s axis dispersion). Off by
    /// default, and again for each new measurement: the instrument's own frame turns a little from LED to LED, and with this on
    /// that turn is fitted as the sample's axis dispersion.</summary>
    public bool MuellerWaveplateAxisDispersion { get; private set; }

    /// <summary>Raised when <see cref="MuellerModel"/>, <see cref="MuellerPolarizerFit"/> or <see cref="MuellerWaveplateFit"/>
    /// changes (not for a new measurement: <see cref="MuellerChanged"/> says that).</summary>
    public event EventHandler? MuellerModelChanged;

    /// <summary>Chooses the Mueller views' model (Isotropic only where the data carry N, C, S). The first time Polarizer or
    /// Waveplate is chosen for a measurement it is fitted (milliseconds: 8 LEDs, 17 or 25 parameters).</summary>
    public void SetMuellerModel(MuellerModelKind kind)
    {
        if (CurrentMueller is not { } data) return;
        if (kind == MuellerModelKind.Isotropic && !MeasuredIsMuellerNcs) return;
        if (kind == MuellerModelKind.Element && !IsElementMode) return;
        bool fitted = kind switch
        {
            MuellerModelKind.Polarizer => MuellerPolarizerFit is not null,
            MuellerModelKind.Waveplate => MuellerWaveplateFit is not null,
            _ => true,
        };
        if (_muellerModelChoice == kind && fitted) return;
        _muellerModelChoice = kind;
        if (kind == MuellerModelKind.Polarizer) MuellerPolarizerFit ??= PolarizerFit.Fit(data);
        if (kind == MuellerModelKind.Waveplate) MuellerWaveplateFit ??= WaveplateFit.Fit(data, MuellerWaveplateAxisDispersion);
        MuellerModelChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Turns the waveplate fit's axis dispersion on or off (<see cref="MuellerWaveplateAxisDispersion"/>), and refits
    /// the waveplate where it has been fitted.</summary>
    public void SetMuellerWaveplateAxisDispersion(bool on)
    {
        if (MuellerWaveplateAxisDispersion == on) return;
        MuellerWaveplateAxisDispersion = on;
        if (CurrentMueller is { } data && MuellerWaveplateFit is not null) MuellerWaveplateFit = WaveplateFit.Fit(data, on);
        MuellerModelChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The chosen model at the measured LEDs (what Difference mode subtracts and the fold-in is taken out with); null
    /// when there is none to show: None, Isotropic before a layer model is generated, a polarizer or waveplate fit that couldn't
    /// be made.</summary>
    public IMuellerModel? MuellerModelAtLeds => MuellerModel switch
    {
        MuellerModelKind.Isotropic => LayerMuellerModel.From(GeneratedData),
        MuellerModelKind.Polarizer => MuellerPolarizerFit?.Model,
        MuellerModelKind.Waveplate => MuellerWaveplateFit?.Model,
        MuellerModelKind.Element => ElementMuellerModelFor(smooth: false),
        _ => null,
    };

    /// <summary>The chosen model as a curve: with <paramref name="smooth"/>, the isotropic model's smooth curve where Smooth
    /// Plot made one, and the element model as an LED centred at each wavelength would read it (band-averaged; with the LED
    /// bandwidth off, the model itself); otherwise (and always for the polarizer and the waveplate, which exist only at the
    /// LEDs: the curve joins their values there) the model at the LEDs.</summary>
    public IMuellerModel? MuellerModelCurve(bool smooth) =>
        smooth && MuellerModel == MuellerModelKind.Isotropic && SmoothGeneratedData is not null
            ? LayerMuellerModel.From(SmoothGeneratedData)
            : MuellerModel == MuellerModelKind.Element ? ElementMuellerModelFor(smooth)
            : MuellerModelAtLeds;

    // ---- Modeling: Standard, or Mueller matrix (4×4) ----

    // The user's choice of modeling for the kind of data on screen (null: the kind's default), and that kind: a Mueller
    // matrix measurement or standard data (null: no data loaded yet).
    private bool? _modelingChoice;
    private bool? _dataIsMueller;

    // The model's backside block and transmission before a straight-through measurement turned them on.
    private (bool Backside, bool Transmission)? _beforeStraightThrough;

    /// <summary>Raised when <see cref="SetMuellerModeling"/> changed the analysis model's modeling.</summary>
    public event EventHandler? ModelingChanged;

    /// <summary>The measured data are fitted element by element to their Mueller matrix: Mueller matrix modeling on a
    /// Mueller matrix measurement.</summary>
    public bool FitsMuellerElements => Model?.MuellerModeling == true && MeasuredData?.Mueller != null;

    /// <summary>Chooses the modeling: Mueller matrix (the 4×4 model; a Mueller matrix measurement is fitted element by
    /// element) or Standard (N, C, S). The choice stays while the data stay of one kind, through other files and other
    /// models; data of the other kind start at their own default (<see cref="ApplyDataKindToModel"/>).</summary>
    public void SetMuellerModeling(bool on)
    {
        if (Model == null) return;
        _modelingChoice = on;
        if (Model.MuellerModeling == on) return;
        Model.MuellerModeling = on;
        foreach (var s in Store.Samples)
            if (s.Model != null) s.Model.MuellerModeling = on;
        ModelingChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The model takes the kind of the data being loaded. A Mueller matrix measurement is modeled as one (the 4×4 model,
    /// fitted to its elements) and standard data the standard way, unless the user chose otherwise for this kind of data
    /// (<see cref="SetMuellerModeling"/>). A straight-through Mueller matrix measurement is a transmission measurement,
    /// so the model is one while it is the data (its backside block and transmission on): what the model had comes back
    /// with the next data that are not. A reflection Mueller matrix measurement is modeled in reflection.
    /// </summary>
    private void ApplyDataKindToModel(Data.EllipsometryData? data)
    {
        bool mueller = data?.Mueller != null;
        if (_dataIsMueller != mueller) _modelingChoice = null;
        _dataIsMueller = mueller;
        if (Model == null) return;
        Model.MuellerModeling = _modelingChoice ?? mueller;
        ApplyGeometryToModel(data);
    }

    /// <summary>A new model takes the modeling and the geometry of the data on screen, as the model before it had.</summary>
    private void ApplyDataKindToNewModel(Model.ModelObject? model)
    {
        if (model == null || MeasuredData == null) return;
        model.MuellerModeling = _modelingChoice ?? (MeasuredData.Mueller != null);
        _beforeStraightThrough = null;   // the old model's
        ApplyGeometryToModel(MeasuredData, model);
    }

    private void ApplyGeometryToModel(Data.EllipsometryData? data, Model.ModelObject? model = null)
    {
        model ??= Model;
        if (model == null) return;
        if (data?.Mueller is { IsStraightThrough: true })
        {
            _beforeStraightThrough ??= (model.IncludeBacksideReflection, model.TransmissionEllipsometry);
            model.IncludeBacksideReflection = true;
            model.TransmissionEllipsometry = true;
            return;
        }
        if (_beforeStraightThrough is { } before)
        {
            model.IncludeBacksideReflection = before.Backside;
            model.TransmissionEllipsometry = before.Transmission;
            _beforeStraightThrough = null;
        }
        if (data?.Mueller != null) model.TransmissionEllipsometry = false;   // a reflection measurement
    }

    public void LoadMueller(MuellerData? data, string? label)
    {
        if (data is null) return;
        ClearForNewMeasurement();
        // Its N, C, S as the measured data first: loading measured data leaves the Mueller view (ClearDynamic), so the
        // measurement goes on screen after.
        if (data.ToEllipsometryData() is { } ncs) LoadMeasuredData(ncs, label ?? "Measurement");
        _muellerModelChoice = null;   // a new measurement: the default model, no fit yet
        MuellerPolarizerFit = null;
        MuellerWaveplateFit = null;
        MuellerWaveplateAxisDispersion = false;
        CurrentMueller = data;
        LastFileName = label ?? string.Empty;
        MuellerChanged?.Invoke(this, EventArgs.Empty);
        if (IsElementMode) GenerateElement();   // a retarder or polarizer model: its rms and per-LED values for this measurement
    }

    public void OpenMuellerFile(string filePath) =>
        LoadMueller(MuellerFile.Parse(System.IO.File.ReadAllText(filePath))
                    ?? throw new System.IO.InvalidDataException("No Mueller matrix rows could be read from the file."),
            System.IO.Path.GetFileName(filePath));

    /// <summary>The measurement on the Mueller views is the one the measured data were reduced from: with several Mueller
    /// matrix files open as samples, the active sample's. Called where the measured data change without a measurement
    /// loading (samples appended, the active sample switched or removed). The views keep their model from sample to
    /// sample (a polarizer or waveplate fit is made again, for the sample shown); measured data that are no Mueller matrix
    /// measurement leave the Mueller view, as other data loaded do. With <paramref name="notify"/> off the caller raises
    /// the event itself (<see cref="NotifyMuellerSampleShown"/>) after its own, as a measurement loading does.</summary>
    /// <returns>The measurement on the Mueller views is another one (or none) now.</returns>
    private bool FollowMeasuredMueller(bool notify = true)
    {
        var data = MeasuredData?.Mueller;
        if (ReferenceEquals(CurrentMueller, data)) return false;
        CurrentMueller = data;
        MuellerPolarizerFit = null;
        MuellerWaveplateFit = null;
        if (data is null)
        {
            _muellerModelChoice = null;
            MuellerWaveplateAxisDispersion = false;
        }
        else if (_muellerModelChoice == MuellerModelKind.Polarizer) MuellerPolarizerFit = PolarizerFit.Fit(data);
        else if (_muellerModelChoice == MuellerModelKind.Waveplate) MuellerWaveplateFit = WaveplateFit.Fit(data, MuellerWaveplateAxisDispersion);
        if (notify) NotifyMuellerSampleShown();
        return true;
    }

    private void NotifyMuellerSampleShown()
    {
        MuellerChanged?.Invoke(this, MuellerSampleShownEventArgs.Instance);
        if (IsElementMode) GenerateElement();   // its rms and per-LED values are for the measurement shown
    }

    /// <summary>Other data leaves the Mueller view: called from ClearDynamic (every load path).</summary>
    private void ClearMueller()
    {
        if (CurrentMueller is null) return;
        CurrentMueller = null;
        _muellerModelChoice = null;
        MuellerPolarizerFit = null;
        MuellerWaveplateFit = null;
        MuellerWaveplateAxisDispersion = false;
        MuellerChanged?.Invoke(this, EventArgs.Empty);
        if (IsElementMode) GenerateElement();   // nothing to compare with now
    }
}
