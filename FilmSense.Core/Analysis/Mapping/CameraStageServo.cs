#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Analysis.Mapping;

/// <summary>How a click-to-move ended.</summary>
/// <param name="Stage">Where the stage ended (mm).</param>
/// <param name="Corrections">Correction moves made after the first move.</param>
/// <param name="ErrorPx">How far the clicked spot is from the beam mark at the end (pixels); NaN when it couldn't be seen.</param>
/// <param name="Note">Why the spot couldn't be checked or brought on, or null when it is on the beam.</param>
public sealed record ServoOutcome((double X, double Y) Stage, int Corrections, double ErrorPx, string? Note);

/// <summary>
/// Click-to-move with feedback. The calibration moves the clicked spot to the beam (with a Z align), then the camera
/// checks: what was under the click is found again near the beam mark, and any offset left becomes a small
/// correction move through the same calibration. The corrections absorb what the calibration's straight-line model
/// misses (lens distortion, a warped or tilted sample, a chuck-center offset).
/// <para>
/// The calibration is good, so the spot can only be a little off: each check looks only where it can be, a window
/// around the beam mark sized from the move just made (a share of its length, the calibration's own scatter, the
/// stage's repeatability). Nothing farther away, such as glare, a reflection or a copy of a pattern, can be taken
/// for it. A specular sample is hard because most of what the camera sees there is light fixed to the camera, so
/// the match runs on detail with that light taken out (<see cref="DetailFrame"/>). A match is trusted only when it
/// scores well, stands out from everything near it and from look-alikes around the click, lies inside the window,
/// and wasn't there before the move. Each correction must bring the spot closer; one that can't be confirmed, or
/// doesn't help, is undone. So the stage ends where the spot was confirmed nearest the beam, or where the
/// calibration alone put it.
/// </para>
/// </summary>
public static class CameraStageServo
{
    /// <summary>Correction moves at most.</summary>
    public const int MaxCorrections = 3;

    // How far off the spot can be after a move (pixels of the working frame).
    private const double ModelShare = 0.08;        // lens distortion and the straight-line model: a share of the distance moved
    private const double CorrectionShare = 0.25;   // a correction can miss by this share of itself
    private const double NoisePx = 2;              // matching and settling
    private const double RepeatMm = 0.02;          // the stage's repeatability, backlash included
    private const double AxisOffsetMm = 0.05;      // R-θ: the beam off the chuck's axis, per radian the chuck turns
    private const double MaxWindowShare = 0.2;     // never look past a fifth of the short side
    private const double ReadbackMm = 0.05;        // a stage that reports itself farther than this from where it was sent didn't go there
    private const double BeforeLimit = 0.6;        // the match scored this well at the same place before the move: mostly camera-fixed

    // Which matches are trusted.
    private const double MinScore = 0.5;           // the least a match scores; raised to the look-alikes' best + Margin
    private const double Margin = 0.15;            // over the runner-up, over look-alikes by the click, over what was there before the move
    // A few pixels off the peak, the score must drop by this share of what the match misses (1 − score): the
    // mismatch of a faint or smooth spot can drag a broad peak by pixels, but not a sharp one.
    private const double SharpShare = 0.3, MinSharpDrop = 0.02;
    private const double LookAlikeLimit = 0.8;     // a look-alike by the click this good: the camera can't tell them apart
    private const double FaintContrast = 2.5;      // gray levels of detail under the click: a failed check then says "nothing distinct"
    private const double NoContrast = 0.5;         // nothing at all (inside glare): not tried
    private const int MinHalf = 8;                 // the smallest patch (half side, working pixels) worth matching, and at least half the usual

    /// <param name="io">Moves (a Z align after the first move only) and grabs frames.</param>
    /// <param name="stageX">Where the stage is now (mm).</param>
    /// <param name="u">The click, as fractions of the image width and height.</param>
    /// <returns>Null when the stage did not move.</returns>
    public static async Task<ServoOutcome?> CenterAsync(ICameraStageMover io, CameraCalibration cal, double stageX, double stageY,
        double u, double v, CancellationToken ct)
    {
        var f0 = await io.GrabAsync(ct);
        var (tx, ty) = cal.SampleAt(stageX, stageY, u, v);
        var s = f0 is null ? null : new Session(f0, cal, stageX, stageY, tx, ty, u, v);
        // While the stage moves: how well the clicked spot matches its surroundings, which sets the bar for a match.
        var lookAlike = s is { Why: null } ? Task.Run(s.LookAlike, ct) : null;

        var at = await io.MoveToAsync(tx, ty, alignZ: true, ct);   // the only Z align: the corrections are tiny
        if (at is null) return null;
        if (Far(at.Value, tx, ty))
            return Unchecked(at.Value, $"Not checked: the stage reports ({at.Value.X:0.000}, {at.Value.Y:0.000}) mm, not ({tx:0.000}, {ty:0.000}).");
        if (s is null) return Unchecked(at.Value, "Not checked: no camera image.");
        if (s.Why is { } why) return Unchecked(at.Value, why);
        double self = await lookAlike!;
        if (self > LookAlikeLimit)
            return Unchecked(at.Value, "Not checked: the spot looks like its surroundings.");
        // A smooth or faint spot has look-alikes that score well by chance; its match must beat them.
        double bar = Math.Max(MinScore, self + Margin);

        var best = at.Value;                // where the spot was confirmed nearest the beam...
        int bestN = 0;                      // ...with this many corrections in effect
        double bestErr = double.NaN, prev = double.PositiveInfinity, r = s.R0;
        int n = 0;
        for (int k = 0; ; k++)
        {
            var f = await io.GrabAsync(ct) ?? await io.GrabAsync(ct);   // a missed frame gets one more try
            var c = f is null ? Check.Fail("no camera image") : s.Look(f, at.Value, r, bar, k);
            if (c.Why is { } fail)
            {
                if (k == 0) return Unchecked(at.Value, $"Not confirmed: {fail}.");
                return await BackAsync($"Correction undone: {fail}.");
            }
            double e = c.Err;
            // A correction must bring the spot closer. (Its window already asks that the spot moved by what was
            // commanded, give or take the stage's repeatability, so a match that stays put isn't followed.)
            if (k > 0 && e >= prev) return await BackAsync("Correction undone: it didn't help.");
            best = at.Value;
            bestN = n;
            bestErr = e;
            if (e <= s.Tol) return new ServoOutcome(at.Value, n, e * s.Bin, null);
            if (n == MaxCorrections) return new ServoOutcome(at.Value, n, e * s.Bin, $"{e * s.Bin:0.0} px from the beam after {n} corrections.");

            // The spot is at (c.U, c.V) now: bring that under the beam, without a Z align (it moves a fraction of a mm).
            var (nx, ny) = cal.SampleAt(at.Value.X, at.Value.Y, c.U, c.V);
            var next = await io.MoveToAsync(nx, ny, alignZ: false, ct);
            if (next is null) return await BackAsync("Correction undone: the move failed.");
            if (Far(next.Value, nx, ny)) { at = next; return await BackAsync("Correction undone: the stage isn't where it was sent."); }
            // Where this correction can have put the spot: a share of the move, the stage's repeatability (with the
            // matching's own scatter), the chuck's turn. Content fixed to the camera, which didn't move, falls outside.
            r = Math.Min(r, CorrectionShare * e + s.Slack + s.TurnPx(at.Value, next.Value));
            prev = e;
            at = next;
            n++;
        }

        // Undo: back to where the spot was last confirmed (a move gets one more try). If that is where the calibration
        // put it, the first match is in doubt too (its correction didn't hold up), so no error is claimed there.
        async Task<ServoOutcome> BackAsync(string why)
        {
            var back = await io.MoveToAsync(best.X, best.Y, alignZ: false, ct) ?? await io.MoveToAsync(best.X, best.Y, alignZ: false, ct);
            if (back is null) return new ServoOutcome(at!.Value, n, double.NaN, $"{why} The move back failed.");
            if (bestN == 0) return new ServoOutcome(back.Value, 0, double.NaN, why);
            return new ServoOutcome(back.Value, bestN, bestErr * s!.Bin,
                $"{why} About {bestErr * s!.Bin:0.0} px from the beam.");
        }
    }

    private static ServoOutcome Unchecked((double X, double Y) at, string why) => new(at, 0, double.NaN, why);

    private static bool Far((double X, double Y) at, double x, double y) =>
        (at.X - x) * (at.X - x) + (at.Y - y) * (at.Y - y) > ReadbackMm * ReadbackMm;

    private readonly record struct Check(string? Why, double Err, double U, double V)
    {
        public static Check Fail(string why) => new(why, double.NaN, double.NaN, double.NaN);
    }

    /// <summary>One click: the frame before the move and what follows from it (working pixels throughout).</summary>
    private sealed class Session
    {
        private readonly CameraCalibration _cal;
        private readonly DetailFrame _d0;
        private readonly DetailTemplate? _tpl0;
        private readonly int _box, _half, _sep, _camW, _camH;
        private readonly double _cx, _cy, _bx, _by, _phi0, _ppm, _near;
        private readonly double[] _m;   // the calibration's M, working pixels per mm

        public Session(GrayFrame f0, CameraCalibration cal, double sx, double sy, double tx, double ty, double u, double v)
        {
            _cal = cal;
            _camW = f0.Width;
            _camH = f0.Height;
            Bin = DetailFrame.BinFor(f0.Width, f0.Height);
            int w = f0.Width / Bin, h = f0.Height / Bin, suggested = TemplateMatcher.SuggestedHalfSize(w, h);
            _box = Math.Max(9, suggested | 1);   // about half the patch: smooth light goes, marks stay
            _d0 = DetailFrame.From(f0, Bin, _box);
            (_cx, _cy) = ToWork(u * f0.Width, v * f0.Height);
            (_bx, _by) = ToWork(cal.BeamU!.Value * f0.Width, cal.BeamV!.Value * f0.Height);
            var m = cal.Matrix!;
            _m = new[] { m[0] * f0.Width / Bin, m[1] * f0.Width / Bin, m[2] * f0.Height / Bin, m[3] * f0.Height / Bin };
            _ppm = Math.Sqrt(Math.Abs(_m[0] * _m[3] - _m[1] * _m[2]));
            _phi0 = CameraCalibration.Phi(cal.Rotation, sx, sy);
            Tol = Math.Max(1, 0.003 * Math.Min(f0.Width, f0.Height)) / Bin;
            _near = Math.Max(3, 3 * Tol);
            Beta = NoisePx + _ppm * RepeatMm;
            Slack = 0.5 + Math.Max(1, _ppm * RepeatMm);
            double dist = Math.Sqrt((_cx - _bx) * (_cx - _bx) + (_cy - _by) * (_cy - _by));
            R0 = Math.Min(MaxWindowShare * Math.Min(w, h),
                ModelShare * dist + 3 * (cal.ResidualPx ?? 1) / Bin + Beta + TurnPx((sx, sy), (tx, ty)));

            // The patch under the click, smaller near the image's edge (whose band of half a box shows no detail).
            _half = (int)Math.Min(suggested, Math.Floor(Math.Min(Math.Min(_cx, w - 1 - _cx), Math.Min(_cy, h - 1 - _cy))) - _box / 2);
            _sep = Math.Max(3, _half / 2);
            if (_half < Math.Max(MinHalf, suggested / 2)) { Why = "Not checked: too near the image edge."; return; }
            _tpl0 = DetailTemplate.Cut(_d0, _cx, _cy, _half, null);
            // A faint patch is still tried: a match must clear the same bar, which noise never does.
            if (!_tpl0.Usable) Why = "Not checked: glare under the click.";
            else if (_tpl0.Rms < NoContrast) Why = "Not checked: nothing distinct under the click.";
            // So close to the beam mark, what moved with the stage and what stayed put can't be told apart.
            else if (dist < _sep + 3) Why = "Not checked: too close to the beam.";
        }

        /// <summary>Why the move can't be checked, or null.</summary>
        public string? Why { get; }

        public int Bin { get; }

        /// <summary>On the beam within this (working pixels).</summary>
        public double Tol { get; }

        /// <summary>What any move misses by: matching, settling and the stage's repeatability (working pixels).</summary>
        public double Beta { get; }

        /// <summary>What a small correction misses by: the stage's repeatability and the matching's scatter (working pixels).</summary>
        public double Slack { get; }

        /// <summary>The first check's window (working pixels).</summary>
        public double R0 { get; }

        /// <summary>R-θ: how far the image can be off for the chuck's turn between two stage positions (working pixels).</summary>
        public double TurnPx((double X, double Y) a, (double X, double Y) b) =>
            _ppm * AxisOffsetMm * Math.Abs(Wrap(CameraCalibration.Phi(_cal.Rotation, b.X, b.Y) - CameraCalibration.Phi(_cal.Rotation, a.X, a.Y)));

        /// <summary>The best look-alike of the clicked spot around it, as far out as the spot's error could carry a copy into the window.</summary>
        public double LookAlike() => DetailMatcher.BestAround(_d0, _tpl0!, _cx, _cy, _sep, 2 * R0 + _sep);

        /// <summary>Finds the clicked spot near the beam mark in a frame taken with the stage at <paramref name="at"/>.</summary>
        public Check Look(GrayFrame f, (double X, double Y) at, double r, double bar, int k)
        {
            if (f.Width != _camW || f.Height != _camH) return Check.Fail("the camera image changed size");
            var d = DetailFrame.From(f, Bin, _box);
            // On an R-θ stage the chuck has turned since the click: the patch as the calibration says it looks now.
            double turn = Wrap(CameraCalibration.Phi(_cal.Rotation, at.X, at.Y) - _phi0);
            var t = Math.Abs(turn) < 1e-6 ? _tpl0! : DetailTemplate.Cut(_d0, _cx, _cy, _half, InverseImageTurn(turn));
            int reach = Math.Max(Math.Max((int)Math.Ceiling(r) + 2, _sep + 1), (int)Math.Ceiling(_near) + 1);
            if (DetailMatcher.Best(d, t, _bx, _by, reach, _sep, _near) is not { } p)
                return Check.Fail("glare, darkness or the image edge at the beam");
            double e = Math.Sqrt((p.X - _bx) * (p.X - _bx) + (p.Y - _by) * (p.Y - _by));
            double before = DetailMatcher.BestAround(_d0, t, p.X, p.Y, 0, 2);   // the same place before the move
            AppLog.Info($"Click-to-move check {k}: window {r * Bin:0.0} px, score {p.Score:0.00} (bar {bar:0.00}, {_near * Bin:0} px off {p.Near:0.00}, runner-up {p.Second:0.00}, before the move {before:0.00}), {e * Bin:0.0} px from the beam");
            if (p.Score < bar)
                return Check.Fail(k == 0 && _tpl0!.Rms < FaintContrast ? "nothing distinct under the click"
                    : "spot not found near the beam");
            // A test that couldn't be made (glare or the edge where it would look) doesn't pass.
            if (p.Second < -0.5 || p.Near < -0.5 || before < -0.5)
                return Check.Fail("glare or the image edge next to the match");
            if (p.Score - p.Second < Margin) return Check.Fail("spot looks like its surroundings");
            if (p.Score - p.Near < Math.Max(MinSharpDrop, SharpShare * (1 - p.Score)))
                return Check.Fail("spot too smooth or faint to place");
            if (e > r) return Check.Fail("spot farther off than the calibration allows (recalibrate?)");
            // What matched was largely there before the move, at the same place: content fixed to the camera.
            if (before >= BeforeLimit || p.Score - before < Margin)
                return Check.Fail("what matched didn't move with the stage (a reflection?)");
            return new Check(null, e, (p.X * Bin + (Bin - 1) / 2.0) / _camW, (p.Y * Bin + (Bin - 1) / 2.0) / _camH);
        }

        private (double X, double Y) ToWork(double x, double y) => ((x - (Bin - 1) / 2.0) / Bin, (y - (Bin - 1) / 2.0) / Bin);

        /// <summary>
        /// A⁻¹ for the image map A = M·R(turn)·M⁻¹: a small patch of the sample appears at M·R(φ), so between the
        /// click and now it changes by M·R(φ − φ0)·M⁻¹. Its sense comes from the calibration (Rotation and M), and it
        /// holds for a camera that looks at an angle (M not a pure scale).
        /// </summary>
        private double[] InverseImageTurn(double turn)
        {
            double a = _m[0], b = _m[1], c = _m[2], d = _m[3], det = a * d - b * c;
            double co = Math.Cos(-turn), si = Math.Sin(-turn);
            double p00 = a * co + b * si, p01 = -a * si + b * co, p10 = c * co + d * si, p11 = -c * si + d * co;   // M·R(−turn)
            return new[] { (p00 * d - p01 * c) / det, (-p00 * b + p01 * a) / det, (p10 * d - p11 * c) / det, (-p10 * b + p11 * a) / det };
        }
    }

    private static double Wrap(double t)
    {
        while (t > Math.PI) t -= 2 * Math.PI;
        while (t <= -Math.PI) t += 2 * Math.PI;
        return t;
    }
}
