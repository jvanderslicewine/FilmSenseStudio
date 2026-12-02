using System.Runtime.CompilerServices;
using System.Text;
using FilmSense.Sdk.Licensing;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Calibration;
using FilmSenseStudio.Services;

namespace FilmSense.Sdk;

/// <summary>An instrument operation failed (the message says why, in plain language).</summary>
public sealed class InstrumentException(string message) : Exception(message);

/// <summary>What the connected instrument is and can do.</summary>
/// <param name="Model">"FS-8" or "FS-4".</param>
/// <param name="CanAlign">Live alignment readings (firmware 9.x and later).</param>
/// <param name="CanCalibrate">System Calibration from software (polarizer motor, firmware 9.x and later).</param>
/// <param name="IsSimulated">The software instrument (<see cref="Instrument.ConnectSimulatedAsync"/>).</param>
public sealed record InstrumentInfo(string Model, string SerialNumber, string Firmware, int Leds, double NominalAngle,
    bool CanAlign, bool CanCalibrate, bool IsSimulated);

/// <summary>A live alignment reading: the spot's offsets (X, Y) and the signal. Aligned = X and Y both within ±0.02 and
/// a usable signal, as FS Studio requires before calibrating or measuring.</summary>
public sealed record AlignmentReading(double X, double Y, double Intensity)
{
    public const double Tolerance = 0.02;
    public bool XWithin => Math.Abs(X) <= Tolerance;
    public bool YWithin => Math.Abs(Y) <= Tolerance;
    public bool SignalOk => Intensity >= 1;
    public bool IsAligned => XWithin && YWithin && SignalOk;

    /// <summary>What to do next, in a sentence.</summary>
    public string Advice => !SignalOk ? "No signal: check that a sample is on the stage and the beam reaches it."
        : IsAligned ? "Aligned."
        : $"Adjust the sample stage until X and Y are both within ±{Tolerance:0.00} (X {X:+0.000;-0.000}, Y {Y:+0.000;-0.000}).";
}

/// <summary>How far a calibration is (0–1) and what it is doing.</summary>
public sealed record CalibrationProgress(double Fraction, string Text);

/// <summary>Who controls the instrument (firmware 9.10 and later). While a program controls it, the instrument's web page
/// is locked and other programs are refused.</summary>
/// <param name="Held">A program controls it (connected, or for its lease after losing its connection).</param>
/// <param name="HeldByYou">This program controls it.</param>
/// <param name="Holder">The controlling program's name ("FilmSense SDK 0.2.0 on LAB-PC"); empty when free.</param>
/// <param name="HolderAddress">The controlling computer's IP address; empty when free.</param>
/// <param name="LeaseSeconds">How long the instrument keeps control for a program that lost its connection.</param>
/// <param name="Uptime">How long the instrument software has been running.</param>
/// <param name="StartsSincePowerUp">Starts of the instrument software since power-up (1 = it hasn't restarted).</param>
/// <param name="LastCrash">The instrument software's record of its previous run's crash, or empty.</param>
public sealed record InstrumentControl(bool Held, bool HeldByYou, string Holder, string HolderAddress, int LeaseSeconds,
    TimeSpan Uptime, int StartsSincePowerUp, string LastCrash);

/// <summary>The outcome of <see cref="Instrument.CalibrateAsync"/>. RMSE values are on the usual ×1000 scale.</summary>
public sealed record CalibrationResult(bool Succeeded, bool Cancelled, string Message)
{
    /// <summary>The calibration fit's RMSE (×1000), when reported.</summary>
    public double? Rmse { get; init; }
    /// <summary>The off-sample calibration's RMSE (×1000), when reported.</summary>
    public double? OffSampleRmse { get; init; }
    /// <summary>The instrument's own report, as text.</summary>
    public string Report { get; init; } = "";
    /// <summary>The calibration values the instrument reported (source and detector rotation, angle, …).</summary>
    public IReadOnlyDictionary<string, double> Values { get; init; } = new Dictionary<string, double>();
}

/// <summary>
/// The parts of a calibration that need the person at the instrument. Implement it in your user interface (a dialog
/// with OK / Cancel, an alignment display, a progress bar); the SDK calls it in order. Calls come on the thread that
/// started the calibration (the UI thread when you start it there).
/// </summary>
public interface ICalibrationGuide
{
    /// <summary>Asks the user to do something (for example load the calibration wafer); true to go on, false to cancel.</summary>
    Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken);

    /// <summary>A live alignment reading while the user adjusts the stage (several a second). The calibration goes on
    /// by itself once the sample has been aligned for a moment.</summary>
    void ShowAlignment(AlignmentReading reading);

    /// <summary>Calibration progress (don't touch the instrument or the wafer until it finishes).</summary>
    void ShowProgress(CalibrationProgress progress);
}

/// <summary>
/// A Film Sense instrument (FS-8, FS-4) on the network: measure, align, calibrate. One operation runs at a time.
/// <code>
/// await using var fs = await Instrument.ConnectAsync("169.254.1.1");
/// var data = await fs.MeasureAsync();
/// var fit  = Fitting.Fit(model, data);
/// </code>
/// Develop without hardware with <see cref="ConnectSimulatedAsync"/>: FS Studio's software instrument.
/// </summary>
public sealed class Instrument : IAsyncDisposable
{
    private readonly IFsApiService _fs;
    private readonly SimulatedFsApiService? _sim;
    private readonly FilmModel? _simSample;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly Random _noise = new();
    // Cancelled by Disconnect/Dispose and by a lost connection (nothing reconnects this object): ends a running operation.
    private readonly CancellationTokenSource _life = new();
    private bool _connected = true;
    private bool _disconnected;   // this program disconnected (rather than the connection being lost)

    private Instrument(IFsApiService fs, SimulatedFsApiService? sim, FilmModel? simSample)
    {
        _fs = fs;
        _sim = sim;
        _simSample = simSample;
        Info = new InstrumentInfo("", "", "", 0, 65, false, false, sim != null);
        _fs.ConnectionStateChanged += (_, state) =>
        {
            if (_connected && state != FsConnectionState.Connected)
            {
                _connected = false;
                _ = _life.CancelAsync();   // not inline: this runs on the connection's failure path
                Disconnected?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    /// <summary>Why an operation ended without the instrument's answer.</summary>
    private string Lost => _disconnected ? "The instrument was disconnected." : "The connection to the instrument was lost.";

    /// <summary>Whether connecting takes control of the instrument (firmware 9.10 and later; default true): its web page is
    /// then locked and other programs are refused until this program disconnects. Set it before
    /// <see cref="ConnectAsync"/>.</summary>
    public static bool ClaimControl { get; set; } = true;

    /// <summary>The name the instrument shows for this program while it has control (printable ASCII, up to 63
    /// characters). Set it before <see cref="ConnectAsync"/>.</summary>
    public static string ClientName { get; set; } = $"FilmSense SDK {FilmSenseSdk.LicensingVersion} on {Environment.MachineName}";

    /// <summary>Connects to the instrument at <paramref name="host"/> (its address on the network; a directly
    /// connected instrument is usually 169.254.1.1). With <see cref="ClaimControl"/>, this program then controls it; a
    /// program that controls it already makes this fail with the reason. After this program lost its connection, a new
    /// connect to the same address within the lease takes its control back.</summary>
    public static async Task<Instrument> ConnectAsync(string host, int port = 4000, CancellationToken cancellationToken = default)
    {
        Guard.Enter();
        var fs = new RealFsApiService { ClaimControl = ClaimControl, ClientName = ClientName };
        if (!await fs.ConnectAsync(host, port, cancellationToken))
            throw new InstrumentException($"Could not connect to the instrument at {host}{(fs.LastConnectError is { Length: > 0 } e ? ": " + e : ".")}");
        try
        {
            var instrument = new Instrument(fs, null, null);
            await instrument.ReadInfoAsync(cancellationToken);
            return instrument;
        }
        catch
        {
            // Never leave the connection behind: its keep-alive would hold control until the process ends.
            await fs.DisconnectAsync();
            throw;
        }
    }

    /// <summary>
    /// A software instrument (FS Studio's simulator), for developing without hardware: an FS-8 whose alignment settles
    /// as if the stage were being adjusted, a System Calibration of about half a minute, and measurements of
    /// <paramref name="sample"/> (with instrument-like noise), or of a film on silicon when none is given.
    /// </summary>
    public static async Task<Instrument> ConnectSimulatedAsync(FilmModel? sample = null, CancellationToken cancellationToken = default)
    {
        Guard.Enter();
        var sim = new SimulatedFsApiService();
        await sim.ConnectAsync("simulated", 4000, cancellationToken);
        // without a sample, a 100 nm Cauchy film on silicon (the simulator's own canned file has other LEDs than an FS-8)
        var instrument = new Instrument(sim, sim, sample ?? FilmModel.Prebuilt("Cauchy on Si"));
        await instrument.ReadInfoAsync(cancellationToken);
        return instrument;
    }

    /// <summary>What the instrument is and can do.</summary>
    public InstrumentInfo Info { get; private set; }

    public bool IsConnected => _connected && _fs.ConnectionState == FsConnectionState.Connected;

    /// <summary>Raised when the connection is lost; a running <see cref="MeasureAsync"/>, <see cref="AlignAsync"/> or
    /// <see cref="CalibrateAsync"/> then ends with an <see cref="InstrumentException"/>.</summary>
    public event EventHandler? Disconnected;

    /// <summary>Who controls the instrument, as last read: on connecting (with or without <see cref="ClaimControl"/>), after
    /// <see cref="ReleaseControlAsync"/>, and while idle every 5 s with control, every 20 s without; null when the
    /// instrument's firmware predates 9.10 or the connection is down.</summary>
    public InstrumentControl? ControlState => _fs.ControlState is { } c
        ? new InstrumentControl(c.State != FsClaimState.Free, c.YouAreOwner && c.State == FsClaimState.Held, c.HolderName,
            c.HolderAddress, c.LeaseSeconds, TimeSpan.FromSeconds(c.UptimeSeconds), c.StartsSinceBoot, c.LastCrash)
        : null;

    /// <summary>Hands control of the instrument back while staying connected (disconnecting does it too).</summary>
    public Task ReleaseControlAsync() => _fs.ReleaseControlAsync();

    /// <summary>Disconnects, handing control back; a running measurement, alignment or calibration ends with an
    /// <see cref="InstrumentException"/>. After a lost connection there is nothing to hand back: the instrument keeps control
    /// for this program for its lease, and a new <see cref="ConnectAsync"/> to the same address within it still takes it
    /// back.</summary>
    public async Task DisconnectAsync()
    {
        _disconnected = true;
        _connected = false;
        _life.Cancel();
        await _fs.DisconnectAsync();
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync();

    private async Task ReadInfoAsync(CancellationToken ct)
    {
        var version = await _fs.GetVersionAsync(ct);
        double aoi = await _fs.GetNominalAoiAsync(ct) ?? 65;
        var leds = await _fs.GetLedLineshapesAsync(ct);
        var api = _fs.Api2Info;
        int n = api is { LedCount: > 0 } ? api.LedCount : leds?.Length ?? 8;
        Info = new InstrumentInfo(
            n == 4 ? "FS-4" : "FS-8",
            api?.Serial is { Length: > 0 } s ? s : version?.SerialNumber ?? "",
            api?.Firmware is { Length: > 0 } f ? f : version?.SoftwareVersion ?? "",
            n, aoi,
            api is { } a && a.Supports(140) && a.Supports(141) && a.Supports(142),
            SystemCalRunner.IsAvailable(_fs),
            _sim != null);
    }

    // ---- measuring ---------------------------------------------------------------------------------------------------

    /// <summary>Measures the sample on the stage and returns the data (as a Film Sense data file holds it). Cancelling stops
    /// the measurement on the instrument (firmware 9.x and later) and throws <see cref="OperationCanceledException"/> once the
    /// instrument has stopped; older firmware can't stop a measurement, so it finishes first and its data is discarded.</summary>
    /// <param name="acquisitionSeconds">Acquisition time; 0 keeps the instrument's setting.</param>
    public async Task<Measurement> MeasureAsync(double acquisitionSeconds = 0, CancellationToken cancellationToken = default)
    {
        Guard.Enter();
        EnsureConnected();
        await _busy.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureConnected();
            // A command once sent runs to its answer: a cancel in the middle would leave the answer on the connection.
            var none = CancellationToken.None;
            if (acquisitionSeconds > 0) await _fs.SetAcquisitionTimeAsync((float)acquisitionSeconds, none);
            // With a scan pattern selected (on the instrument's web page) a measurement runs that whole map (FS Studio clears it too).
            if (_fs.Api2Info?.SupportsStage == true && !await _fs.SetScanPatternAsync(0, none))
                throw new InstrumentException(IsConnected ? "The instrument did not clear its scan pattern." : Lost);
            if (_sim != null && _simSample != null) _sim.SetNextSingle(SimulatedFile());
            if (_fs.Api2Info?.Supports(102) == true) await MeasureStoppableAsync(acquisitionSeconds, cancellationToken);
            else if (!await _fs.SingleMeasurementAsync(none))
                throw new InstrumentException(IsConnected ? "The instrument did not complete the measurement." : Lost);
            cancellationToken.ThrowIfCancellationRequested();   // older firmware has finished it: a cancel meanwhile discards it
            var bytes = await _fs.SaveSingleMeasurementExternalAsync(none);
            if (bytes is not { Length: > 0 }) throw new InstrumentException(IsConnected ? "The instrument did not return the measured data." : Lost);
            if (bytes.AsSpan().StartsWith("Film_Sense_TranslationData"u8)) throw new InstrumentException(StaleMapMessage);
            var data = FsDataParser.OpenText(Encoding.UTF8.GetString(bytes));
            return Measurement.FromData(data, null);
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>A measurement a cancel can stop (firmware with Abort, cmd 102): started with cmd 38 and followed with cmd 39.
    /// A cancel sends Abort and waits until the instrument is idle, then throws without reading the data (an aborted
    /// measurement's file is partial, or the previous measurement's).</summary>
    private async Task MeasureStoppableAsync(double acquisitionSeconds, CancellationToken cancellationToken)
    {
        var none = CancellationToken.None;
        // cmd 13's limit: two acquisitions, twice that with Zone Average, and a minute, at least 2 minutes (an unknown
        // acquisition time counts as 300 s, the instrument's longest)
        double acq = acquisitionSeconds > 0 ? acquisitionSeconds : (await _fs.GetStateAsync(none))?.AcquisitionTime ?? 0;
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(120, 4 * (acq is > 0 and <= 300 ? acq : 300) + 60));
        if (!await _fs.SingleMeasurementStartAsync(none))
            throw new InstrumentException(IsConnected ? "The instrument is busy (measuring or calibrating)." : Lost);
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _life.Token);
        bool aborted = false;
        while (true)
        {
            try { await Task.Delay(300, aborted ? none : wake.Token); }
            catch (OperationCanceledException) { /* a cancel: stop it now */ }
            if (!aborted && wake.IsCancellationRequested)
            {
                aborted = true;
                await _fs.AbortAsync(none);
            }
            bool measuring = await _fs.SingleMeasurementInProgressAsync(none);
            if (!IsConnected) throw new InstrumentException(Lost);   // a failed poll reads as "not measuring"
            if (!measuring) break;
            if (DateTime.UtcNow > deadline)
            {
                if (!aborted) await _fs.AbortAsync(none);
                throw new InstrumentException(aborted ? "The instrument did not stop the measurement." : "The instrument did not finish the measurement in time.");
            }
        }
        // Disconnect and a lost connection end above (not connected), so an abort here is the caller's cancel
        if (aborted) throw new OperationCanceledException(cancellationToken);
    }

    /// <summary>FS Studio's wording: the instrument's data file is the map it still holds (4.x firmware keeps it through
    /// the API's own measurements).</summary>
    private const string StaleMapMessage =
        "The instrument sent back the map from its own last scan instead of this measurement (it keeps that map until its " +
        "own Measure button is pressed). On the instrument's web page, set Scan Pattern to (none) and press Measure once, " +
        "then measure again.";

    /// <summary>The simulated instrument's next data file: the sample model at its LEDs and angle, with noise ~0.001.</summary>
    private string SimulatedFile()
    {
        var m = Measurement.Simulate(_simSample!, Info.Model, Info.NominalAngle);
        foreach (var list in new[] { m.Data.N, m.Data.C, m.Data.S })
            foreach (var arr in list)
                for (int i = 0; i < arr.Length; i++) arr[i] += 0.001 * Gauss();
        return DataWriter.ToFilmSenseData(m.Data);
    }

    private double Gauss() => Math.Sqrt(-2 * Math.Log(1 - _noise.NextDouble())) * Math.Cos(2 * Math.PI * _noise.NextDouble());

    // ---- alignment ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Live alignment readings (several a second) until you stop enumerating or cancel; the instrument measures
    /// continuously meanwhile. Show them while the user adjusts the stage. The readings end when the connection is lost;
    /// <see cref="InstrumentException"/> when the instrument stops its alignment itself.
    /// </summary>
    public async IAsyncEnumerable<AlignmentReading> WatchAlignmentAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Guard.Enter();
        if (!Info.CanAlign) throw new NotSupportedException("Live alignment needs instrument firmware 9.x or later.");
        EnsureConnected();
        await _busy.WaitAsync(cancellationToken);
        try
        {
            EnsureConnected();
            var status = await _fs.StartAlignAsync(CancellationToken.None);
            if (status != FsApiStatus.Ok)
                throw new InstrumentException(status == FsApiStatus.Busy ? "The instrument is busy (measuring or calibrating)." : $"Live alignment didn't start ({status}).");
            try
            {
                uint lastSequence = 0;
                while (!cancellationToken.IsCancellationRequested && IsConnected)
                {
                    await Task.Delay(120, CancellationToken.None);
                    var a = await _fs.GetAlignAsync(CancellationToken.None);
                    // StartAlign runs the loop before it answers: not aligning now means the instrument ended it (an Abort, …)
                    if (a is { Aligning: false } && IsConnected) throw new InstrumentException("Live alignment stopped on the instrument.");
                    if (a is not { Aligning: true } || a.Sequence == 0 || a.Sequence == lastSequence) continue;
                    lastSequence = a.Sequence;
                    yield return new AlignmentReading(a.AlignX, a.AlignY, a.Intensity);
                }
            }
            finally
            {
                await _fs.StopAlignAsync(CancellationToken.None);
            }
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>
    /// Runs live alignment until the sample is aligned and steady (X and Y within ±0.02 with a usable signal, for
    /// <paramref name="steadySeconds"/>), reporting each reading; returns the last one. Cancel to give up.
    /// </summary>
    public async Task<AlignmentReading> AlignAsync(Action<AlignmentReading>? onReading = null, double steadySeconds = 1.5,
        CancellationToken cancellationToken = default)
    {
        DateTime? alignedSince = null;
        await foreach (var r in WatchAlignmentAsync(cancellationToken))
        {
            onReading?.Invoke(r);
            if (!r.IsAligned) { alignedSince = null; continue; }
            alignedSince ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - alignedSince.Value).TotalSeconds >= steadySeconds) return r;
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new InstrumentException("Alignment stopped. " + Lost);
    }

    // ---- calibration -------------------------------------------------------------------------------------------------

    /// <summary>Title and message of the calibration's first step (FS Studio's wording).</summary>
    public const string LoadWaferTitle = "Load the calibration wafer";
    public const string LoadWaferMessage =
        "Load the clean calibration wafer (native oxide on silicon, the reference wafer supplied with the instrument) on the " +
        "sample stage. A dirty, scratched or wrong wafer gives a bad calibration and degrades the accuracy of every " +
        "measurement made afterwards.";

    /// <summary>
    /// System Calibration as one action, as FS Studio runs it: asks the user to load the calibration wafer, guides the
    /// alignment (live readings; it goes on once the wafer is aligned), then calibrates on the instrument with progress
    /// (about a minute). Cancel at any point; a running calibration is stopped on the instrument. A connection lost during
    /// the calibration throws <see cref="InstrumentException"/>: the instrument may carry on with it.
    /// </summary>
    public async Task<CalibrationResult> CalibrateAsync(ICalibrationGuide guide, CancellationToken cancellationToken = default)
    {
        Guard.Enter();
        EnsureConnected();
        if (!Info.CanCalibrate)
            throw new NotSupportedException("System Calibration from software needs an instrument with the polarizer motor and firmware 9.x or later.");

        if (!await guide.ConfirmAsync(LoadWaferTitle, LoadWaferMessage, cancellationToken))
            return new CalibrationResult(false, true, "Calibration cancelled.");
        try
        {
            await AlignAsync(guide.ShowAlignment, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new CalibrationResult(false, true, "Calibration cancelled during alignment.");
        }

        EnsureConnected();
        await _busy.WaitAsync(cancellationToken);
        try
        {
            EnsureConnected();
            // A lost connection or a Disconnect cancels the runner (it would otherwise poll for the status for good) and ends the
            // wait for it at once: nothing reconnects this object, so no answer can come.
            using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _life.Token);
            InstrumentException CalibrationLost() => new((_disconnected ? "The instrument was disconnected" : "The connection to the instrument was lost") +
                " during the System Calibration: the instrument may carry on with it and keep the new calibration if it " +
                "passes. Connect again before measuring.");
            SystemCalOutcome outcome;
            try
            {
                outcome = await SystemCalRunner.RunAsync(_fs,
                    new Callback<SystemCalProgress>(p =>
                    {
                        if (IsConnected) guide.ShowProgress(new CalibrationProgress(p.Maximum > 0 ? Math.Clamp(p.Value / p.Maximum, 0, 1) : 0, p.Text));
                    }),
                    run.Token).WaitAsync(_life.Token);
            }
            catch (OperationCanceledException) when (_life.IsCancellationRequested)
            {
                run.Cancel();   // this can run inside _life's own cancel, before its link to run (disposed on leaving) has fired
                throw CalibrationLost();
            }
            // Without the connection there is no outcome to report (only one the instrument sent before it was lost), nor after
            // minutes without an answer (ContactLost: the instrument carries on by itself).
            if (outcome.ContactLost || (!IsConnected && outcome.State is not (FsSystemCalState.Succeeded or FsSystemCalState.Failed)))
                throw CalibrationLost();
            var values = new Dictionary<string, double>();
            if (outcome.Values is { } c)
            {
                values["Source rotation"] = c.SrcRot; values["Detector rotation"] = c.DetRot; values["Angle"] = c.Angle;
                values["Average intensity"] = c.AveInt; values["AlignX"] = c.AlignX; values["AlignY"] = c.AlignY;
                values["Polarizer offset"] = c.PolOffset;
            }
            string message = outcome.StartFailure ?? outcome.State switch
            {
                FsSystemCalState.Succeeded => "Calibration succeeded.",
                FsSystemCalState.Cancelled => "Calibration cancelled.",
                _ => "Calibration failed.",
            };
            return new CalibrationResult(outcome.Succeeded, outcome.State == FsSystemCalState.Cancelled, message)
            {
                Rmse = outcome.SystemFitDiff * 1000,
                OffSampleRmse = outcome.OffSampleFitDiff * 1000,
                Report = outcome.Report,
                Values = values,
            };
        }
        finally
        {
            _busy.Release();
        }
    }

    private void EnsureConnected()
    {
        if (!IsConnected) throw new InstrumentException("The instrument is not connected.");
    }

    /// <summary>Reports straight to a callback (on the thread that reports), unlike Progress&lt;T&gt;.</summary>
    private sealed class Callback<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
