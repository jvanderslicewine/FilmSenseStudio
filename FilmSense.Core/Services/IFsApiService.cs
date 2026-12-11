namespace FilmSenseStudio.Services;

/// <summary>Connection state to the Film Sense ellipsometer (FS-1).</summary>
public enum FsConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Error,
}

/// <summary>The FS-1 operating modes controllable via the FS-API.</summary>
public enum FsMeasurementMode
{
    Single,
    Continuous,
    Dynamic,
}

/// <summary>A named analysis model available on the instrument (from "Get Models").</summary>
public sealed record FsModel(int Index, string Name, string? Folder = null);

/// <summary>A single parameter name/value pair returned by "Get Parms".</summary>
public sealed record FsParameter(string Name, float Value);

/// <summary>Decoded result of the "Get Hardware Status" command.</summary>
public sealed record FsHardwareStatus(int ConfigRaw, int ErrorsRaw)
{
    public bool IsInitialized => ConfigRaw != 0;
    public bool HasErrors => ErrorsRaw != 0;

    /// <summary>Bit 14 (0x4000) of Config: the front-align detector, shown as the Angle Detector (firmware
    /// main.c HardwareConfig; there is no mapping-stage bit — that comes from FS-API cmd 100).</summary>
    public bool HasAngleDetector => (ConfigRaw & 0x4000) != 0;
}

/// <summary>Result of the "Get Version" command.</summary>
public sealed record FsVersionInfo(string SoftwareVersion, string SerialNumber);

/// <summary>Signal parameters from "Get Signal Parms" (cmd 31): alignment + intensity.</summary>
public sealed record FsSignalParms(float AveInt, float AlignX, float AlignY, float Temp);

/// <summary>Results from "Get Cal Results" (cmd 64) after auto calibration.</summary>
public sealed record FsCalibrationResults(
    float FitDiff,
    float SrcRot,
    float DetRot,
    float Angle,
    float AveInt,
    float AlignX,
    float AlignY,
    float FrontX,
    float FrontY,
    float AveS0,
    float AveS1,
    float AveW,
    float AveDP,
    float PolOffset,
    float PolOffsetErr);

/// <summary>Status of dynamic acquisition (cmd 56).</summary>
public sealed record FsDynamicStatus(bool Acquiring, int PointCount);

/// <summary>"Stop Dynamic" (cmd 21) outcome.</summary>
public enum FsStopResult
{
    /// <summary>No answer (not connected, or the connection was lost) or an unknown reply.</summary>
    Failed,
    Stopped,
    /// <summary>No run was going.</summary>
    NoRun,
    /// <summary>Firmware 9.10: still acquiring when the instrument stopped waiting (2 × acquisition time, twice that with
    /// Zone Average, + 30 s). The connection stays up.</summary>
    NotStoppedInTime,
}

/// <summary>One dynamic measurement point (from the async data socket or polling).</summary>
public sealed record FsDynamicPoint(int Index, IReadOnlyList<FsParameter> Parameters);

/// <summary>
/// Abstraction over the Film Sense Application Programming Interface (FS-API), which
/// communicates with the ellipsometer over TCP/IP (command port 4000, async data port 4001).
/// Implemented by the real socket client and a simulator, routed via InstrumentService.
/// Cancelling a call stops waiting for it at once; a command already sent still runs to its end on the instrument, and
/// the next command waits for its reply.
/// </summary>
public interface IFsApiService
{
    FsConnectionState ConnectionState { get; }

    /// <summary>
    /// Human-readable reason the most recent <see cref="ConnectAsync"/> failed AFTER the TCP socket
    /// opened — e.g. the instrument is reachable on the network but did not answer (held by another
    /// FS-API client, since only one is allowed, or wedged from a prior session), or another program's
    /// control claim refused this one (firmware 9.10). Null when the last connect succeeded or failed at
    /// the TCP level. Surfaced to the user instead of a silent drop.
    /// </summary>
    string? LastConnectError { get; }

    /// <summary>The address the last <see cref="ConnectAsync"/> dialed: the connection's while connected, the failed one's
    /// after an error.</summary>
    string Host { get; }

    event EventHandler<FsConnectionState>? ConnectionStateChanged;

    /// <summary>Raised for each measurement result (polling or async data socket).</summary>
    event EventHandler<IReadOnlyList<FsParameter>>? ParametersReceived;

    /// <summary>Raised for each dynamic measurement point.</summary>
    event EventHandler<FsDynamicPoint>? DynamicPointReceived;

    Task<bool> ConnectAsync(string host, int port = 4000, CancellationToken cancellationToken = default);
    Task DisconnectAsync();

    /// <summary>"Communication Check" (cmd 28).</summary>
    Task<bool> CommunicationCheckAsync(CancellationToken cancellationToken = default);

    /// <summary>"Get Version" (cmd 27).</summary>
    Task<FsVersionInfo?> GetVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>"Get Hardware Status" (cmd 60).</summary>
    Task<FsHardwareStatus?> GetHardwareStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>The instrument's nominal angle of incidence (degrees), from "Get WvlCal Info" (cmd 42); null when unavailable.</summary>
    Task<double?> GetNominalAoiAsync(CancellationToken cancellationToken = default);

    /// <summary>Each LED's lineshape (its wavelength calibration: peak, width, tails, asymmetry), in the instrument's LED
    /// order, from "Get WvlCal Info" (cmd 42); null when unavailable.</summary>
    Task<Data.LedLineshape[]?> GetLedLineshapesAsync(CancellationToken cancellationToken = default);

    /// <summary>"Set Lock Mode" (cmd 10).</summary>
    Task<bool> SetLockAsync(bool locked, CancellationToken cancellationToken = default);

    /// <summary>"Get Models with Folders" (cmd 65): "(none)" first, then the top-level models, then those in folders.</summary>
    Task<IReadOnlyList<FsModel>> GetModelsAsync(CancellationToken cancellationToken = default);

    /// <summary>"Set Model Number with Folders" (cmd 66): <paramref name="modelIndex"/> is an <see cref="FsModel.Index"/> from
    /// <see cref="GetModelsAsync"/>. False when the instrument refused it (the model it had stays loaded).</summary>
    Task<bool> SetModelAsync(int modelIndex, CancellationToken cancellationToken = default);

    /// <summary>"Set Acq. Time" (cmd 18), in seconds.</summary>
    Task<bool> SetAcquisitionTimeAsync(float seconds, CancellationToken cancellationToken = default);

    /// <summary>
    /// "Set Fast Mode" (cmd 67): configures ultra-fast dynamic acquisition (used for live alignment
    /// so the analyzer is not driven through a full measurement). Auto-cleared when dynamic stops.
    /// <paramref name="acqTimeIndex"/>: 0⇒2.5ms, 1⇒1.3, 2⇒0.8, 3⇒0.5, 4⇒0.4.
    /// <paramref name="gainIndex"/>: 0⇒1, 1⇒3, 2⇒6, 3⇒12. <paramref name="wavelengthIndices"/> are
    /// the LED indices to scan (shortest = 0); typically a single wavelength for the fastest rate. More LEDs than the
    /// instrument has, or an index past its last, returns false without sending anything; none disarms Fast Mode (the
    /// instrument answers that as a refusal).
    /// </summary>
    Task<bool> SetFastModeAsync(bool noDarkCorrection, int acqTimeIndex, int gainIndex, IReadOnlyList<int> wavelengthIndices, CancellationToken cancellationToken = default);

    /// <summary>"Get Signal Parms" (cmd 31): AveInt, AlignX, AlignY, Temp, from a measurement it makes first (as long as a
    /// single measurement).</summary>
    Task<FsSignalParms?> GetSignalParmsAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads and discards from the command socket until it stays quiet, returning the
    /// byte count discarded. Use after an acquiring command whose firmware response can exceed
    /// the expected length (notably "Get Signal Parms", cmd 31) and BEFORE a mode change — a
    /// late-arriving response tail otherwise lands inside the next command's reply and desyncs
    /// the socket until the connection drops.</summary>
    Task<int> DrainCommandChannelAsync(int quietMs = 250, int maxWaitMs = 1000, CancellationToken cancellationToken = default);

    /// <summary>
    /// Factory calibration: turn on ONLY the given LED (index 0 = shortest wavelength), so an
    /// external spectrometer can capture each LED's emission spectrum (normally the LEDs cycle
    /// too fast to isolate). <paramref name="ledIndex"/> null: all LEDs off (the dark state) when
    /// <paramref name="dark"/> is true, otherwise every LED cycling again (the normal idle; not dark).
    /// Legacy cal service cmd 10 on port 4010 (not an FS-API command; see RealFsApiService).
    /// </summary>
    Task<bool> SetCalibrationLedAsync(int? ledIndex, bool dark = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Factory calibration: transmit the fitted LED lineshapes (shape + amplitude + err) to the
    /// instrument, one legacy cal-service cmd 12 per LED in ascending-wavelength order. A lineshape the
    /// instrument refuses (a value not finite, P outside 250–1100 nm, W, E_L or E_R not above 0) sends
    /// nothing: false, with the reason in <see cref="LastCalError"/>.
    /// </summary>
    Task<bool> SendLedLineshapesAsync(IReadOnlyList<Data.LedFitResult> fits, CancellationToken cancellationToken = default);

    /// <summary>Human-readable reason the most recent factory-cal command failed (the legacy
    /// calibration service on port 4010), or null when it succeeded.</summary>
    string? LastCalError { get; }

    /// <summary>"Single Measurement" (cmd 13) - blocks until the measurement finishes.</summary>
    Task<bool> SingleMeasurementAsync(CancellationToken cancellationToken = default);

    /// <summary>"Single Measurement Async" (cmd 38) - returns immediately.</summary>
    Task<bool> SingleMeasurementStartAsync(CancellationToken cancellationToken = default);

    /// <summary>"Single Measurement Status" (cmd 39) - true while a measurement is still in progress.</summary>
    Task<bool> SingleMeasurementInProgressAsync(CancellationToken cancellationToken = default);

    /// <summary>"Start/Stop Continuous Measurements" (cmds 15/16).</summary>
    Task<bool> StartContinuousAsync(CancellationToken cancellationToken = default);
    Task<bool> StopContinuousAsync(CancellationToken cancellationToken = default);

    /// <summary>"Start/Stop/Pause/Resume/Trigger Dynamic Measurements" (cmds 17/21/22/23/24).</summary>
    Task<bool> StartDynamicAsync(CancellationToken cancellationToken = default);
    Task<FsStopResult> StopDynamicAsync(CancellationToken cancellationToken = default);
    Task<bool> PauseDynamicAsync(CancellationToken cancellationToken = default);
    Task<bool> ResumeDynamicAsync(CancellationToken cancellationToken = default);
    Task<bool> TriggerDynamicAsync(CancellationToken cancellationToken = default);

    /// <summary>"Get Dynamic Measurements Status" (cmd 56).</summary>
    Task<FsDynamicStatus?> GetDynamicStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>"Get Dynamic Parameter Results" (cmd 59) for a point index.</summary>
    Task<IReadOnlyList<FsParameter>> GetDynamicParameterResultsAsync(int pointIndex, CancellationToken cancellationToken = default);

    /// <summary>"Get Parms" (cmd 14).</summary>
    Task<IReadOnlyList<FsParameter>> GetParmsAsync(CancellationToken cancellationToken = default);

    /// <summary>"Save Single Measurement" (cmd 19).</summary>
    Task<bool> SaveSingleMeasurementAsync(string folder, string fileName, CancellationToken cancellationToken = default);

    /// <summary>"Open Single Measurement" (cmd 30).</summary>
    Task<bool> OpenSingleMeasurementAsync(string folder, string fileName, CancellationToken cancellationToken = default);

    /// <summary>"Single Measurement Save External" (cmd 44): returns the data-file bytes.</summary>
    Task<byte[]?> SaveSingleMeasurementExternalAsync(CancellationToken cancellationToken = default);

    /// <summary>"Dynamic Measurements Save External" (cmd 46): returns the data-file bytes.</summary>
    Task<byte[]?> SaveDynamicMeasurementsExternalAsync(CancellationToken cancellationToken = default);

    /// <summary>"Start Auto Calibration" (cmd 61): returns immediately; poll with GetCalibrationStatusAsync.</summary>
    Task<bool> StartAutoCalibrationAsync(float nominalThicknessNm, float nominalAngleDeg, CancellationToken cancellationToken = default);

    /// <summary>"Get Calibration Status" (cmd 62): -1 in progress, 0 success, &gt;0 error.</summary>
    Task<int?> GetCalibrationStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>"Get Cal Results" (cmd 64): parameters from the last calibration.</summary>
    Task<FsCalibrationResults?> GetCalibrationResultsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the async data socket (port 4001) and awaits the connection (then starts the read loop). Callers open it
    /// before "Start Dynamic" (see DynamicMeasurementViewModel.StartAsync): the instrument pushes nothing until dynamic
    /// starts, so an early open is safe, while a late open loses the first points. Returns true once 4001 is connected.
    /// While this program controls the instrument (firmware 9.10) the socket must first bind with this program's key;
    /// throws <see cref="InvalidOperationException"/> when the instrument refuses that.
    /// </summary>
    Task<bool> StartDataStreamAsync();

    /// <summary>
    /// Closes the async data-stream socket (port 4001) and awaits full teardown of the listener task
    /// and socket. Callers must not begin the next dynamic/alignment cycle until 4001 is fully released:
    /// a fire-and-forget close raced across rapid live-align on/off toggles, leaking the listener and
    /// eventually wedging the instrument so the next "Get Parms" (cmd 14) closed the command socket.
    /// </summary>
    Task StopDataStreamAsync();

    // ---- FS-API v2 (firmware 9.x and later) ----------------------------------------------------------
    // Detected at connect (Get Version, then GetApiInfo). On older firmware these send nothing and return
    // null / NotAvailable: that firmware drops the connection on any command it doesn't know.

    /// <summary>The instrument's FS-API v2 info, read at connect; null when the firmware predates it.</summary>
    FsApiInfo? Api2Info { get; }

    /// <summary>"GetState" (v2 cmd 101): mode, busy flags, live temperature, polarizer, last error.</summary>
    Task<FsInstrumentState?> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>"Abort" (v2 cmd 102): cancels whatever is running. True if it was busy; null if unavailable.</summary>
    Task<bool?> AbortAsync(CancellationToken cancellationToken = default);

    /// <summary>"PolHome" (v2 cmd 130): homes the polarizer (ends at +45°).</summary>
    Task<FsApiResult<FsPolarizerState>> PolarizerHomeAsync(CancellationToken cancellationToken = default);

    /// <summary>"PolMoveTo" (v2 cmd 131): absolute angle in degrees, rounded to a 1.8° step; homes first if needed.</summary>
    Task<FsApiResult<FsPolarizerState>> PolarizerMoveToAsync(float angleDeg, CancellationToken cancellationToken = default);

    /// <summary>"GetPolPosition" (v2 cmd 132).</summary>
    Task<FsPolarizerState?> GetPolarizerAsync(CancellationToken cancellationToken = default);

    /// <summary>"StartAlign" (v2 cmd 140): homes the polarizer, then measures alignment continuously
    /// (the instrument's Align-mode measurement; no dynamic/fast mode, no port 4001).</summary>
    Task<FsApiStatus> StartAlignAsync(CancellationToken cancellationToken = default);

    /// <summary>"StopAlign" (v2 cmd 141).</summary>
    Task<FsApiStatus> StopAlignAsync(CancellationToken cancellationToken = default);

    /// <summary>"GetAlign" (v2 cmd 142): the latest alignment reading; null if unavailable.</summary>
    Task<FsAlignReading?> GetAlignAsync(CancellationToken cancellationToken = default);

    /// <summary>"StartSystemCal" (v2 cmd 150): starts System Calibration on the loaded, aligned calibration wafer. With the source
    /// waveplate rotator and the plate-mode model (firmware 9.16) it is made with the plate (saved separately from the normal
    /// one); result 5 (with the instrument's message) when that can't run (no passed plate calibration with its position known).
    /// <paramref name="thermalOxideReference"/> (firmware 9.26, a test; only where <see cref="FsApiInfo.SystemCalTakesReference"/>):
    /// the sample is a thermal oxide on silicon of about 21 nm in place of the calibration wafer's native oxide, fitted with
    /// Herzinger Si, its 1 nm interface and Herzinger thermal SiO2; result 7 when the instrument can't use it (the source
    /// waveplate rotator is installed, or a layer file is missing).</summary>
    Task<FsApiResult<FsSystemCalStart>> StartSystemCalibrationAsync(bool thermalOxideReference = false, CancellationToken cancellationToken = default);

    /// <summary>"GetSystemCal" (v2 cmd 151): System Calibration progress and outcome (firmware 9.16: whether it is the source
    /// waveplate's, <see cref="FsSystemCalStatus.PlateMode"/>); null if unavailable.</summary>
    Task<FsSystemCalStatus?> GetSystemCalibrationAsync(CancellationToken cancellationToken = default);

    /// <summary>"StartSTCal" (v2 cmd 155, firmware 9.01+): starts Straight-Through Calibration. The source and
    /// detector units must be mounted straight-through; it waits for <see cref="StraightThroughCalibrationNextAsync"/>
    /// before each of the 5 sets (waveplate A, B, C, D, removed). Replaces the instrument's calibration on success.
    /// An instrument with the source waveplate rotator (<see cref="FsApiInfo.HasSourceWaveplate"/>) refuses it (NotSupported):
    /// its straight-through calibration is <see cref="StartWaveplateCalibrationAsync"/>.</summary>
    Task<FsApiStatus> StartStraightThroughCalibrationAsync(CancellationToken cancellationToken = default);

    /// <summary>"StartSTCal" mode 1 (v2 cmd 155, firmware 9.15, <see cref="FsApiInfo.HasSourceWaveplate"/>): the source
    /// waveplate's straight-through calibration, with the plate mounted and nothing else in the beam (no waveplate knob, no
    /// operator steps): 8 plate orientations × the 8 polarizer calibration positions, then the plate fit. The instrument's own
    /// calibration isn't changed. Progress and the result: <see cref="GetStraightThroughCalibrationAsync"/>
    /// (<see cref="FsStraightThroughCalStatus.Waveplate"/>); Abort cancels. <paramref name="secondsPerPosition"/> ≤ 0 = the
    /// standard straight-through time. The value is a refusal's reason when the instrument sends one (NotSupported: no rotator,
    /// or not 8 polarizer positions). NotAvailable (nothing sent) without the rotator.</summary>
    Task<FsApiResult<string>> StartWaveplateCalibrationAsync(double secondsPerPosition = 0, CancellationToken cancellationToken = default);

    /// <summary>"STCalNext" (v2 cmd 156): the operator has set up the next set. True if accepted (it was waiting).</summary>
    Task<bool?> StraightThroughCalibrationNextAsync(CancellationToken cancellationToken = default);

    /// <summary>"GetSTCal" (v2 cmd 157): Straight-Through Calibration progress and outcome; null if unavailable.</summary>
    Task<FsStraightThroughCalStatus?> GetStraightThroughCalibrationAsync(CancellationToken cancellationToken = default);

    /// <summary>"StartMueller" (v2 cmd 170, firmware 9.12): homes the polarizer, then measures at each calibration
    /// position for <paramref name="secondsPerPosition"/>. Follow it with <see cref="GetMuellerAsync"/>; Abort cancels.
    /// An instrument with the source waveplate rotator refuses it (NotSupported): its runs are plate runs,
    /// <see cref="StartMuellerPlateRunAsync"/>.</summary>
    Task<FsApiStatus> StartMuellerAsync(double secondsPerPosition, CancellationToken cancellationToken = default);

    /// <summary>"StartMueller" as a source waveplate run (v2 cmd 170 flags bit 0, firmware 9.15,
    /// <see cref="FsApiInfo.HasSourceWaveplate"/>): at each plate orientation in <paramref name="orientationMask"/> (bit k = the
    /// plate calibration's orientation k), the polarizer positions in <paramref name="polarizerMask"/> (bit j = calibration
    /// position j); 0 = the instrument's defaults (−90°, −45°, 0°, +45° at the calibration's best orientation pair: 8
    /// acquisitions). The incident states then span all four Stokes components, so all 16 elements are solved. NotSupported
    /// when the plate isn't calibrated or its position is unknown (<see cref="GetWaveplateAsync"/> says which); the value is the
    /// refusal's reason when the instrument sends one. NotAvailable (nothing sent) without the rotator.
    /// <paramref name="reflection"/> (flags bit 1, firmware 9.16 with <see cref="FsApiInfo.HasPlateModeModel"/>; NotAvailable
    /// without it): a measurement in reflection, its states turned into the sample's frame by the System Calibration made with
    /// the source waveplate (NotSupported, with the reason, when there is none). Without it, the straight-through
    /// calibration's frame.</summary>
    Task<FsApiResult<string>> StartMuellerPlateRunAsync(double secondsPerPosition, int polarizerMask = 0, int orientationMask = 0,
        bool reflection = false, CancellationToken cancellationToken = default);

    /// <summary>"GetMueller" (v2 cmd 171): progress, and the data once done; null if unavailable.</summary>
    Task<FsMuellerStatus?> GetMuellerAsync(CancellationToken cancellationToken = default);

    /// <summary>"GetMMCal" (v2 cmd 172, firmware 9.13): the instrument's Mueller matrix calibration; null if unavailable.
    /// Firmware 9.15 adds the source waveplate calibration's brightness table (<see cref="FsMuellerCalibration.Waveplate"/>).</summary>
    Task<FsMuellerCalibration?> GetMuellerCalibrationAsync(CancellationToken cancellationToken = default);

    /// <summary>"GetWaveplate" (v2 cmd 173, firmware 9.15): the source waveplate rotator (present, position known, motor held,
    /// calibrated, its count and the calibration's orientations); firmware 9.16 adds where it parks and whether a System
    /// Calibration made with it is loaded (<see cref="FsWaveplateState.PlateMode"/>). Null if unavailable.</summary>
    Task<FsWaveplateState?> GetWaveplateAsync(CancellationToken cancellationToken = default);

    /// <summary>"WaveplateControl" (v2 cmd 174, firmware 9.15): back to the calibration's start (and release), release, hold,
    /// or move by <paramref name="units"/> (|n| ≤ 50; a test). Busy while measuring or calibrating. Answers with the new state.</summary>
    Task<FsApiResult<FsWaveplateState>> WaveplateControlAsync(FsWaveplateOp op, int units = 0, CancellationToken cancellationToken = default);

    // ---- Mapping stage (firmware 9.02+, see FsApiInfo.SupportsStage). Each call returns when the motion is done. ----

    /// <summary>"GetStage" (v2 cmd 137): position, range, load point, nominal Z; null if unavailable.</summary>
    Task<FsStageState?> GetStageAsync(CancellationToken cancellationToken = default);

    /// <summary>"GetStage" (v2 cmd 137) with the instrument's answer: NotSupported when it lists a mapping stage it can't drive
    /// ('Disable Mapping Stage' set, or a manual stage); NotAvailable (nothing sent) without the command.</summary>
    Task<FsApiResult<FsStageState>> GetStageResultAsync(CancellationToken cancellationToken = default);

    /// <summary>"StageMoveTo" (v2 cmd 135): absolute move to (x, y) mm in the sample frame. BadArgument outside the range.</summary>
    Task<FsApiResult<FsStageState>> StageMoveToAsync(float x, float y, CancellationToken cancellationToken = default);

    /// <summary>"StageMoveZ" (v2 cmd 136): absolute Z move (mm).</summary>
    Task<FsApiResult<FsStageState>> StageMoveZAsync(float z, CancellationToken cancellationToken = default);

    /// <summary>"StageHome" (v2 cmd 138): load position, home XY, or home Z.</summary>
    Task<FsApiResult<FsStageState>> StageHomeAsync(FsStageHome what, CancellationToken cancellationToken = default);

    /// <summary>"StageAutoAlign" (v2 cmd 139): the instrument's Z auto-align; <paramref name="fromNominal"/> starts from
    /// the Nominal Sample Thickness (as a map scan does). <paramref name="searchIfNoSignal"/> (firmware 9.04; older
    /// firmware ignores it): when there is no signal, search for it from the top of the Z range downward, then align.</summary>
    Task<FsApiResult<FsStageAlignResult>> StageAutoAlignAsync(bool fromNominal, bool searchIfNoSignal = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// "ZoneAverage" (v2 cmd 133, firmware 9.02): the FS-1's Zone Average, a.k.a. high accuracy (each measurement
    /// averages the two polarizer zones): 0 none, 1 single measurements, 2 single and dynamic. With
    /// <paramref name="set"/>, sets it for the session first. Null when unavailable (no command, no polarizer motor, busy).
    /// </summary>
    Task<int?> ZoneAverageAsync(int? set = null, CancellationToken cancellationToken = default);

    /// <summary>"GetLastSignals" (v2 cmd 143): the last measurement's alignment, angle detector and Z readings.</summary>
    Task<FsSignals?> GetLastSignalsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends files to the instrument and has it process them as its web page's Upload Files or Update Software does
    /// (v2 cmds 160–163, firmware 9.07): each file in pieces with a CRC check, then the instrument's own upload handler.
    /// Ok means the instrument started processing; it may then restart (fs-1, Trans.txt…) or reboot (an update).
    /// <paramref name="progress"/> gets the fraction sent. Cancelling stops between pieces (nothing is applied).
    /// </summary>
    Task<FsApiStatus> UploadToInstrumentAsync(IReadOnlyList<(string Name, byte[] Data)> files, FsUploadMode mode,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>"GetUpload" (v2 cmd 164): how far the instrument got with the applied upload; null when unavailable.</summary>
    Task<FsUploadState?> GetUploadStateAsync(CancellationToken cancellationToken = default);

    /// <summary>"Translator Jog" (cmd 43): relative move (mm) in the camera frame. Only on a unit with a stage (on
    /// one without, the firmware leaves the payload unread and the connection desyncs).</summary>
    Task<bool> JogStageAsync(float dx, float dy, CancellationToken cancellationToken = default);

    /// <summary>"Set Scan Pattern Number" (cmd 69): 0 = none. With a pattern selected, a single measurement runs the
    /// instrument's own map scan instead.</summary>
    Task<bool> SetScanPatternAsync(int index, CancellationToken cancellationToken = default);

    // ---- Control claim (firmware 9.10, FsApiInfo.HasControlClaim). The connect handshake claims control: the instrument's
    // web page is then locked and other programs are refused until this program disconnects. ----

    /// <summary>The last "GetControl" (v2 cmd 105) answer on this connection (read at connect and by the keep-alive); null
    /// when not connected or unavailable.</summary>
    FsControlState? ControlState { get; }

    /// <summary>This program controls the instrument.</summary>
    bool HoldsControl { get; }

    /// <summary>The connected firmware has the control claim (known once the connect handshake has read its API info).</summary>
    bool ControlSupported { get; }

    /// <summary>The connect handshake has finished (claim and cleanup included): until then commands from elsewhere would
    /// interleave with it, and the control state isn't known yet.</summary>
    bool ControlSettled { get; }

    /// <summary>After the connection dropped while this program held control: until when (UTC) the instrument keeps the
    /// claim, and a run, for a reconnect (its lease plus a 15 s margin for the instrument noticing the loss, counted from
    /// the latest it may still be running the command in flight; extended once, by up to a lease plus 15 s, when a reconnect
    /// was taken but not served); null otherwise, and after a Disconnect that handed control back. A Disconnect after the
    /// drop keeps it, and one that couldn't hand control back (a command still running) opens it.</summary>
    DateTime? ControlResumableUntil { get; }

    /// <summary>The last connect was refused by another program's claim, which expires at this time (UTC), or the instrument
    /// closed it at once (another computer's claim waits for its program to reconnect; then the latest it can end, one lease
    /// from now); null otherwise, also when this program's own claim is the one waiting (its address changed: the resume
    /// attempts go on).</summary>
    DateTime? ClaimRefusedUntil { get; }

    /// <summary>Counts <see cref="DisconnectAsync"/> calls: automatic reconnects stop when it changes.</summary>
    int UserDisconnects { get; }

    /// <summary>A Real Time run is going that a resumed claim carries on: the reconnect handshake then leaves the run (and
    /// Continuous) alone. Set by whoever runs it, from Start Dynamic's OK until Stop begins; a Disconnect clears it.</summary>
    bool CarryRun { get; set; }

    /// <summary>When (UTC) the data stream (port 4001) ended without being closed by this program; null while it runs.</summary>
    DateTime? DataStreamEndedUtc { get; }

    /// <summary>Raised when <see cref="HoldsControl"/> changes, and once each connect handshake has settled control.</summary>
    event EventHandler? ControlStateChanged;

    /// <summary>Raised when the instrument software was found to have restarted (its boot ID changed); the text says so and
    /// gives the previous run's crash record when there is one.</summary>
    event EventHandler<string>? InstrumentRestarted;

    /// <summary>Raised when the data stream (port 4001) ended by itself while the command connection still answers (the
    /// instrument cut the stream): it can be reopened with <see cref="StartDataStreamAsync"/>.</summary>
    event EventHandler? DataStreamEnded;

    /// <summary>"GetControl" (v2 cmd 105): who controls the instrument, and the instrument software's starts and last crash.
    /// From the controlling program it also renews the lease.</summary>
    Task<FsControlState?> GetControlStateAsync(CancellationToken cancellationToken = default);

    /// <summary>"ReleaseControl" (v2 cmd 104): hands control back; the connection stays up.</summary>
    Task ReleaseControlAsync();
}
