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

    /// <summary>
    /// R-θ stages: where the stage's own "point under the beam" appears, relative to the beam mark (fractions of the
    /// width and the height); null = on the mark. The FS-1 counts sample point (x, y) as under the beam assuming the
    /// beam lies on R's line through the chuck's axis, at radius R. A beam a fraction of a mm off that line (or R's
    /// zero a little off the axis) shows here as a fixed image offset. It matters near the chuck's center, where a θ
    /// move turns the image about a point that isn't where the stage says.
    /// </summary>
    public double? OffsetU { get; set; }
    public double? OffsetV { get; set; }

    /// <summary>The stage fit's rms residual, in camera pixels.</summary>
    public double? ResidualPx { get; set; }

    /// <summary>Camera pixels per mm (the mean scale), for display.</summary>
    public double? PixelsPerMm { get; set; }

    public DateTime? StageCalibrated { get; set; }

    /// <summary>The calibration spot's place on the sample (stage coordinates, mm), so the dialog can show where it should appear.</summary>
    public double? FeatureX { get; set; }
    public double? FeatureY { get; set; }

    [JsonIgnore]
    public bool HasBeam => BeamU is not null && BeamV is not null && BeamRu > 0 && BeamRv > 0;

    [JsonIgnore]
    public bool HasStage => HasBeam && Matrix is { Length: 4 } m && Math.Abs(m[0] * m[3] - m[1] * m[2]) > 1e-15;

    /// <summary>
    /// How much of the sample the image spans, across and down (mm), measured by the stage calibration's known
    /// moves: M⁻¹ applied to one image width, then one image height. Null before the stage is calibrated.
    /// </summary>
    [JsonIgnore]
    public (double Width, double Height)? FieldOfViewMm
    {
        get
        {
            if (!HasStage) return null;
            var m = Matrix!;
            double det = Math.Abs(m[0] * m[3] - m[1] * m[2]);
            return (Math.Sqrt(m[3] * m[3] + m[2] * m[2]) / det, Math.Sqrt(m[1] * m[1] + m[0] * m[0]) / det);
        }
    }

    public CameraCalibration Clone() => new()
    {
        CameraId = CameraId,
        CameraName = CameraName,
        BeamU = BeamU, BeamV = BeamV, BeamRu = BeamRu, BeamRv = BeamRv,
        Matrix = Matrix?.ToArray(),
        Rotation = Rotation,
        OffsetU = OffsetU,
        OffsetV = OffsetV,
        ResidualPx = ResidualPx,
        PixelsPerMm = PixelsPerMm,
        StageCalibrated = StageCalibrated,
        FeatureX = FeatureX,
        FeatureY = FeatureY,
    };

    public static double Phi(int rotation, double x, double y) =>
        rotation == 0 || (x == 0 && y == 0) ? 0 : rotation * Math.Atan2(x, y);

    /// <summary>An R-θ stage's R (mm) and θ (degrees) with the sample point (x, y) under the beam, as the FS-1 sets them (θ = −atan2(x, y)).</summary>
    public static (double R, double ThetaDeg) StageRTheta(double x, double y) =>
        (Math.Sqrt(x * x + y * y), -Math.Atan2(x, y) * 180 / Math.PI);

    /// <summary>"R +1.20 mm and θ −3.4°": the R-θ move from (x0, y0) to (x1, y1) under the beam.</summary>
    public static string RThetaMoveText(double x0, double y0, double x1, double y1)
    {
        var (r0, t0) = StageRTheta(x0, y0);
        var (r1, t1) = StageRTheta(x1, y1);
        double dt = t1 - t0;
        while (dt > 180) dt -= 360;
        while (dt <= -180) dt += 360;
        return $"R {r1 - r0:+0.00;−0.00} mm and θ {dt:+0.0;−0.0}°";
    }

    /// <summary>The stage position that puts the sample point seen at (u, v) under the beam, with P under the beam now.</summary>
    public (double X, double Y) SampleAt(double px, double py, double u, double v)
    {
        var (fx, fy) = SamplePointAt(px, py, u, v);
        return StageFor(fx, fy);
    }

    /// <summary>The sample point (stage coordinates, mm) seen at (u, v), with P under the beam now.</summary>
    public (double X, double Y) SamplePointAt(double px, double py, double u, double v)
    {
        if (!HasStage) throw new InvalidOperationException("The stage is not calibrated to the camera.");
        var m = Matrix!;
        double du = u - BeamU!.Value - (OffsetU ?? 0), dv = v - BeamV!.Value - (OffsetV ?? 0);
        double det = m[0] * m[3] - m[1] * m[2];
        double lx = (m[3] * du - m[1] * dv) / det, ly = (-m[2] * du + m[0] * dv) / det;   // M⁻¹ (p − beam − offset)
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
        return (BeamU!.Value + (OffsetU ?? 0) + m[0] * lx + m[1] * ly, BeamV!.Value + (OffsetV ?? 0) + m[2] * lx + m[3] * ly);
    }

    /// <summary>
    /// The stage position that puts sample point (fx, fy) under the beam. Without an offset that is the point itself;
    /// with one, the point under the beam is P + R(φ)ᵀ·w, where w = −M⁻¹·offset (mm) turns with the chuck, so P is
    /// solved for.
    /// </summary>
    public (double X, double Y) StageFor(double fx, double fy)
    {
        double ou = OffsetU ?? 0, ov = OffsetV ?? 0;
        if (Rotation == 0 || (ou == 0 && ov == 0) || Matrix is not { Length: 4 } m) return (fx, fy);
        double det = m[0] * m[3] - m[1] * m[2];
        double wx = -(m[3] * ou - m[1] * ov) / det, wy = -(-m[2] * ou + m[0] * ov) / det;
        // Under the beam: G(P) = P + R(φ(P))ᵀ·w. Newton's method from P = F − R(φ(F))ᵀ·w.
        (double X, double Y) G(double x, double y)
        {
            double a = Phi(Rotation, x, y), c = Math.Cos(a), s = Math.Sin(a);
            return (x + c * wx + s * wy, y - s * wx + c * wy);
        }
        var g0 = G(fx, fy);
        double px = 2 * fx - g0.X, py = 2 * fy - g0.Y;
        for (int i = 0; i < 30; i++)
        {
            var (gx, gy) = G(px, py);
            double ex = gx - fx, ey = gy - fy;
            if (ex * ex + ey * ey < 1e-16) break;
            const double h = 1e-6;
            var (ax, ay) = G(px + h, py);
            var (bx, by) = G(px, py + h);
            double j00 = (ax - gx) / h, j10 = (ay - gy) / h, j01 = (bx - gx) / h, j11 = (by - gy) / h;
            double d = j00 * j11 - j01 * j10;
            if (Math.Abs(d) < 1e-9) break;
            double sx = (j11 * ex - j01 * ey) / d, sy = (-j10 * ex + j00 * ey) / d;
            double len = Math.Sqrt(sx * sx + sy * sy), cap = 0.5 * Math.Max(Math.Sqrt(wx * wx + wy * wy), 1e-3);
            if (len > cap) { sx *= cap / len; sy *= cap / len; }   // near the chuck's center, small careful steps
            px -= sx;
            py -= sy;
        }
        return (px, py);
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
        var all = ReadForSave();
        if (calibration is null) all.Remove(instrument);
        else all[instrument] = calibration;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string tmp = FilePath + ".tmp";   // write-then-replace: a crash never leaves a half-written file
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, JsonOpts));
        File.Move(tmp, FilePath, overwrite: true);
    }

    /// <summary>
    /// The calibrations a save adds to. The file holds every instrument's, so one that can't be read is never written
    /// over (that would lose the others): Save throws. A damaged file is moved aside first (kept as .bak), so saving
    /// again starts a new one.
    /// </summary>
    private static Dictionary<string, CameraCalibration> ReadForSave()
    {
        if (!File.Exists(FilePath)) return new Dictionary<string, CameraCalibration>();
        string text;
        try { text = File.ReadAllText(FilePath); }
        catch (Exception ex) { throw new IOException($"The calibration file could not be read ({ex.Message}). Try again.", ex); }
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, CameraCalibration>>(text, JsonOpts) ?? new Dictionary<string, CameraCalibration>();
        }
        catch (JsonException ex)
        {
            string bak = FilePath + ".bak";
            File.Move(FilePath, bak, overwrite: true);
            Services.AppLog.Error($"Camera calibration file is damaged: moved to {bak}", ex);
            throw new InvalidDataException($"The calibration file was damaged, so it was set aside as {Path.GetFileName(bak)}. Save again to start a new one.", ex);
        }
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
