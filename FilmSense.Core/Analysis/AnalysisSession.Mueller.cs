#nullable enable
using System;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>The sample model a Mueller matrix measurement is compared with on the Mueller views.</summary>
public enum MuellerModelKind
{
    /// <summary>No model: the measurement alone.</summary>
    None = 0,

    /// <summary>The isotropic matrix of the layer model generated for the measurement's N, C, S (reflection only).</summary>
    Isotropic = 1,

    /// <summary>A linear diattenuating retarder fitted to the matrix (<see cref="PolarizerFit"/>).</summary>
    Polarizer = 2,

    /// <summary>A waveplate fitted to the matrix: a linear retarder with optical rotation and dephasing (<see cref="WaveplateFit"/>).</summary>
    Waveplate = 3,

    /// <summary>The Analysis window's element model (a retarder or a polarizer, <see cref="AnalysisSession.Element"/>): at the
    /// LEDs band-averaged, smooth as an LED centred at each wavelength would read it.</summary>
    Element = 4,
}

/// <summary>A Mueller matrix measurement on screen (the Graphs panel's Mueller tab). A reflection measurement is also the
/// measured data, as N, C, S: per LED its isotropic sample, as High accuracy measures it (<see cref="MuellerData.ToEllipsometryData"/>), so
/// the usual fit works on it. Loading one clears the screen as a new measurement does, and any other data loaded clears it.</summary>
public sealed partial class AnalysisSession
{
    public MuellerData? CurrentMueller { get; private set; }

    /// <summary>Raised when <see cref="CurrentMueller"/> is set or cleared.</summary>
    public event EventHandler? MuellerChanged;

    /// <summary>The measured data are the current Mueller measurement's N, C, S (a reflection one).</summary>
    public bool MeasuredIsMuellerNcs => CurrentMueller is not null && MeasuredData is not null;

    // The user's model choice for the current measurement; null = the default.
    private MuellerModelKind? _muellerModelChoice;

    /// <summary>The model the Mueller views (the Mueller Matrix tab and the Spectral tab's elements) compare the measurement
    /// with: the user's choice, by default <see cref="MuellerModelKind.Isotropic"/> where the data carry N, C, S (reflection) and
    /// <see cref="MuellerModelKind.None"/> otherwise. Kept here, not in a view, so it stays as the user clicks around; a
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
        MuellerModelKind.Isotropic => IsotropicMuellerModel.From(GeneratedData),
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
            ? IsotropicMuellerModel.From(SmoothGeneratedData)
            : MuellerModel == MuellerModelKind.Element ? ElementMuellerModelFor(smooth)
            : MuellerModelAtLeds;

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

    /// <summary>Other data leaves the Mueller view: called from ClearDynamic (every load path) and directly by any load that
    /// doesn't go through it (the two appends, where a Mueller measurement's N, C, S stays as a sample).</summary>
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
