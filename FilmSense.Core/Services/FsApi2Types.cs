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
    public bool Supports(int command) => Commands.Contains(command);

    /// <summary>The mapping-stage commands (firmware 9.02+): move, Z move, position, home, Z auto-align, signals.</summary>
    public bool SupportsStage => HasMappingStage && new[] { 135, 136, 137, 138, 139, 143 }.All(Supports);

    /// <summary>The control claim (firmware 9.10: ClaimControl, ReleaseControl, GetControl): while a program holds it, the
    /// instrument's web page is locked and other programs are refused.</summary>
    public bool HasControlClaim => (Capabilities & 16) != 0 && Supports(103) && Supports(104) && Supports(105);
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

    /// <summary>True when (x, y) is inside the stage range (or the range was never defined).</summary>
    public bool Reaches(double x, double y) => !RangeDefined
        || (Type == FsStageType.RTheta
            ? Math.Sqrt(x * x + y * y) <= XMax + 1e-6
            : x >= XMin - 1e-6 && x <= XMax + 1e-6 && y >= YMin - 1e-6 && y <= YMax + 1e-6);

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
    /// <summary>Home XY, then the web UI's Home destination (center).</summary>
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
/// from older firmware.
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
    float[]? LedIntensities = null);

/// <summary>"StartSystemCal" (cmd 150): whether the calibration started, and the check measurement it was judged on.</summary>
public sealed record FsSystemCalStart(int Result, string Message, float AlignX, float AlignY, float Intensity)
{
    /// <summary>0 = started; 1 signal too low, 2 AlignX or 3 AlignY out of spec, 4 stage auto-align error.</summary>
    public bool Started => Result == 0;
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
/// <see cref="Positions"/> while fitting. The result texts come from the instrument and may contain HTML.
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
    float? OffSampleFitDiff = null);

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
