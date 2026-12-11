using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Services;

// FS-API v2 (instrument firmware 9.x and later): versioned, length-prefixed commands numbered 100 and up.
// The wire format is documented in the firmware's FsApi2.cpp.

/// <summary>Status byte of every FS-API v2 response, plus two client-side outcomes.</summary>
public enum FsApiStatus
{
    Ok = 0,
    Busy = 1,
    BadArgument = 2,
    NotSupported = 3,
    UnknownCommand = 4,
    HardwareFault = 5,

    /// <summary>Another program controls the instrument (firmware 9.10); the instrument then closes the connection.</summary>
    NotOwner = 6,

    /// <summary>Client side: the connected firmware has no FS-API v2, or lacks this command (nothing was sent).</summary>
    NotAvailable = 100,

    /// <summary>Client side: the request failed on the wire (timeout or connection lost).</summary>
    CommFailure = 101,
}

/// <summary>Outcome of an FS-API v2 command that can be refused (busy, hardware fault, …).</summary>
public sealed record FsApiResult<T>(FsApiStatus Status, T? Value) where T : class
{
    public bool Ok => Status == FsApiStatus.Ok;
}

/// <summary>"GetApiInfo" (cmd 100): what this instrument's firmware and hardware support.</summary>
public sealed record FsApiInfo(
    int ApiVersion,
    string Firmware,
    string Serial,
    uint Capabilities,
    int MaxPayload,
    int Gen2,
    int LedCount,
    int CalPolarizerPositions,
    IReadOnlyList<int> Commands)
{
    public bool HasPolarizerMotor => (Capabilities & 1) != 0;
    public bool HasMappingStage => (Capabilities & 2) != 0;
    /// <summary>The angle (front-align) detector (firmware 9.02+; older firmware: cmd 60 bit 14).</summary>
    public bool HasAngleDetector => (Capabilities & 4) != 0;
    /// <summary>GetAlign (cmd 142) gives the angle of incidence with each reading (capability bit 7, firmware 9.25).</summary>
    public bool ReportsAlignAngle => (Capabilities & 128) != 0;
    /// <summary>StartSystemCal (cmd 150) takes the reference sample (capability bit 8, firmware 9.26): the calibration
    /// wafer's native oxide, or a thermal oxide on silicon (25 nm nominal, thickness fitted).</summary>
    public bool SystemCalTakesReference => (Capabilities & 256) != 0;
    public bool Supports(int command) => Commands.Contains(command);

    /// <summary>The mapping-stage commands (firmware 9.02+): move, Z move, position, home, Z auto-align, signals.</summary>
    public bool SupportsStage => HasMappingStage && new[] { 135, 136, 137, 138, 139, 143 }.All(Supports);

    /// <summary>The control claim (firmware 9.10: ClaimControl, ReleaseControl, GetControl): while a program holds it, the
    /// instrument's web page is locked and other programs are refused.</summary>
    public bool HasControlClaim => (Capabilities & 16) != 0 && Supports(103) && Supports(104) && Supports(105);

    /// <summary>The source waveplate rotator (capability bit 5, firmware 9.15): a motorized waveplate after the source
    /// polarizer (AutoComp's, on the source align port), detected when the instrument software starts. Its straight-through
    /// calibration is then the plate's (cmd 155 mode 1), and a Mueller matrix run is a plate run (cmd 170 flags bit 0) that
    /// measures all 16 elements.</summary>
    public bool HasSourceWaveplate => (Capabilities & 32) != 0;

    /// <summary>The plate-mode model (capability bit 6, firmware 9.16): with the source waveplate rotator, the firmware parks the
    /// plate for ordinary measurements and includes it in their model, makes its System Calibration with the plate (saved
    /// separately from the normal one), and gives reflection Mueller plate runs in the sample's frame (cmd 170 flags bit 1).
    /// Without it (9.15) a System Calibration can't be made with the rotator installed.</summary>
    public bool HasPlateModeModel => (Capabilities & 64) != 0;
}

/// <summary>"ClaimControl" (cmd 103) answer.</summary>
public enum FsClaimOutcome
{
    Claimed = 0,
    /// <summary>This program's key already held it (a reconnect within the lease): nothing on the instrument changed.</summary>
    Resumed = 1,
    /// <summary>Another program's claim is waiting out its lease; the instrument closes the connection.</summary>
    Refused = 2,
}

/// <summary>"ClaimControl" (cmd 103, firmware 9.10). <see cref="Epoch"/> counts fresh claims; <see cref="BootId"/> is random
/// per start of the instrument software. <see cref="MsUntilFree"/>: when refused, how long the other claim still lasts.</summary>
public sealed record FsClaimResult(
    FsClaimOutcome Result,
    int LeaseSeconds,
    uint Epoch,
    uint BootId,
    uint UptimeSeconds,
    string HolderName,
    string HolderAddress,
    uint MsUntilFree);

/// <summary>Who has the control claim.</summary>
public enum FsClaimState
{
    Free = 0,
    /// <summary>Held, with the holder connected.</summary>
    Held = 1,
    /// <summary>The holder's connection closed: the claim waits for it to reconnect until the lease runs out.</summary>
    Orphaned = 2,
}

/// <summary>"GetControl" (cmd 105, firmware 9.10), in wire order. <see cref="StartsSinceBoot"/> counts starts of the
/// instrument software since power-up (1 = no restart); <see cref="LastCrash"/> is the previous run's crash record, or
/// empty.</summary>
public sealed record FsControlState(
    FsClaimState State,
    bool YouAreOwner,
    int LeaseSeconds,
    uint MsUntilFree,
    uint Epoch,
    string HolderName,
    string HolderAddress,
    uint BootId,
    uint UptimeSeconds,
    int StartsSinceBoot,
    string LastCrash);

public enum FsStageType
{
    None = 0,
    XY = 1,
    RTheta = 2,
}

/// <summary>
/// The mapping stage ("&lt;stage block&gt;" of cmds 135–139): position in mm in the sample frame, the stage range
/// (XY: <see cref="XMin"/>…<see cref="YMax"/>; R-θ: radius up to <see cref="XMax"/>; all 0 = never defined, only the
/// limit switches apply), the Z range, the load point, the Nominal Sample Thickness (Z start for auto-align) and
/// the instrument's Align Mode (0 standard AlignY null, 1 maximize intensity, 2/3 curved surface).
/// </summary>
public sealed record FsStageState(
    FsStageType Type,
    bool Homed,
    float X,
    float Y,
    float Z,
    float XMin,
    float XMax,
    float YMin,
    float YMax,
    float ZMin,
    float ZMax,
    float LoadX,
    float LoadY,
    float NominalZ,
    int AlignMode)
{
    public bool RangeDefined => Type == FsStageType.RTheta ? XMax > 1 : XMax - XMin > 1 && YMax - YMin > 1;

    /// <summary>True when (x, y) is inside the stage range (or the range was never defined). Always true for an R-θ stage:
    /// the instrument checks its radius after the pre-align offsets, which it doesn't report, and refuses a move out of reach
    /// (BadArgument).</summary>
    public bool Reaches(double x, double y) => !RangeDefined || Type == FsStageType.RTheta
        || (x >= XMin - 1e-6 && x <= XMax + 1e-6 && y >= YMin - 1e-6 && y <= YMax + 1e-6);

    /// <summary>At the load position, within 2 mm (where nothing is under the beam); a load point at the center is none.</summary>
    public bool AtLoad => Math.Sqrt(LoadX * LoadX + LoadY * LoadY) > 2
        && Math.Sqrt((X - LoadX) * (X - LoadX) + (Y - LoadY) * (Y - LoadY)) <= 2;

    /// <summary>At the sample center, within 0.5 mm.</summary>
    public bool AtCenter => Math.Sqrt(X * X + Y * Y) <= 0.5;
}

/// <summary>"StageHome" (cmd 138): what to home or where to go.</summary>
public enum FsStageHome
{
    /// <summary>The load position (as the web UI's Load button).</summary>
    Load = 0,
    /// <summary>Home XY, then the web UI's Home destination: the center, or on an FS-Mot G2 stage its load point (0, 155).</summary>
    HomeXY = 1,
    HomeZ = 2,
}

/// <summary>"StageAutoAlign" (cmd 139): 0 aligned, 1 failed, 2 cancelled, 3 no signal anywhere in the Z range (after a
/// search); the final AlignY and intensity. <see cref="Searched"/>: there was no signal at the start, so the instrument
/// searched down from the top of the Z range for it (firmware 9.04, when asked). <see cref="ZHomed"/>: a Z move failed
/// during that search (a limit switch), so the instrument homed Z to keep its height right (9.05).</summary>
public sealed record FsStageAlignResult(int Result, float AlignY, float Intensity, FsStageState? Stage, bool Searched = false,
    bool ZHomed = false)
{
    public bool Aligned => Result == 0;

    public bool NoSignal => Result == 3;
}

/// <summary>"GetLastSignals" (cmd 143): the readings of the last measurement (no new measurement).</summary>
public sealed record FsSignals(float AveInt, float AlignX, float AlignY, float FrontInt, float FrontX, float FrontY,
    float Temperature, float ZHeight);

/// <summary>What the instrument does with uploaded files: its web page's two buttons (cmd 163).</summary>
public enum FsUploadMode
{
    /// <summary>Upload Files: each file goes where the web page's upload puts it (fs-1 replaces the program, which restarts).</summary>
    Files = 0,
    /// <summary>Update Software: one FS-1_update package, checked and installed; the instrument then reboots.</summary>
    UpdateSoftware = 1,
}

/// <summary>"GetUpload" (cmd 164, firmware 9.07): the last applied upload. <see cref="State"/> is the web page's upload
/// state: 0 processing the files, 1 preparing the update, 2 restarting, 5–7 a checksum error, 10 done (no restart).</summary>
public sealed record FsUploadState(bool Applied, bool Running, int State, int Files, uint Received)
{
    public bool Restarting => State == 2;

    public bool Done => Applied && !Running && State == 10;

    public bool ChecksumError => State is 5 or 6 or 7;
}

/// <summary>Where the polarizer sits: the two measuring orientations, or anywhere else.</summary>
public enum FsPolarizerPosition
{
    Plus45 = 0,
    Minus45 = 1,
    /// <summary>Not at ±45° (e.g. after a move to another angle); the next measurement moves back to +45° first.</summary>
    Elsewhere = 2,
}

/// <summary>
/// Polarizer state. <see cref="HomeCheck"/> is the mean step at which the home flag was seen during the
/// last move (999 = not seen); the two calibrated values are what a measurement's ±90° swing should show.
/// </summary>
public sealed record FsPolarizerState(
    float AngleDeg,
    FsPolarizerPosition Position,
    bool Homed,
    float HomeCheck,
    float HomeCheckCalMinus45,
    float HomeCheckCalPlus45,
    bool? AtAlignPosition = null);

/// <summary>The instrument's screen/mode (its own UI's mode, also driven by FS-API commands).</summary>
public enum FsInstrumentMode
{
    Single = 0,
    Continuous = 1,
    Dynamic = 2,
    Analysis = 3,
    CalTest = 4,
    Settings = 5,
}

[Flags]
public enum FsStateFlags
{
    None = 0,
    Measuring = 1,
    DynamicAcquiring = 2,
    Calibrating = 4,
    Continuous = 8,
    LockMode = 16,
    FastMode = 32,
    /// <summary>The FS-API alignment loop (StartAlign) is running.</summary>
    Aligning = 64,
    /// <summary>Any of measuring, dynamic, calibrating, continuous or aligning.</summary>
    Busy = 128,
}

/// <summary>
/// "GetAlign" (cmd 142): the latest alignment reading. <see cref="Sequence"/> counts readings since
/// StartAlign (0 = none yet), so a new reading is one with a higher number. <see cref="LedIntensities"/> (firmware
/// 9.08) is each LED's intensity in the instrument's LED order, on the same scale as <see cref="Intensity"/>; null
/// from older firmware. <see cref="AngleOfIncidence"/> (firmware 9.25) is the angle of incidence, in degrees, that a
/// measurement taken at this reading reports in its data: the calibrated angle, plus on a unit with the Y-only angle
/// detector its correction from this reading's <see cref="FrontY"/> and <see cref="AlignY"/>. That correction covers
/// tilt in the plane of incidence only, and the value means nothing without a signal (<see cref="MeasureResult"/> 2
/// or 3); null from older firmware.
/// </summary>
public sealed record FsAlignReading(
    bool Aligning,
    uint Sequence,
    float AlignX,
    float AlignY,
    float Intensity,
    float FrontX,
    float FrontY,
    float Temperature,
    int MeasureResult,
    float[]? LedIntensities = null,
    float? AngleOfIncidence = null);

/// <summary>"StartSystemCal" (cmd 150): whether the calibration started, and the check measurement it was judged on.</summary>
public sealed record FsSystemCalStart(int Result, string Message, float AlignX, float AlignY, float Intensity)
{
    /// <summary>0 = started; 1 signal too low, 2 AlignX or 3 AlignY out of spec, 4 stage auto-align error, (firmware 9.16) 5 the
    /// source waveplate rotator is installed and its plate-mode System Calibration can't run (no passed plate calibration with its
    /// position known; the message says why).</summary>
    public bool Started => Result == 0;

    /// <summary>The check measurement was taken, so its readings mean something (results 0–3; 4 and 5 refuse before it).</summary>
    public bool Checked => Result is >= 0 and <= 3;
}

public enum FsSystemCalState
{
    None = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Cancelled = 4,
}

/// <summary>
/// "GetSystemCal" (cmd 151): progress and outcome. <see cref="Step"/> is −1 during the polarizer home
/// calibration, 0…<see cref="Positions"/>−1 while measuring the polarizer positions, and
/// <see cref="Positions"/> while fitting; in plate mode (<see cref="PlateMode"/>) it counts acquisitions up to K × NP, so
/// progress comes from <see cref="PlateStep"/> / <see cref="PlateSteps"/>. The result texts come from the instrument and may
/// contain HTML.
/// <see cref="SystemFitDiff"/> / <see cref="OffSampleFitDiff"/> are the full-precision (raw) RMSEs
/// (firmware 9.01+; the texts print only 4 decimals); null when not fitted or on older firmware.
/// </summary>
public sealed record FsSystemCalStatus(
    FsSystemCalState State,
    int Step,
    int Positions,
    string StepText,
    string SystemResult,
    string OffSampleResult,
    float? SystemFitDiff = null,
    float? OffSampleFitDiff = null)
{
    /// <summary>The System Calibration under way (or last run) is made with the source waveplate (cmd 151 tail, firmware 9.16):
    /// a plate run on the reference wafer, the plate turning through its calibrated orientations at each polarizer position,
    /// saved separately from the normal System Calibration. False from older firmware.</summary>
    public bool PlateMode { get; init; }

    /// <summary>cmd 151's u16 step and steps (firmware 9.16): with the source waveplate its acquisitions, k·NP + j (the plate's
    /// orientation k, then the polarizer position j; no polarizer home calibration) of K·NP (64), = steps while fitting and
    /// after; for the normal one max(step, 0) of NP. Null from older firmware.</summary>
    public int? PlateStep { get; init; }

    /// <inheritdoc cref="PlateStep"/>
    public int? PlateSteps { get; init; }
}

/// <summary>
/// "GetSTCal" (cmd 157): Straight-Through Calibration progress and outcome. The calibration runs 5 sets of
/// <see cref="Positions"/> polarizer positions — waveplate A, B, C, D, then the waveplate removed — and waits
/// (<see cref="Waiting"/>) before each set until "STCalNext" (cmd 156). <see cref="Step"/> is −1 during the
/// polarizer home calibration, 0…5×Positions−1 while acquiring, and 5×Positions while fitting / done.
/// <see cref="FitDiff"/> is raw (null until fitted); <see cref="Result"/> may contain HTML.
/// </summary>
public sealed record FsStraightThroughCalStatus(
    FsSystemCalState State,
    int Step,
    int Positions,
    bool Waiting,
    string StepText,
    string Result,
    float? FitDiff,
    int Overloads,
    float AlignX,
    float AlignY,
    float CalTolerance,
    IReadOnlyList<float> FitDiffPerWavelength)
{
    /// <summary>The set being acquired (or waited for): 0–3 = waveplate A–D, 4 = waveplate removed,
    /// −1 = polarizer home calibration, 5 = fitting / done.</summary>
    public int Set => Step < 0 ? -1 : Positions > 0 ? Math.Min(Step / Positions, 5) : 0;

    /// <summary>The source waveplate calibration's part of the reply (firmware 9.15, appended); null from older firmware.</summary>
    public FsWaveplateCalibration? Waveplate { get; init; }
}

/// <summary>
/// "GetSTCal" (cmd 157) tail, firmware 9.15: the straight-through calibration's mode (0 the standard one, with the waveplate
/// knob and an air set; 1 the source waveplate's, cmd 155 mode 1), its progress (<see cref="Step"/> 0…<see cref="Steps"/>−1
/// acquiring, <see cref="Steps"/> = 8 polarizer positions × <see cref="OrientationCount"/> plate orientations while fitting) and
/// the last plate calibration's result (all zero until one has finished this session, and while the next runs or after it
/// was cancelled; a failed one is reported too): its Fit Diff (raw), whether that is within the
/// straight-through tolerance, per LED the plate's fitted retardance, axis offset and diattenuation and its held rotary power,
/// per orientation the plate's motor count and fitted azimuth, and the orientation pair a measurement uses by default (the
/// one whose 4 × 2 design has the smallest worst-LED condition number). The instrument's own calibration isn't changed by it.
/// </summary>
public sealed record FsWaveplateCalibration(
    int Mode,
    int Step,
    int Steps,
    int OrientationCount,
    float FitDiff,
    bool Passed,
    IReadOnlyList<FsWaveplateCalibrationLed> Leds,
    IReadOnlyList<FsWaveplateOrientation> Orientations,
    int BestA,
    int BestB,
    float BestCondition)
{
    /// <summary>The calibration is (or was last) the source waveplate's.</summary>
    public bool IsWaveplate => Mode == 1;

    /// <summary>A plate calibration has finished (its fitted values are set).</summary>
    public bool HasResult => FitDiff > 0 && float.IsFinite(FitDiff);

    /// <summary>Acquisition is done and the plate is being fitted.</summary>
    public bool Fitting => Steps > 0 && Step >= Steps;
}

/// <summary>One LED's source waveplate, as the plate calibration fitted it: retardance (deg), its axis offset from the
/// orientations' azimuths (deg), diattenuation, and the rotary power (deg) it was held at (not fitted).</summary>
public sealed record FsWaveplateCalibrationLed(float RetardanceDeg, float AxisDeg, float Diattenuation, float RotaryPowerDeg);

/// <summary>One of the plate calibration's orientations: the plate's motor count there (units of 7.2° from the rotator's
/// origin, as <see cref="FsWaveplateState.Count"/>; the first is where the calibration started) and its fitted azimuth (deg).</summary>
public sealed record FsWaveplateOrientation(int Units, float AzimuthDeg);

/// <summary>"GetWaveplate" (cmd 173, firmware 9.15): the source waveplate rotator. <see cref="PositionKnown"/> is false when a
/// move was interrupted (the instrument stopped mid-move, or a move failed): the plate calibration no longer applies until
/// the straight-through calibration is run again. <see cref="Held"/>: the motor is energized. <see cref="Count"/>: where the
/// plate is, in motor units from the rotator's origin (where the instrument first counted it; kept across restarts), not from
/// a calibration's start; <see cref="CalibrationUnits"/>: the loaded calibration's orientations (also a failed one), in the
/// same units, [0] = where that calibration started.</summary>
public sealed record FsWaveplateState(bool Present, bool PositionKnown, bool Held, bool Calibrated, int Count,
    IReadOnlyList<int> CalibrationUnits, string Message)
{
    /// <summary>A plate run can go: the plate is there, calibrated, and where the instrument thinks it is.</summary>
    public bool Ready => Present && PositionKnown && Calibrated;

    /// <summary>The plate-mode part (cmd 173's tail, firmware 9.16, capability bit 6); null from older firmware.</summary>
    public FsWaveplatePlateMode? PlateMode { get; init; }
}

/// <summary>cmd 173's tail (firmware 9.16): where the plate parks for ordinary measurements, <see cref="ParkIndex"/> = the plate
/// calibration's orientation k (from 0) whose fast axis (the LEDs' mean) is nearest +45°, at <see cref="ParkAxisDeg"/>; null
/// (NaN) without a plate calibration. <see cref="ModelActive"/>: the instrument's measurement model includes the parked plate
/// (the plate calibration is valid). <see cref="SystemCalibrationLoaded"/>: a System Calibration made with the source waveplate
/// is loaded (it belongs to the current plate calibration); <see cref="SystemCalibrationText"/> is the instrument's description
/// of it, or why there is none.</summary>
public sealed record FsWaveplatePlateMode(int? ParkIndex, double ParkAxisDeg, bool ModelActive, bool SystemCalibrationLoaded,
    string SystemCalibrationText);

/// <summary>"WaveplateControl" (cmd 174) operations.</summary>
public enum FsWaveplateOp
{
    /// <summary>Back to the calibration's start, then release the motor.</summary>
    ReturnToStart = 0,
    Release = 1,
    Hold = 2,
    /// <summary>Move by a number of units (at most 50 either way; a test).</summary>
    MoveBy = 3,
}

public enum FsMuellerState
{
    None = 0,
    Running = 1,
    Done = 2,
    Failed = 3,
    Cancelled = 4,
}

/// <summary>"GetMueller" (cmd 171, firmware 9.12): progress, and once <see cref="FsMuellerState.Done"/> the data.
/// <see cref="Message"/> says why it failed.</summary>
public sealed record FsMuellerStatus(FsMuellerState State, int PositionsDone, int Positions, string Message, FsMuellerRaw? Data);

/// <summary>A Mueller matrix measurement as the instrument returns it: per polarizer position, each LED's incident
/// Stokes vector (from the calibrated polarizer azimuth and source corrections) and detected Stokes vector (the inverse
/// instrument matrix times the detectors). The sample's Mueller matrix M satisfies detected = M · incident.</summary>
public sealed record FsMuellerRaw(double[] Wavelengths, double Temperature, double SecondsPerPosition,
    IReadOnlyList<FsMuellerPosition> Positions)
{
    /// <summary>The incident vectors include the instrument's MM calibration (firmware 9.13: each position's calibrated
    /// brightness); <see cref="Calibration"/> says which one, or why there was none.</summary>
    public bool MmCalibrated { get; init; }
    public string Calibration { get; init; } = "";

    /// <summary>The angle of incidence (deg) the instrument's measurement files report: its calibrated angle, plus on a unit
    /// with the Y-only angle detector that detector's tilt correction (firmware 9.14); NaN when the firmware doesn't send it.</summary>
    public double AngleOfIncidence { get; init; } = double.NaN;

    /// <summary>A source waveplate run (firmware 9.15, cmd 170 flags bit 0): the incident states are the plate calibration's
    /// (the polarizer's state through the plate at each orientation) times each acquisition's calibrated brightness, and each
    /// position carries its plate orientation (<see cref="FsMuellerPosition.PlateIndex"/>).</summary>
    public bool PlateRun { get; init; }

    /// <summary>A plate run's number of calibrated plate orientations (K).</summary>
    public int PlateOrientations { get; init; }

    /// <summary>Which plate calibration a plate run used (the instrument's text).</summary>
    public string PlateCalibration { get; init; } = "";

    /// <summary>The temperature (°C) the plate calibration was made at; NaN when unknown.</summary>
    public double PlateCalibrationTemperature { get; init; } = double.NaN;

    /// <summary>A plate run's states are in the reflection frame (firmware 9.16, cmd 170 flags bit 1: turned into the sample's
    /// p/s frame by the System Calibration made with the source waveplate); false = the straight-through calibration's frame
    /// (and before 9.16).</summary>
    public bool ReflectionFrame { get; init; }
}

/// <summary>"GetMMCal" (cmd 172, firmware 9.13): the instrument's Mueller matrix calibration, from its standard
/// straight-through calibration. Per LED: the brightness at each polarizer position (mean 1), a/b (brightness ≈ 1 + a·cos2P
/// + b·sin2P: the light's polarization before the polarizer), the spread of the 5 calibration sets' estimates, each set's
/// factor and the model's residual against the raw data.</summary>
public sealed record FsMuellerCalibration(bool Valid, string Message, IReadOnlyList<FsMuellerCalibrationLed> Leds)
{
    /// <summary>The source waveplate calibration's brightness table (firmware 9.15, appended); null when there is none.</summary>
    public FsWaveplateBrightness? Waveplate { get; init; }
}

public sealed record FsMuellerCalibrationLed(double[] Brightness, double A, double B, double Spread, double[] SetFactor, double[] Residual);

/// <summary>The source waveplate calibration's brightness c[led][k][j] at each plate orientation k and polarizer position j
/// (cmd 172 tail, firmware 9.15): each acquisition's calibrated brightness, mean 1 per LED.</summary>
public sealed record FsWaveplateBrightness(int Orientations, int Positions, double[][][] Brightness);

/// <summary>One position of a Mueller run: the polarizer's nominal angle (deg), the alignment readings and mean detector intensity
/// measured there, whether it couldn't be used (<see cref="Overload"/>: overloaded, too little light or too noisy), and per LED
/// [led][0..3] the incident and detected Stokes vectors (NaN = not measured). In a source waveplate run (firmware 9.15) also the
/// plate's orientation there.</summary>
public sealed record FsMuellerPosition(double AngleDeg, double AlignX, double AlignY, double Intensity, bool Overload,
    double[][] Incident, double[][] Detected)
{
    /// <summary>The plate calibration's orientation k at this position (from 0); −1 without the source waveplate.</summary>
    public int PlateIndex { get; init; } = -1;

    /// <summary>The polarizer's calibration position j (from 0); −1 when not sent (before firmware 9.15).</summary>
    public int PolarizerIndex { get; init; } = -1;

    /// <summary>The plate's motor count here (units of 7.2° from the rotator's origin, as the plate calibration's counts).</summary>
    public int PlateUnits { get; init; }

    /// <summary>The plate's fast axis here (deg, the LEDs' mean); NaN without the source waveplate.</summary>
    public double PlateAzimuthDeg { get; init; } = double.NaN;
}

/// <summary>"GetState" (cmd 101): what the instrument is doing right now.</summary>
public sealed record FsInstrumentState(
    FsInstrumentMode Mode,
    FsStateFlags Flags,
    float Temperature,
    float AcquisitionTime,
    FsPolarizerState Polarizer,
    int HardwareErrorBits,
    string Model,
    string LastError)
{
    public bool IsBusy => Flags.HasFlag(FsStateFlags.Busy);
}
