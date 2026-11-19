#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>A camera frame as 8-bit luminance, row by row.</summary>
public sealed record GrayFrame(byte[] Pixels, int Width, int Height);

/// <summary>
/// How the USB camera sees the instrument: which camera, where the measurement beam is in its image, and how
/// the image moves with the stage. Image positions are fractions of the image width (U) and height (V) from
/// the top left, so the calibration does not depend on the camera's resolution.
/// <para>
/// The stage model: a point F of the sample (stage coordinates, mm) appears in the image at
/// <c>p = beam + M · R(φ) · (F − P)</c> when the stage has point P under the beam. M (image per mm) is fit by
/// <see cref="CameraStageCalibrator"/>. R(φ) turns with the chuck of an R-θ stage (φ = ±atan2(x, y) of P, the
/// sign found by the fit); an XY stage does not turn (φ = 0).
/// </para>
/// </summary>
public sealed class CameraCalibration
{
    public string CameraId { get; set; } = string.Empty;

    public string CameraName { get; set; } = string.Empty;

    /// <summary>Beam ellipse center (U, V) and semi-axes (fractions of the width and the height); null = not marked.</summary>
    public double? BeamU { get; set; }
    public double? BeamV { get; set; }
    public double? BeamRu { get; set; }
    public double? BeamRv { get; set; }

    /// <summary>M row by row: [dU/dx, dU/dy, dV/dx, dV/dy] per mm (lab frame); null = the stage is not calibrated.</summary>
    public double[]? Matrix { get; set; }

    /// <summary>R-θ stages: +1 or −1, how the image turns with the chuck; 0 = an XY stage.</summary>
    public int Rotation { get; set; }

    /// <summary>The stage fit's rms residual, in camera pixels.</summary>
    public double? ResidualPx { get; set; }

    /// <summary>Camera pixels per mm (the mean scale), for display.</summary>
    public double? PixelsPerMm { get; set; }

    public DateTime? StageCalibrated { get; set; }

    [JsonIgnore]
    public bool HasBeam => BeamU is not null && BeamV is not null && BeamRu > 0 && BeamRv > 0;

    [JsonIgnore]
    public bool HasStage => HasBeam && Matrix is { Length: 4 } m && Math.Abs(m[0] * m[3] - m[1] * m[2]) > 1e-15;

    public CameraCalibration Clone() => new()
    {
        CameraId = CameraId,
        CameraName = CameraName,
        BeamU = BeamU, BeamV = BeamV, BeamRu = BeamRu, BeamRv = BeamRv,
        Matrix = Matrix?.ToArray(),
        Rotation = Rotation,
        ResidualPx = ResidualPx,
        PixelsPerMm = PixelsPerMm,
        StageCalibrated = StageCalibrated,
    };

    public static double Phi(int rotation, double x, double y) =>
        rotation == 0 || (x == 0 && y == 0) ? 0 : rotation * Math.Atan2(x, y);

    /// <summary>The stage position that puts the sample point seen at (u, v) under the beam, with P under the beam now.</summary>
    public (double X, double Y) SampleAt(double px, double py, double u, double v)
    {
        if (!HasStage) throw new InvalidOperationException("The stage is not calibrated to the camera.");
        var m = Matrix!;
        double du = u - BeamU!.Value, dv = v - BeamV!.Value;
        double det = m[0] * m[3] - m[1] * m[2];
        double lx = (m[3] * du - m[1] * dv) / det, ly = (-m[2] * du + m[0] * dv) / det;   // M⁻¹ (p − beam)
        double phi = Phi(Rotation, px, py), c = Math.Cos(phi), s = Math.Sin(phi);
        return (px + c * lx + s * ly, py - s * lx + c * ly);                                // P + R(φ)ᵀ · that
    }

    /// <summary>Where the sample point (fx, fy) appears in the image with P under the beam.</summary>
    public (double U, double V) ImageOf(double px, double py, double fx, double fy)
    {
        if (!HasStage) throw new InvalidOperationException("The stage is not calibrated to the camera.");
        var m = Matrix!;
        double phi = Phi(Rotation, px, py), c = Math.Cos(phi), s = Math.Sin(phi);
        double dx = fx - px, dy = fy - py;
        double lx = c * dx - s * dy, ly = s * dx + c * dy;
        return (BeamU!.Value + m[0] * lx + m[1] * ly, BeamV!.Value + m[2] * lx + m[3] * ly);
    }
}

/// <summary>Camera calibrations, one per instrument (by serial number), in %LOCALAPPDATA%\FilmSenseStudio\CameraCalibration.json.</summary>
public static class CameraCalibrationStore
{
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FilmSenseStudio", "CameraCalibration.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static CameraCalibration? Load(string instrument)
    {
        var all = ReadAll();
        return all.TryGetValue(instrument, out var c) ? c : null;
    }

    public static void Save(string instrument, CameraCalibration? calibration)
    {
        var all = ReadAll();
        if (calibration is null) all.Remove(instrument);
        else all[instrument] = calibration;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(all, JsonOpts));
    }

    private static Dictionary<string, CameraCalibration> ReadAll()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Dictionary<string, CameraCalibration>>(File.ReadAllText(FilePath), JsonOpts)
                    ?? new Dictionary<string, CameraCalibration>();
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Camera calibration file could not be read", ex);
        }
        return new Dictionary<string, CameraCalibration>();
    }
}
