#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>Moving the stage and seeing the result: what the calibration and click-to-move need from the instrument and camera.</summary>
public interface ICameraStageMover
{
    /// <summary>
    /// Moves the stage (mm) and returns where it is, or null when it did not move. With <paramref name="alignZ"/> a
    /// non-flat sample is Z-aligned after the move (when that's wanted), so the beam mark in the image is true at
    /// the new place; click-to-move's tiny corrections go without.
    /// </summary>
    Task<(double X, double Y)?> MoveToAsync(double x, double y, bool alignZ, CancellationToken ct);

    /// <summary>A camera frame taken after the stage has settled, or null.</summary>
    Task<GrayFrame?> GrabAsync(CancellationToken ct);
}

/// <summary>A box found in a frame: its center (pixels) and how far it is turned (radians).</summary>
public readonly record struct FoundBox(double X, double Y, double Angle);

/// <summary>What the calibration needs from the instrument, the camera and the user.</summary>
public interface ICameraStageIO : ICameraStageMover
{
    /// <summary>The spot wasn't found after a move: the user clicks it (pixels); null = stop.</summary>
    Task<(double X, double Y)?> AskForSpotAsync(string message, CancellationToken ct);

    /// <summary>
    /// Progress: where the spot was found (pixels), the box it was found with, and where the fit so far expects
    /// the spot; each null when not known.
    /// </summary>
    void Report(string message, (double X, double Y)? found, FoundBox? box, (double X, double Y)? expected);
}

/// <summary>One sighting: the stage position and where the feature appeared (pixels).</summary>
public readonly record struct StageSighting(double StageX, double StageY, double ImageX, double ImageY);

/// <summary>The fit: M (pixels per mm), the turning sense, the rms miss (pixels), the feature's stage position (mm), and on
/// an R-θ stage where the stage's own point under the beam appears relative to the beam mark (pixels).</summary>
public sealed record StageCameraFit(double[] MatrixPx, int Rotation, double ResidualPx, double FeatureX, double FeatureY,
    double OffsetX = 0, double OffsetY = 0, double OffsetSignificance = 0);

public sealed record StageCalibrationOutcome(StageCameraFit? Fit, IReadOnlyList<StageSighting> Sightings, string? Error);

/// <summary>
/// Calibrates the stage to the camera from one boxed feature: the stage moves by known steps, the feature
/// is found again in each frame (<see cref="TemplateMatcher"/>, or the user's click when it cannot be), and the
/// model of <see cref="CameraCalibration"/> is fit to the sightings. The steps are sized from a first small
/// move so the feature travels at most a fifth of the image, less when it was boxed nearer an edge, so it stays
/// in view; on an XY stage the Y steps are sized from a half move in Y of their own. An R-θ stage moves in pure R and pure θ steps, starting off the chuck center (<see cref="MinThetaRadius"/>).
/// Its chuck turns with θ, so the feature is looked for
/// turned by the chuck's turn since the first frame, both ways (the image's sense isn't known until the fit).
/// </summary>
public static class CameraStageCalibrator
{
    public const double MinScore = 0.6;

    /// <summary>A copy of the feature elsewhere in the image matching this well (or better) is refused.</summary>
    public const double RepeatLimit = 0.9;

    /// <summary>Below this chuck turn (radians) the feature is matched unturned.</summary>
    private const double MinTurn = 0.5 * Math.PI / 180;

    /// <summary>The largest θ move (radians).</summary>
    private const double MaxTurn = 45 * Math.PI / 180;

    /// <summary>
    /// The first θ moves (radians): small enough that the feature still matches turned as a flat picture, even by a
    /// camera that looks at an angle (which sees a turn with a shear). After them the fit so far knows how a turn
    /// looks, and the larger turns are matched that way.
    /// </summary>
    private const double SmallTurn = 6 * Math.PI / 180;

    /// <summary>R-θ moves take the boxed feature this share of its room to the image edge.</summary>
    private const double RangeShare = 0.85;

    /// <summary>
    /// R-θ: the calibration starts at least this far from the chuck center (mm), and its moves stay out there. At the
    /// center the stage position doesn't say where the chuck is turned, so the first move out could turn it by any
    /// amount, up to half a turn: the image swings, and the scale measured from that move is far off.
    /// </summary>
    public const double MinThetaRadius = 0.5;

    /// <summary>R-θ: the stage at (x, y) is too near the chuck center to calibrate from.</summary>
    public static bool NearChuckCenter(double x, double y) => x * x + y * y < MinThetaRadius * MinThetaRadius;

    /// <summary>The boxed feature keeps this far from the image's edges (pixels).</summary>
    private const double EdgeMargin = 6;

    /// <summary>The least room the feature needs to move in, as a fraction of the image's short side: smaller moves measure the scale too roughly.</summary>
    private const double MinTravelFraction = 0.1;

    /// <summary>Why a boxed feature can't be followed (too little contrast, a copy elsewhere in the frame), or null when it can.</summary>
    public static string? CheckFeature(GrayFrame f, FeatureBox box)
    {
        var tpl = TemplateMatcher.Extract(f, box);
        if (tpl is null) return "The box reaches past the image edge.";
        if (Travel(f, box) < Math.Max(8, MinTravelFraction * Math.Min(f.Width, f.Height)))
            return "Too close to the image edge. Pick a feature nearer the middle.";
        if (tpl.StdDev < 4) return "Too little contrast. Pick a sharp feature.";
        double copy = TemplateMatcher.RepeatScore(f, tpl, box.X, box.Y);
        if (copy >= RepeatLimit)
            return $"Appears more than once ({copy:0.00}). Pick a unique feature.";
        return null;
    }

    /// <param name="box">The boxed feature: what the matcher looks for (pixels).</param>
    /// <param name="spot">The point within the box that is followed and fit (pixels); the box's center unless the user picked one.</param>
    public static async Task<StageCalibrationOutcome> RunAsync(ICameraStageIO io, double startX, double startY,
        FeatureBox box, (double X, double Y) spot, double beamX, double beamY, bool rTheta, CancellationToken ct)
    {
        var seen = new List<StageSighting>();
        StageCalibrationOutcome Fail(string why) => new(null, seen, why);
        if (rTheta && NearChuckCenter(startX, startY))
            return Fail($"Too near the chuck's center. Move the sample at least {MinThetaRadius} mm off center, mark a feature there, and calibrate again.");
        double pickX = spot.X, pickY = spot.Y;
        double ox = spot.X - box.X, oy = spot.Y - box.Y;   // the spot's offset from the box center

        var f0 = await io.GrabAsync(ct);
        if (f0 is null) return Fail("No camera image.");
        // The matching runs on the thread pool (it only reads the frame and the template), so a large frame doesn't
        // hold up the caller (the dialog's UI thread); the io calls stay on the caller's context.
        if (await Task.Run(() => CheckFeature(f0, box), ct) is { } bad) return Fail(bad);
        var tpl = TemplateMatcher.Extract(f0, box)!;
        seen.Add(new(startX, startY, pickX, pickY));
        double wide = 0.5 * Math.Max(f0.Width, f0.Height);
        double travel = Travel(f0, box);   // CheckFeature made sure it is enough

        // R-θ moves are pure R (the image shifts without turning) or pure θ (it turns about the chuck center).
        // The firmware turns the chuck to −atan2(x, y), so the angle used here is atan2(x, y).
        double r0 = Math.Sqrt(startX * startX + startY * startY), phi0 = Math.Atan2(startX, startY);
        (double X, double Y) Polar(double r, double phi) => (r * Math.Sin(phi), r * Math.Cos(phi));

        // The chuck's turn since the first frame (radians; R-θ only).
        double Turn(double x, double y)
        {
            if (!rTheta) return 0;
            double t = Math.Atan2(x, y) - Math.Atan2(startX, startY);
            while (t > Math.PI) t -= 2 * Math.PI;
            while (t <= -Math.PI) t += 2 * Math.PI;
            return t;
        }

        // Where the spot is: the box found, and the spot carried with it. When the chuck has turned, the box is looked
        // for turned both ways as a flat picture and, with a fit so far, as the fit says a turn shows it (the image
        // map: a turn with the shear of a camera that looks at an angle); the best match wins. Searched around
        // (cx, cy), a spot position.
        ((double X, double Y) Spot, FoundBox Box)? FindSpot(GrayFrame f, double turn, double[]? map, double cx, double cy, double radius)
        {
            radius += Math.Sqrt(ox * ox + oy * oy);
            var maps = new List<double[]>();
            if (Math.Abs(turn) < MinTurn) maps.Add(new[] { 1.0, 0, 0, 1 });
            else foreach (double a in new[] { turn, -turn }) maps.Add(new[] { Math.Cos(a), -Math.Sin(a), Math.Sin(a), Math.Cos(a) });
            if (map is not null) maps.Add(map);
            (double X, double Y, double Score, double[] A)? best = null;
            foreach (var am in maps)
            {
                double sx = am[0] * ox + am[1] * oy, sy = am[2] * ox + am[3] * oy;   // the spot's offset from the box, now
                var t = am[0] == 1 && am[1] == 0 && am[2] == 0 && am[3] == 1 ? tpl : tpl.Warped(am);
                if (TemplateMatcher.Find(f, t, cx - sx, cy - sy, radius) is { } m && (best is null || m.Score > best.Value.Score))
                    best = (m.X, m.Y, m.Score, am);
            }
            if (best is not { Score: >= MinScore } b) return null;
            var ab = b.A;
            return ((b.X + ab[0] * ox + ab[1] * oy, b.Y + ab[2] * ox + ab[3] * oy), new FoundBox(b.X, b.Y, Math.Atan2(ab[2] - ab[1], ab[0] + ab[3])));
        }

        // A small first move (on an R-θ stage, out in R), grown until the spot moves enough to measure, or shrunk
        // if it is lost.
        double step = 0.25, scale = 0;
        double vRx = 0, vRy = 0;   // R-θ: how the image moves per mm of R (pixels), from this first move
        (double X, double Y) lastAt = (startX, startY);   // where the last first move left the stage, and its step
        double lastStep = 0, tooSmall = 0;                 // tooSmall: the largest step the spot was found moving too little at
        for (int attempt = 0; attempt < 8 && scale == 0; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            io.Report("Measuring the scale…", null, null, null);
            (double X, double Y) first = rTheta ? Polar(r0 + step, phi0) : (startX + step, startY);
            var at = await io.MoveToAsync(first.X, first.Y, alignZ: true, ct);
            if (at is null) return Fail("The stage did not move.");
            lastAt = at.Value;
            lastStep = step;
            var f = await io.GrabAsync(ct);
            if (f is null) return Fail("No camera image.");
            double turn = Turn(at.Value.X, at.Value.Y);
            var found = await Task.Run(() => FindSpot(f, turn, null, pickX, pickY, wide), ct);
            if (found is not { } hit)
            {
                // The user will place it: past the smallest step, or here when a smaller step moved it too little
                // to measure (shrinking again would only go back and forth).
                if (step <= 0.03 || tooSmall > 0) break;
                step /= 4;
                continue;
            }
            var p = hit.Spot;
            double moved = Math.Sqrt((p.X - pickX) * (p.X - pickX) + (p.Y - pickY) * (p.Y - pickY));
            if (moved < 4 && step < 8) { tooSmall = step; step *= 4; continue; }
            if (moved < 4) return Fail("The image doesn't move with the stage.");
            io.Report("Scale measured.", p, hit.Box, null);
            seen.Add(new(at.Value.X, at.Value.Y, p.X, p.Y));
            scale = moved / step;
            vRx = (p.X - pickX) / step;
            vRy = (p.Y - pickY) / step;
        }
        if (scale == 0)
        {
            // Not measured on any first move: the user places the spot where the last one left the stage.
            var p = await io.AskForSpotAsync("Click the feature in the image.", ct);
            if (p is null) return Fail("Stopped.");
            double moved = Math.Sqrt((p.Value.X - pickX) * (p.Value.X - pickX) + (p.Value.Y - pickY) * (p.Value.Y - pickY));
            if (moved < 2) return Fail("The feature didn't move with the stage.");
            seen.Add(new(lastAt.X, lastAt.Y, p.Value.X, p.Value.Y));
            scale = moved / lastStep;
            vRx = (p.Value.X - pickX) / lastStep;
            vRy = (p.Value.Y - pickY) / lastStep;
        }

        // How far the box can shift along the image direction (ux, uy) and stay in view (pixels).
        double RoomAlong(double cx, double cy, double ux, double uy)
        {
            double t = double.PositiveInfinity;
            if (ux > 1e-9) t = Math.Min(t, (f0.Width - EdgeMargin - box.Width / 2 - cx) / ux);
            if (ux < -1e-9) t = Math.Min(t, (cx - box.Width / 2 - EdgeMargin) / -ux);
            if (uy > 1e-9) t = Math.Min(t, (f0.Height - EdgeMargin - box.Height / 2 - cy) / uy);
            if (uy < -1e-9) t = Math.Min(t, (cy - box.Height / 2 - EdgeMargin) / -uy);
            return Math.Max(0, t);
        }

        // The box's room to the nearest edge, centered at (cx, cy) (pixels).
        double RoomAround(double cx, double cy) =>
            Math.Max(0, Math.Min(Math.Min(cx - box.Width / 2, f0.Width - cx - box.Width / 2),
                                 Math.Min(cy - box.Height / 2, f0.Height - cy - box.Height / 2)) - EdgeMargin);

        // Moves that keep the box in view, then back to the start.
        double d = Math.Clamp(travel / scale, 0.005, 25);
        var moves = new List<(double X, double Y, string What)>();
        if (rTheta)
        {
            void Add(double r, double phi, string what) { var q = Polar(r, phi); moves.Add((q.X, q.Y, what)); }

            // R: a pure R move slides the image along one direction (measured by the first move) without turning
            // it. The moves go as far each way as the box has room for in that direction, so R is measured over
            // most of the image. Inward they stop short of the chuck center.
            double vR = Math.Sqrt(vRx * vRx + vRy * vRy), ux = vRx / vR, uy = vRy / vR;
            double rOut = Math.Min(25, RangeShare * RoomAlong(box.X, box.Y, ux, uy) / vR);
            double rIn = Math.Min(Math.Min(25, RangeShare * RoomAlong(box.X, box.Y, -ux, -uy) / vR), r0 - MinThetaRadius);
            Add(r0 + rOut / 2, phi0, "out in R");
            Add(r0 + rOut, phi0, "further out in R");
            if (rIn > 0.2 * rOut)
            {
                Add(r0 - rIn / 2, phi0, "in in R");
                Add(r0 - rIn, phi0, "further in in R");
            }

            // θ: a pure θ move turns the image about the chuck center, which appears at beam + vR·r. The box
            // circles it at its distance from there; the turn is sized so the box stays in view.
            double hx = box.X - beamX - vRx * r0, hy = box.Y - beamY - vRy * r0;   // from the chuck center's image
            double far = Math.Sqrt(hx * hx + hy * hy) + 0.5 * Math.Sqrt(box.Width * box.Width + box.Height * box.Height);
            double dPhi = Math.Min(MaxTurn, RangeShare * RoomAround(box.X, box.Y) / Math.Max(far, 1));
            if (SmallTurn < dPhi / 2)
            {
                Add(r0, phi0 + SmallTurn, "turning θ a little");
                Add(r0, phi0 - SmallTurn, "turning θ a little the other way");
            }
            Add(r0, phi0 + dPhi / 2, "turning θ one way");
            Add(r0, phi0 + dPhi, "turning θ further");
            Add(r0, phi0 - dPhi / 2, "turning θ the other way");
            Add(r0, phi0 - dPhi, "turning θ further the other way");

            // θ again at a second radius. How fast the image turns at two radii fixes where the chuck's turning center
            // really is; with turns at one radius, a beam a little off R's line would just bend M.
            double rT2 = r0 + rOut;
            if (rOut >= Math.Max(0.5, 0.25 * r0))
            {
                // An R move slides the chuck center and the box together, so the box circles at the same distance.
                double bx2 = box.X + vRx * (rT2 - r0), by2 = box.Y + vRy * (rT2 - r0);
                double dPhi2 = Math.Min(MaxTurn, RangeShare * RoomAround(bx2, by2) / Math.Max(far, 1));
                if (dPhi2 >= 2 * MinTurn)
                {
                    Add(rT2, phi0 + dPhi2, "turning θ farther out");
                    Add(rT2, phi0 - dPhi2, "turning θ farther out, the other way");
                }
            }
        }
        else
        {
            // The scale is measured along X only, and a camera that looks at an angle sees Y move more (or less) per
            // mm. So Y first goes half way, and the other Y moves are sized from that (XYMoves after move 2).
            moves.Add((startX + d, startY, "in +X"));
            moves.Add((startX, startY + d / 2, "a little in +Y"));
            moves.AddRange(XYMoves(d));
        }
        moves.Add((startX, startY, "back to the start"));

        // XY: the moves after the half +Y one, with Y moves of dy (mm); diagonals go as far as the plain moves.
        List<(double X, double Y, string What)> XYMoves(double dy)
        {
            double hx = 0.7 * d, hy = 0.7 * dy;
            return new[] { (0.0, dy, "in +Y"), (-d, 0.0, "in −X"), (0.0, -dy, "in −Y"), (hx, hy, "diagonally"), (-hx, -hy, "diagonally back") }
                .Select(m => (startX + m.Item1, startY + m.Item2, m.Item3)).ToList();
        }

        for (int k = 0; k < moves.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            var (tx, ty, _) = moves[k];
            string label = $"Move {k + 2} of {moves.Count + 1}";
            io.Report($"{label}…", null, null, null);
            var at = await io.MoveToAsync(tx, ty, alignZ: true, ct);
            if (at is null)
            {
                // A move past the stage's reach is skipped; the way back to the start must work.
                if (k == moves.Count - 1) return Fail("The stage did not move back to the start.");
                continue;
            }
            var f = await io.GrabAsync(ct);
            if (f is null) return Fail("No camera image.");
            // A prediction needs sightings in two directions (the first moves on an R-θ stage are all along R). With
            // one, the feature is also looked for as the fit says a turn shows it.
            var fit = Spans2D(seen, 0.05 * d) ? FitRobust(seen, beamX, beamY, rTheta, OutlierFloor(f0)).Fit : null;
            (double X, double Y)? expected = fit is null ? null : Predict(fit, beamX, beamY, at.Value.X, at.Value.Y);
            double turnNow = Turn(at.Value.X, at.Value.Y);
            double[]? map = fit is { Rotation: not 0 } && Math.Abs(turnNow) >= MinTurn ? ImageTurn(fit.MatrixPx, fit.Rotation * turnNow) : null;
            var found = await Task.Run(() => FindSpot(f, turnNow, map, expected?.X ?? pickX, expected?.Y ?? pickY,
                expected is null ? wide : 0.2 * Math.Max(f.Width, f.Height)), ct);
            io.Report($"{label}.", found?.Spot, found?.Box, expected);
            var p = found?.Spot ?? await io.AskForSpotAsync($"{label}: click the feature in the image.", ct);
            if (p is null) return Fail("Stopped.");
            seen.Add(new(at.Value.X, at.Value.Y, p.Value.X, p.Value.Y));

            // XY: the half +Y move gives Y's own scale; the later Y moves take the feature as far as X's do (at most
            // twice X's distance: an image that barely moved says the sighting is off, not that Y needs a far longer move).
            double went = Math.Abs(at.Value.Y - startY);
            if (!rTheta && k == 1 && went > 1e-6)
            {
                double vY = Math.Sqrt((p.Value.X - pickX) * (p.Value.X - pickX) + (p.Value.Y - pickY) * (p.Value.Y - pickY)) / went;
                var rest = XYMoves(Math.Clamp(travel / Math.Max(vY, 1e-9), 0.005, 2 * d));
                for (int i = 0; i < rest.Count; i++) moves[2 + i] = rest[i];
            }
        }

        var (result, dropped) = FitRobust(seen, beamX, beamY, rTheta, OutlierFloor(f0));
        if (result is null) return Fail("The moves could not be fit.");
        LogFit(seen, dropped, result, beamX, beamY, rTheta);
        double hard = Math.Max(6, 0.02 * Math.Min(f0.Width, f0.Height));
        if (result.ResidualPx > hard)
            return Fail($"The moves don't fit ({result.ResidualPx:0} px scatter). Try a more distinct feature; on paper, turn off Align Z.");
        io.Report("Calibrated.", null, null, Predict(result, beamX, beamY, startX, startY));
        return new(result, seen, null);
    }

    /// <summary>A sighting this far from the fit (pixels) may be dropped as a wrong match, when it is also far worse than the rest.</summary>
    private static double OutlierFloor(GrayFrame f) => Math.Max(3, 0.01 * Math.Min(f.Width, f.Height));

    /// <summary>
    /// The fit, with sightings that miss it by far more than the rest dropped one at a time (a wrong match on one move
    /// would otherwise bend the whole calibration): each must miss by more than <paramref name="floor"/> pixels and by
    /// three times the median miss. At least 6 sightings stay on an R-θ stage, 4 on an XY stage.
    /// </summary>
    private static (StageCameraFit? Fit, List<int> Dropped) FitRobust(IReadOnlyList<StageSighting> s, double bx, double by, bool rTheta, double floor)
    {
        var keep = Enumerable.Range(0, s.Count).ToList();
        var dropped = new List<int>();
        while (true)
        {
            var fit = Fit(keep.Select(i => s[i]).ToList(), bx, by, rTheta);
            if (fit is null) return (null, dropped);
            var miss = keep.Select(i => Miss(fit, s[i], bx, by)).ToArray();
            int worst = Array.IndexOf(miss, miss.Max());
            double median = miss.OrderBy(v => v).ElementAt(miss.Length / 2);
            if (keep.Count <= (rTheta ? 6 : 4) || miss[worst] <= Math.Max(floor, 3 * median)) return (fit, dropped);
            dropped.Add(keep[worst]);
            keep.RemoveAt(worst);
        }
    }

    private static double Miss(StageCameraFit fit, StageSighting o, double bx, double by)
    {
        var p = Predict(fit, bx, by, o.StageX, o.StageY);
        return Math.Sqrt((p.X - o.ImageX) * (p.X - o.ImageX) + (p.Y - o.ImageY) * (p.Y - o.ImageY));
    }

    /// <summary>Each sighting and its miss, and the fit, in the app's log: what to look at when a calibration is loose.</summary>
    private static void LogFit(IReadOnlyList<StageSighting> s, List<int> dropped, StageCameraFit fit, double bx, double by, bool rTheta)
    {
        var m = fit.MatrixPx;
        double plain = rTheta && (fit.OffsetX != 0 || fit.OffsetY != 0)
            ? Fit(s.Where((_, i) => !dropped.Contains(i)).ToList(), bx, by, rTheta, offset: false)?.ResidualPx ?? double.NaN : double.NaN;
        Services.AppLog.Info($"Camera calibration: M = [{m[0]:0.00}, {m[1]:0.00}; {m[2]:0.00}, {m[3]:0.00}] px/mm, turning sense {fit.Rotation}, " +
            $"offset ({fit.OffsetX:0.0}, {fit.OffsetY:0.0}) px, rms {fit.ResidualPx:0.00} px over {s.Count - dropped.Count} sightings" +
            (dropped.Count > 0 ? $" ({dropped.Count} dropped)" : "") + (double.IsNaN(plain) ? "" : $"; without the offset {plain:0.00} px"));
        for (int i = 0; i < s.Count; i++)
            Services.AppLog.Info($"  sighting {i}: stage ({s[i].StageX:0.000}, {s[i].StageY:0.000}) mm, spot ({s[i].ImageX:0.0}, {s[i].ImageY:0.0}) px, " +
                $"the fit misses it by {Miss(fit, s[i], bx, by):0.0} px{(dropped.Contains(i) ? " (dropped)" : "")}");
    }

    /// <summary>The image map M·R(t)·M⁻¹: how a small patch's picture changes when the chuck turns by t.</summary>
    private static double[] ImageTurn(double[] m, double t)
    {
        double c = Math.Cos(t), s = Math.Sin(t), det = m[0] * m[3] - m[1] * m[2];
        double r00 = m[0] * c + m[1] * s, r01 = -m[0] * s + m[1] * c, r10 = m[2] * c + m[3] * s, r11 = -m[2] * s + m[3] * c;   // M·R(t)
        return new[] { (r00 * m[3] - r01 * m[2]) / det, (-r00 * m[1] + r01 * m[0]) / det, (r10 * m[3] - r11 * m[2]) / det, (-r10 * m[1] + r11 * m[0]) / det };
    }

    /// <summary>
    /// How far the boxed feature may travel in the image and stay in view (pixels): a fifth of the image, or less
    /// when the box is nearer an edge than that. Every calibration move keeps the feature within it.
    /// </summary>
    private static double Travel(GrayFrame f, FeatureBox box)
    {
        double room = Math.Min(Math.Min(box.X - box.Width / 2, f.Width - box.X - box.Width / 2),
                               Math.Min(box.Y - box.Height / 2, f.Height - box.Y - box.Height / 2)) - EdgeMargin;
        return Math.Min(0.2 * Math.Min(f.Width, f.Height), room);
    }

    /// <summary>True when the stage positions spread at least <paramref name="min"/> mm across their narrowest direction.</summary>
    private static bool Spans2D(IReadOnlyList<StageSighting> s, double min)
    {
        if (s.Count < 3) return false;
        double mx = s.Average(o => o.StageX), my = s.Average(o => o.StageY);
        double sxx = s.Average(o => (o.StageX - mx) * (o.StageX - mx)), syy = s.Average(o => (o.StageY - my) * (o.StageY - my));
        double sxy = s.Average(o => (o.StageX - mx) * (o.StageY - my));
        double narrow = 0.5 * (sxx + syy) - Math.Sqrt(0.25 * (sxx - syy) * (sxx - syy) + sxy * sxy);   // smaller eigenvalue
        return narrow >= min * min / 4;
    }

    /// <summary>Where the fit puts the feature with (px, py) under the beam (pixels).</summary>
    public static (double X, double Y) Predict(StageCameraFit fit, double beamX, double beamY, double px, double py)
    {
        var m = fit.MatrixPx;
        double phi = CameraCalibration.Phi(fit.Rotation, px, py), c = Math.Cos(phi), s = Math.Sin(phi);
        double dx = fit.FeatureX - px, dy = fit.FeatureY - py;
        double lx = c * dx - s * dy, ly = s * dx + c * dy;
        return (beamX + fit.OffsetX + m[0] * lx + m[1] * ly, beamY + fit.OffsetY + m[2] * lx + m[3] * ly);
    }

    /// <summary>
    /// Fits M (pixels per mm) and the feature's stage position to the sightings; an R-θ stage tries both turning
    /// senses and keeps the better, and (with <paramref name="offset"/>) fits where the stage's own point under the
    /// beam appears. Null when the sightings don't span two directions.
    /// </summary>
    public static StageCameraFit? Fit(IReadOnlyList<StageSighting> s, double beamX, double beamY, bool rTheta, bool offset = true)
    {
        if (s.Count < 3) return null;
        if (!rTheta) return FitTurning(s, beamX, beamY, 0, false);
        var plain = Better(FitTurning(s, beamX, beamY, +1, false), FitTurning(s, beamX, beamY, -1, false));
        if (!offset || plain is null || s.Count < 6) return plain;
        // The offset only when the misses clearly need it. On a short arc of chuck turn the turning center is barely
        // fixed, so a free offset also soaks up lens distortion and bends M; a beam really off R's line leaves misses
        // that grow with the turns, which it removes.
        // Kept only when the offset stands well clear of its own uncertainty (25 = 5 standard deviations, in two
        // dimensions) and takes the misses down clearly.
        var shifted = Better(FitTurning(s, beamX, beamY, +1, true), FitTurning(s, beamX, beamY, -1, true));
        return shifted is { OffsetSignificance: >= 25 } && 1.5 * shifted.ResidualPx + 0.3 < plain.ResidualPx ? shifted : plain;

        static StageCameraFit? Better(StageCameraFit? a, StageCameraFit? b) =>
            a is null ? b : b is null ? a : a.ResidualPx <= b.ResidualPx ? a : b;
    }

    private static StageCameraFit? FitTurning(IReadOnlyList<StageSighting> s, double bx, double by, int rotation, bool offset)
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

        // R-θ: the beam's offset from where the stage puts its own point, refined with M and F (Gauss-Newton). It
        // shows only as the turns go on (a fixed image offset, while the feature's term turns), so a weak pull toward
        // none (an offset of 1 mm costs as much as 1 pixel² of misses) keeps it there when the turns can't tell.
        double offX = 0, offY = 0, significance = 0;
        if (rotation != 0 && offset && n >= 6)
        {
            double ppm = Math.Sqrt(Math.Abs(M[0] * M[3] - M[1] * M[2]));
            double pull = 1 / Math.Max(ppm * ppm, 1e-6);
            var p = new[] { M[0], M[1], M[2], M[3], fx, fy, 0.0, 0.0 };
            // Gauss-Newton's normal equations at p, and the misses' sum of squares.
            (double[,] JtJ, double[] JtR, double Ss) Normal()
            {
                var jtj = new double[8, 8];
                var jtr = new double[8];
                double ss = 0;
                for (int k = 0; k < n; k++)
                {
                    double c = Math.Cos(rot[k]), sn = Math.Sin(rot[k]);
                    double dx = p[4] - s[k].StageX, dy = p[5] - s[k].StageY;
                    double vx = c * dx - sn * dy, vy = sn * dx + c * dy;
                    double eu = s[k].ImageX - bx - (p[6] + p[0] * vx + p[1] * vy);
                    double ev = s[k].ImageY - by - (p[7] + p[2] * vx + p[3] * vy);
                    ss += eu * eu + ev * ev;
                    double[] ju = { vx, vy, 0, 0, p[0] * c + p[1] * sn, -p[0] * sn + p[1] * c, 1, 0 };
                    double[] jv = { 0, 0, vx, vy, p[2] * c + p[3] * sn, -p[2] * sn + p[3] * c, 0, 1 };
                    for (int i = 0; i < 8; i++)
                    {
                        jtr[i] += ju[i] * eu + jv[i] * ev;
                        for (int j = 0; j < 8; j++) jtj[i, j] += ju[i] * ju[j] + jv[i] * jv[j];
                    }
                }
                return (jtj, jtr, ss);
            }
            for (int it = 0; it < 50; it++)
            {
                var (jtj, jtr, _) = Normal();
                jtj[6, 6] += pull; jtj[7, 7] += pull;
                jtr[6] -= pull * p[6]; jtr[7] -= pull * p[7];
                if (Solve(jtj, jtr) is not { } step) break;
                double size = 0;
                for (int i = 0; i < 8; i++) { p[i] += step[i]; size += step[i] * step[i]; }
                if (size < 1e-18) break;
            }
            M = new[] { p[0], p[1], p[2], p[3] };
            fx = p[4]; fy = p[5]; offX = p[6]; offY = p[7];

            // How clearly the sightings show the offset: its distance from none in units of its own uncertainty
            // (squared, from the fit's covariance; the misses' scatter sets the scale).
            var (a8, _, ssEnd) = Normal();
            double var = ssEnd / Math.Max(1, 2 * n - 8);
            var e6 = new double[8]; e6[6] = 1;
            var e7 = new double[8]; e7[7] = 1;
            if (Solve(a8, e6) is { } c6 && Solve(a8, e7) is { } c7)
            {
                double c00 = var * c6[6], c01 = var * c7[6], c11 = var * c7[7], cd = c00 * c11 - c01 * c01;
                if (cd > 1e-18)
                    significance = (c11 * offX * offX - 2 * c01 * offX * offY + c00 * offY * offY) / cd;
            }
        }

        var fit = new StageCameraFit(M, rotation, 0, fx, fy, offX, offY, significance);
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
        cal.OffsetU = fit.OffsetX == 0 ? null : fit.OffsetX / width;
        cal.OffsetV = fit.OffsetY == 0 ? null : fit.OffsetY / height;
        cal.ResidualPx = fit.ResidualPx;
        cal.PixelsPerMm = Math.Sqrt(Math.Abs(m[0] * m[3] - m[1] * m[2]));
        cal.StageCalibrated = DateTime.Now;
        cal.FeatureX = fit.FeatureX;
        cal.FeatureY = fit.FeatureY;
    }
}
