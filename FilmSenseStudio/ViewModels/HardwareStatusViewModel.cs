#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Services;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.ViewModels;

/// <summary>One line of Hardware Status: "Angle of incidence" — "65.00°".</summary>
public sealed record HardwareStatusRow(string Label, string Value);

/// <summary>
/// The Dashboard's Hardware Status (in the preview tile, where it shows until a measurement or data covers it): what
/// the connected instrument is and where its stage is. The facts that don't change are read once per connection; the
/// stage position follows the Map page's stage readings, which are kept fresh while this shows.
/// </summary>
public sealed partial class HardwareStatusViewModel : ObservableObject
{
    private readonly MeasurementViewModel _meas;
    private readonly IFsApiService _api;
    private readonly DispatcherQueue _dispatcher;

    // Read when connected and on screen; again after measurements while it shows.
    private bool _factsRead;
    private double? _aoi;
    private FsVersionInfo? _version;
    private bool _legacyAngleDetector;
    private float? _temperature;
    private FsPolarizerState? _polarizer;
    private FsWaveplateState? _waveplate;

    public HardwareStatusViewModel(MeasurementViewModel meas, IFsApiService api)
    {
        _meas = meas;
        _api = api;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _meas.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MeasurementViewModel.IsConnected) or nameof(MeasurementViewModel.ConnectionState))
                OnConnectionChanged();
            // Raised when the connect has finished: the firmware's API info (system type, capabilities) is in.
            else if (e.PropertyName == nameof(MeasurementViewModel.ShowHighAccuracy) && _shown && _meas.IsConnected)
                _ = ReadFactsAsync();
            // A measurement just ended: its angle (on units with the angle detector) and temperature are the latest.
            else if (e.PropertyName == nameof(MeasurementViewModel.IsBusy) && !_meas.IsBusy && _shown)
                _ = ReadAfterMeasurementAsync();
            // Live alignment started or stopped: where the polarizer is now (an alignment start may have homed it).
            else if (e.PropertyName == nameof(MeasurementViewModel.IsAligning) && _shown && _meas.IsConnected)
                _ = ReadPolarizerSoonAsync();
        };
        _meas.Map.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MapMeasurementViewModel.Stage) or nameof(MapMeasurementViewModel.HasStage)
                or nameof(MapMeasurementViewModel.HasCamera) or nameof(MapMeasurementViewModel.PolarCoordinates))
                Rebuild();
        };
        // A source waveplate calibration started from this app just ended (the Instrument tool's card or the Wavelength
        // Calibration procedure), the card moved the plate, or a System Calibration with the source waveplate ended: whether
        // it is calibrated now, where, and whether that System Calibration is loaded.
        Calibration.WaveplateCalibrationRunner.StateChanged += () =>
        {
            if (_shown && _meas.IsConnected) _ = ReadFactsAsync();
        };
        Rebuild();
    }

    /// <summary>Label and value, one row per fact (only the ones that apply).</summary>
    public IReadOnlyList<HardwareStatusRow> Rows { get; private set; } = Array.Empty<HardwareStatusRow>();

    /// <summary>Shown instead of the rows when not connected.</summary>
    public string EmptyText => _meas.IsConnected ? string.Empty : "Not connected. Connect to an instrument to see its hardware.";

    private bool _shown;

    /// <summary>Hardware Status is on screen: the facts are read again, and the stage is polled.</summary>
    public void SetShown(bool shown)
    {
        if (shown == _shown) return;
        _shown = shown;
        _meas.Map.SetHardwareStatusShown(shown);
        if (shown && _meas.IsConnected) _ = ReadFactsAsync();
    }

    /// <summary>After a measurement, unless another step follows at once (a stage's Z align is followed by its
    /// measurement) or a real-time run is going.</summary>
    private async Task ReadAfterMeasurementAsync()
    {
        await Task.Delay(800);
        if (_shown && _meas.IsConnected && !_meas.IsBusy && !_meas.Dynamic.IsRunning) await ReadFactsAsync();
    }

    private void OnConnectionChanged()
    {
        if (!_meas.IsConnected)
        {
            _factsRead = false;
            _aoi = null;
            _version = null;
            _legacyAngleDetector = false;
            _temperature = null;
            _polarizer = null;
            _waveplate = null;
        }
        else if (_shown && !_factsRead)
        {
            _ = ReadFactsAsync();
        }
        Rebuild();
    }

    private bool _reading, _readAgain;

    /// <summary>The instrument's version, angle of incidence and temperature (and, on older firmware, its angle detector).
    /// Asked again while reading, it reads once more after.</summary>
    private async Task ReadFactsAsync()
    {
        if (_reading) { _readAgain = true; return; }
        _reading = true;
        try
        {
            do
            {
                _readAgain = false;
                await ReadFactsOnceAsync();
            }
            while (_readAgain && _meas.IsConnected);
        }
        finally
        {
            _reading = false;
        }
        Rebuild();
    }

    private async Task ReadFactsOnceAsync()
    {
        try
        {
            _version = await _api.GetVersionAsync() ?? _version;
            _aoi = await _api.GetNominalAoiAsync() ?? _aoi;
            // Newer firmware says so in its API info (cmd 100); older says it in the hardware status (cmd 60 bit 14).
            if (_api.Api2Info is null) _legacyAngleDetector = (await _api.GetHardwareStatusAsync())?.HasAngleDetector == true;
            if (_api.Api2Info?.Supports(143) == true && await _api.GetLastSignalsAsync() is { } s
                && float.IsFinite(s.Temperature) && s.Temperature != 0)
                _temperature = s.Temperature;
            await ReadPolarizerAsync();
            // The source waveplate rotator (firmware 9.15, cmd 100 bit 5): present, calibrated, or its position unknown; with
            // 9.16 also its park and the System Calibration made with it.
            if (_api.Api2Info is { HasSourceWaveplate: true } wi && wi.Supports(173))
                _waveplate = await _api.GetWaveplateAsync() ?? _waveplate;
            else _waveplate = null;
            _factsRead = _meas.IsConnected;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Hardware Status: reading the instrument's facts failed: {ex.Message}");
        }
    }

    /// <summary>Where the polarizer is (cmd 132, which leaves a running alignment alone).</summary>
    private async Task ReadPolarizerAsync()
    {
        if (_api.Api2Info is { HasPolarizerMotor: true } info && info.Supports(132))
            _polarizer = await _api.GetPolarizerAsync() ?? _polarizer;
    }

    /// <summary>Shortly after live alignment starts or stops (its start homes the polarizer when it has moved).</summary>
    private async Task ReadPolarizerSoonAsync()
    {
        await Task.Delay(1500);
        if (!_shown || !_meas.IsConnected) return;
        try { await ReadPolarizerAsync(); }
        catch (Exception ex) { AppLog.Warn($"Hardware Status: reading the polarizer failed: {ex.Message}"); }
        Rebuild();
    }

    /// <summary>"+45.0°, homed, at the alignment position".</summary>
    private static string PolarizerText(FsPolarizerState p, CultureInfo c)
    {
        var parts = new List<string> { $"{p.AngleDeg.ToString("+0.0;-0.0;0.0", c)}°", p.Homed ? "homed" : "not homed" };
        if (p.AtAlignPosition == true) parts.Add("at the alignment position");
        return string.Join(", ", parts);
    }

    private void Rebuild()
    {
        if (!_dispatcher.HasThreadAccess) { _dispatcher.TryEnqueue(Rebuild); return; }
        var rows = new List<HardwareStatusRow>();
        if (_meas.IsConnected)
        {
            var c = CultureInfo.CurrentCulture;
            var info = _api.Api2Info;
            var map = _meas.Map;

            // A mapping system is named for its stage, Trans.txt's first entry (2 → FS-300, 1 → FS-XY150), as the
            // instrument's calibration report names it. The ellipsometer it carries (an FS-8 in an FS-300) is not
            // named: it is sold as the one system.
            string? system = map.Stage?.Type switch
            {
                FsStageType.RTheta => "FS-300",
                FsStageType.XY => "FS-XY150",
                _ => null,
            };
            if ((system ?? (info is null ? null : EllipsometerType(info))) is { } type) rows.Add(new("System type", type));
            rows.Add(new("Angle of incidence", _aoi is double a ? $"{a.ToString("0.00", c)}°" : "—"));
            if (info?.HasAngleDetector ?? _legacyAngleDetector) rows.Add(new("Angle detector", "Enabled"));
            // The instrument always turns its focus probes (lens effects: their angle spread) on with a mapping stage;
            // its FS-API does not report the setting otherwise.
            if (info?.HasMappingStage == true) rows.Add(new("Lens effects", "Enabled"));
            if (info is not null) rows.Add(new("High accuracy", info.HasPolarizerMotor && info.Supports(133) ? "Available (Zone Average)" : "Not available"));
            if (_polarizer is { } pol) rows.Add(new("Polarizer", PolarizerText(pol, c)));
            // Firmware 9.16 adds where the plate parks for ordinary measurements and whether a System Calibration made with it
            // is loaded (cmd 173's tail).
            if (info?.HasSourceWaveplate == true)
                rows.Add(new("Source waveplate", _waveplate is { } wp ? Calibration.WaveplateCalibrationRunner.StatusText(wp) : "Present"));

            if (map.HasStage)
            {
                var st = map.Stage;
                string kind = st?.Type switch
                {
                    FsStageType.RTheta => "R-θ",
                    FsStageType.XY => "X-Y",
                    _ => "Yes",
                };
                rows.Add(new("Mapping stage", st is null ? kind : st.Homed ? kind : $"{kind} (not homed)"));
                rows.Add(new("Stage position", st is null ? "—" : Position(st, map.PolarCoordinates, c)));
                rows.Add(new("Z height", st is not null && float.IsFinite(st.Z) ? $"{st.Z.ToString("0.000", c)} mm" : "—"));
                rows.Add(new("Camera", map.HasCamera ? (map.Calibration is { HasStage: true } ? "Calibrated to the stage" : "Set up (stage not calibrated)") : "None"));
            }
            if (_temperature is float t) rows.Add(new("Temperature", $"{t.ToString("0.0", c)} °C"));
            if ((info?.Serial is { Length: > 0 } sn ? sn : _version?.SerialNumber) is { Length: > 0 } serial)
                rows.Add(new("Serial number", serial));
            if ((info?.Firmware is { Length: > 0 } fw ? fw : _version?.SoftwareVersion) is { Length: > 0 } firmware)
                rows.Add(new("Firmware", firmware));
        }
        Rows = rows;
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>The instrument's own names (its calibration report's system type): FS-1, FS-1EX, FS-1UV, FS-4, FS-8.</summary>
    private static string EllipsometerType(FsApiInfo i) => i.Gen2 switch
    {
        0 => "FS-1",
        1 => i.LedCount == 4 ? "FS-1 (G2)" : "FS-1EX (G2)",
        2 => "FS-1UV (G2)",
        3 => i.LedCount == 4 ? "FS-1 (G3)" : "FS-1EX (G3)",
        4 => i.LedCount == 4 ? "FS-4" : "FS-8",
        _ => $"Generation {i.Gen2}, {i.LedCount} LEDs",
    };

    /// <summary>"X 12.50   Y -30.00 mm" or "R 32.50 mm   θ -67.4°" (Options ▸ Stage coordinates).</summary>
    private static string Position(FsStageState s, bool polar, CultureInfo c)
    {
        if (!polar) return $"X {s.X.ToString("0.00", c)}   Y {s.Y.ToString("0.00", c)} mm";
        double r = Math.Sqrt(s.X * s.X + s.Y * s.Y);
        double theta = r < 1e-6 ? 0 : Math.Atan2(s.Y, s.X) * 180 / Math.PI;
        return $"R {r.ToString("0.00", c)} mm   θ {theta.ToString("0.0", c)}°";
    }
}
