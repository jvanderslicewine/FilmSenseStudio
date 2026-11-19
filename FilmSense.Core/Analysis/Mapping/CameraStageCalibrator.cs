#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>What the calibration needs from the instrument, the camera and the user.</summary>
public interface ICameraStageIO
{
    /// <summary>Moves the stage (mm) and returns where it is, or null when it did not move.</summary>
    Task<(double X, double Y)?> MoveToAsync(double x, double y, CancellationToken ct);

    /// <summary>A camera frame taken after the stage has settled, or null.</summary>
    Task<GrayFrame?> GrabAsync(CancellationToken ct);

    /// <summary>When the feature cannot be found: the user clicks it (pixels); null = stop.</summary>
    Task<(double X, double Y)?> AskForFeatureAsync(string message, CancellationToken ct);

    /// <summary>Progress, with where the feature has been seen so far (pixels).</summary>
    void Report(string message, IReadOnlyList<(double X, double Y)> seen);
}

/// <summary>One sighting: the stage position and where the feature appeared (pixels).</summary>
public readonly record struct StageSighting(double StageX, double StageY, double ImageX, double ImageY);

public sealed record StageCameraFit(double[] MatrixPx, int Rotation, double ResidualPx, double FeatureX, double FeatureY);

public sealed record StageCalibrationOutcome(StageCameraFit? Fit, IReadOnlyList<StageSighting> Sightings, string? Error);

/// <summary>
/// Calibrates the stage to the camera from one picked feature: the stage moves by known steps, the feature
/// is found again in each frame (<see cref="TemplateMatcher"/>, or the user's click when it cannot be), and the
/// model of <see cref="CameraCalibration"/> is fit to the sightings. The steps are sized from a first small
/// move so the feature travels about a fifth of the image.
/// </summary>
public static class CameraStageCalibrator
{
    public const double MinScore = 0.6;

    public static async Task<StageCalibrationOutcome> RunAsync(ICameraStageIO io, double startX, double startY,
        double pickX, double pickY, double beamX, double beamY, bool rTheta, CancellationToken ct)
    {
        var seen = new List<StageSighting>();
        StageCalibrationOutcome Fail(string why) => new(null, seen, why);
        List<(double, double)> Seen() => seen.Select(s => (s.ImageX, s.ImageY)).ToList();

        var f0 = await io.GrabAsync(ct);
        if (f0 is null) return Fail("No camera image.");
        var tpl = TemplateMatcher.Extract(f0, pickX, pickY, TemplateMatcher.SuggestedHalfSize(f0));
        if (tpl is null) return Fail("The picked spot is too close to the edge of the image.");
        if (tpl.StdDev < 4) return Fail("The picked spot has too little contrast. Pick a sharp feature: a mark, a scratch or an edge.");
        seen.Add(new(startX, startY, pickX, pickY));
        double wide = 0.5 * Math.Max(f0.Width, f0.Height);

        async Task<(double X, double Y)?> Locate(GrayFrame f, (double X, double Y)? predicted, string where)
        {
            var m = TemplateMatcher.Find(f, tpl, predicted?.X ?? pickX, predicted?.Y ?? pickY,
                predicted is null ? wide : 0.2 * Math.Max(f.Width, f.Height));
            if (m is { Score: >= MinScore } hit) return (hit.X, hit.Y);
            return await io.AskForFeatureAsync($"The feature wasn't found {where}. Click it in the image.", ct);
        }

        // A small first move, grown until the feature moves enough to measure (or shrunk if it is lost).
        double step = 0.25, scale = 0;
        for (int attempt = 0; attempt < 8 && scale == 0; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            io.Report($"Measuring the image scale ({step:0.###} mm move)…", Seen());
            var at = await io.MoveToAsync(startX + step, startY, ct);
            if (at is null) return Fail("The stage did not move.");
            var f = await io.GrabAsync(ct);
            if (f is null) return Fail("No camera image.");
            var m = TemplateMatcher.Find(f, tpl, pickX, pickY, wide);
            if (m is not { Score: >= MinScore } hit)
            {
                if (step <= 0.03) return Fail("The feature could not be followed even on the smallest move. Try a sharper feature.");
                step /= 4;
                continue;
            }
            double moved = Math.Sqrt((hit.X - pickX) * (hit.X - pickX) + (hit.Y - pickY) * (hit.Y - pickY));
            if (moved < 4 && step < 8) { step *= 4; continue; }
            if (moved < 4) return Fail("The image does not move with the stage. Is the camera looking at the sample?");
            seen.Add(new(at.Value.X, at.Value.Y, hit.X, hit.Y));
            scale = moved / step;
        }
        if (scale == 0) return Fail("The image scale could not be measured.");

        // Moves that take the feature about a fifth of the image each way, then back to the start.
        double d = Math.Clamp(0.2 * Math.Min(f0.Width, f0.Height) / scale, 0.01, 25);
        var moves = new[] { (d, 0.0), (0.0, d), (-d, 0.0), (0.0, -d), (d, d), (-d, -d), (0.0, 0.0) };
        for (int k = 0; k < moves.Length; k++)
        {
            ct.ThrowIfCancellationRequested();
            var (dx, dy) = moves[k];
            io.Report($"Following the feature: move {k + 1} of {moves.Length}…", Seen());
            var at = await io.MoveToAsync(startX + dx, startY + dy, ct);
            if (at is null) return Fail("The stage did not move.");
            var f = await io.GrabAsync(ct);
            if (f is null) return Fail("No camera image.");
            var fit = seen.Count >= 3 ? Fit(seen, beamX, beamY, rTheta) : null;
            (double, double)? predicted = fit is null ? null : Predict(fit, beamX, beamY, at.Value.X, at.Value.Y);
            var p = await Locate(f, predicted, $"after move {k + 1}");
            if (p is null) return Fail("Calibration stopped.");
            seen.Add(new(at.Value.X, at.Value.Y, p.Value.X, p.Value.Y));
        }

        var result = Fit(seen, beamX, beamY, rTheta);
        if (result is null) return Fail("The moves could not be fit: the feature has to be seen in two directions.");
        io.Report("Calibrated.", Seen());
        return new(result, seen, null);
    }

    /// <summary>Where the fit puts the feature with (px, py) under the beam (pixels).</summary>
    public static (double X, double Y) Predict(StageCameraFit fit, double beamX, double beamY, double px, double py)
    {
        var m = fit.MatrixPx;
        double phi = CameraCalibration.Phi(fit.Rotation, px, py), c = Math.Cos(phi), s = Math.Sin(phi);
        double dx = fit.FeatureX - px, dy = fit.FeatureY - py;
        double lx = c * dx - s * dy, ly = s * dx + c * dy;
        return (beamX + m[0] * lx + m[1] * ly, beamY + m[2] * lx + m[3] * ly);
    }

    /// <summary>
    /// Fits M (pixels per mm) and the feature's stage position to the sightings; an R-θ stage tries both
    /// turning senses and keeps the better. Null when the sightings don't span two directions.
    /// </summary>
    public static StageCameraFit? Fit(IReadOnlyList<StageSighting> s, double beamX, double beamY, bool rTheta)
    {
        if (s.Count < 3) return null;
        if (!rTheta) return FitTurning(s, beamX, beamY, 0);
        var a = FitTurning(s, beamX, beamY, +1);
        var b = FitTurning(s, beamX, beamY, -1);
        if (a is null) return b;
        if (b is null) return a;
        return a.ResidualPx <= b.ResidualPx ? a : b;
    }

    private static StageCameraFit? FitTurning(IReadOnlyList<StageSighting> s, double bx, double by, int rotation)
    {
        int n = s.Count;
        var rot = s.Select(o => CameraCalibration.Phi(rotation, o.StageX, o.StageY)).ToArray();

        // Start: the chuck angle held at the first sighting's, which makes the model linear,
        // p − beam = g − N·P with N = M·R(φ0) and g = N·F.
        double[]? Row(int axis)
        {
            var ata = new double[3, 3];
            var atb = new double[3];
            foreach (var o in s)
            {
                double[] r = { 1, -o.StageX, -o.StageY };
                double t = axis == 0 ? o.ImageX - bx : o.ImageY - by;
                for (int i = 0; i < 3; i++)
                {
                    atb[i] += r[i] * t;
                    for (int j = 0; j < 3; j++) ata[i, j] += r[i] * r[j];
                }
            }
            return Solve(ata, atb);
        }
        var ru = Row(0);
        var rv = Row(1);
        if (ru is null || rv is null) return null;
        double[] N = { ru[1], ru[2], rv[1], rv[2] };
        double detN = N[0] * N[3] - N[1] * N[2];
        if (Math.Abs(detN) < 1e-12) return null;
        double fx = (N[3] * ru[0] - N[1] * rv[0]) / detN, fy = (-N[2] * ru[0] + N[0] * rv[0]) / detN;
        double c0 = Math.Cos(rot[0]), s0 = Math.Sin(rot[0]);
        double[] M = { N[0] * c0 - N[1] * s0, N[0] * s0 + N[1] * c0, N[2] * c0 - N[3] * s0, N[2] * s0 + N[3] * c0 };   // N·R(φ0)ᵀ

        // Alternate: M given F (linear), then F given M (linear), until it settles.
        if (rotation != 0)
        {
            for (int it = 0; it < 200; it++)
            {
                // M = Σ (p − b) vᵀ · (Σ v vᵀ)⁻¹ with v = R(φk)(F − Pk)
                double s00 = 0, s01 = 0, s11 = 0, pu0 = 0, pu1 = 0, pv0 = 0, pv1 = 0;
                for (int k = 0; k < n; k++)
                {
                    double c = Math.Cos(rot[k]), sn = Math.Sin(rot[k]);
                    double dx = fx - s[k].StageX, dy = fy - s[k].StageY;
                    double vx = c * dx - sn * dy, vy = sn * dx + c * dy;
                    double tu = s[k].ImageX - bx, tv = s[k].ImageY - by;
                    s00 += vx * vx; s01 += vx * vy; s11 += vy * vy;
                    pu0 += tu * vx; pu1 += tu * vy; pv0 += tv * vx; pv1 += tv * vy;
                }
                double det = s00 * s11 - s01 * s01;
                if (Math.Abs(det) < 1e-12) return null;
                double i00 = s11 / det, i01 = -s01 / det, i11 = s00 / det;
                M = new[] { pu0 * i00 + pu1 * i01, pu0 * i01 + pu1 * i11, pv0 * i00 + pv1 * i01, pv0 * i01 + pv1 * i11 };

                // F: Σ AᵀA F = Σ Aᵀ b with A = M·R(φk), b = (p − beam) + A·Pk
                var ata = new double[2, 2];
                var atb = new double[2];
                for (int k = 0; k < n; k++)
                {
                    double c = Math.Cos(rot[k]), sn = Math.Sin(rot[k]);
                    double a00 = M[0] * c + M[1] * sn, a01 = -M[0] * sn + M[1] * c;
                    double a10 = M[2] * c + M[3] * sn, a11 = -M[2] * sn + M[3] * c;
                    double b0 = s[k].ImageX - bx + a00 * s[k].StageX + a01 * s[k].StageY;
                    double b1 = s[k].ImageY - by + a10 * s[k].StageX + a11 * s[k].StageY;
                    ata[0, 0] += a00 * a00 + a10 * a10; ata[0, 1] += a00 * a01 + a10 * a11; ata[1, 1] += a01 * a01 + a11 * a11;
                    atb[0] += a00 * b0 + a10 * b1; atb[1] += a01 * b0 + a11 * b1;
                }
                ata[1, 0] = ata[0, 1];
                double d2 = ata[0, 0] * ata[1, 1] - ata[0, 1] * ata[0, 1];
                if (Math.Abs(d2) < 1e-12) return null;
                double nfx = (ata[1, 1] * atb[0] - ata[0, 1] * atb[1]) / d2, nfy = (-ata[1, 0] * atb[0] + ata[0, 0] * atb[1]) / d2;
                bool settled = Math.Abs(nfx - fx) < 1e-9 && Math.Abs(nfy - fy) < 1e-9;
                fx = nfx; fy = nfy;
                if (settled) break;
            }
        }

        var fit = new StageCameraFit(M, rotation, 0, fx, fy);
        double ss = 0;
        foreach (var o in s)
        {
            var p = Predict(fit, bx, by, o.StageX, o.StageY);
            ss += (p.X - o.ImageX) * (p.X - o.ImageX) + (p.Y - o.ImageY) * (p.Y - o.ImageY);
        }
        return fit with { ResidualPx = Math.Sqrt(ss / n) };
    }

    private static double[]? Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        var m = new double[n, n + 1];
        for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) m[i, j] = a[i, j]; m[i, n] = b[i]; }
        for (int c = 0; c < n; c++)
        {
            int piv = c;
            for (int r = c + 1; r < n; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
            if (Math.Abs(m[piv, c]) < 1e-12) return null;
            if (piv != c) for (int j = 0; j <= n; j++) (m[c, j], m[piv, j]) = (m[piv, j], m[c, j]);
            for (int r = 0; r < n; r++)
            {
                if (r == c) continue;
                double f = m[r, c] / m[c, c];
                for (int j = c; j <= n; j++) m[r, j] -= f * m[c, j];
            }
        }
        var x = new double[n];
        for (int i = 0; i < n; i++) x[i] = m[i, n] / m[i, i];
        return x;
    }

    /// <summary>The calibration in image fractions (what <see cref="CameraCalibration"/> stores).</summary>
    public static void Apply(CameraCalibration cal, StageCameraFit fit, int width, int height)
    {
        var m = fit.MatrixPx;
        cal.Matrix = new[] { m[0] / width, m[1] / width, m[2] / height, m[3] / height };
        cal.Rotation = fit.Rotation;
        cal.ResidualPx = fit.ResidualPx;
        cal.PixelsPerMm = Math.Sqrt(Math.Abs(m[0] * m[3] - m[1] * m[2]));
        cal.StageCalibrated = DateTime.Now;
    }
}
