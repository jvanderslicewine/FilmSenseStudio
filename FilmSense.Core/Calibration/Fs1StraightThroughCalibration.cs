#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.SystemModel;

namespace FilmSenseStudio.Calibration;

/// <summary>
/// An FS-1's standard straight-through calibration as its cal folder stores it (firmware FS-1.cpp): the instrument matrix
/// and the source (PSG) model from STcal.txt (saveCal), the source/detector rotations and polarizer offset from
/// OScal.txt (saveOSCal), the waveplate parameters from the fit record that produced that calibration (fitsave:
/// "Cal Fit S-T.txt", or "Cal Fit System.txt" after a System Calibration), and the raw, un-normalized calibration data
/// from STcaldat.txt (FitSTCal). Only the "new" source calibration (Gen3 and later) is read.
/// </summary>
public sealed class Fs1StraightThroughCalibration
{
    public const int Sets = 5;          // waveplate knob at holder positions A, B, C, D, then removed
    public const int AirSet = 4;

    public int Leds { get; private init; }
    public int Positions { get; private init; }

    /// <summary>Per LED, the instrument matrix row-major (d_i = Σ_k F[i,k]·S_k, detector i, Stokes k) and its inverse.</summary>
    public double[][] Fcal { get; private init; } = Array.Empty<double[]>();
    public double[][] Calinv { get; private init; } = Array.Empty<double[]>();

    /// <summary>The calibrated polarizer azimuth of each position (fpol[0][j], degrees), and per LED its offset fpol[m][0]
    /// (m &gt; 0; zero in the new source calibration).</summary>
    public double[] PolarizerAzimuth { get; private init; } = Array.Empty<double>();
    public double[] LedAzimuthOffset { get; private init; } = Array.Empty<double>();

    /// <summary>Per LED, the source non-idealities fsrc1[m][0..3] and fsrc3[m][0..3].</summary>
    public double[][] Fsrc1 { get; private init; } = Array.Empty<double[]>();
    public double[][] Fsrc3 { get; private init; } = Array.Empty<double[]>();

    /// <summary>OScal.txt's source rotation and polarizer offset (degrees; the measurement-time values), and the detector
    /// rotation of the fit that produced the calibration (its "DetRot"; 0 for a straight-through-only fit), which the
    /// calibration data's model uses.</summary>
    public double SourceRotation { get; private init; }
    public double DetectorRotation { get; private init; }
    public double PolOffset { get; private init; }

    /// <summary>The calibration waveplate ("knob"): retardance per LED (fret), holder azimuths A–D (fretaz), the per-LED
    /// axis offset (faz, [0] = 0) and rotary power (frotp), all degrees.</summary>
    public double[] Retardance { get; private init; } = Array.Empty<double>();
    public double[] HolderAzimuth { get; private init; } = Array.Empty<double>();
    public double[] AxisOffset { get; private init; } = Array.Empty<double>();
    public double[] RotaryPower { get; private init; } = Array.Empty<double>();

    /// <summary>Per LED and detector channel, the straight-through-to-off-sample gain (chGain; 1 unless a System Calibration fit it).</summary>
    public double[][] ChannelGain { get; private init; } = Array.Empty<double[]>();

    /// <summary>The raw calibration intensities [set][position][led][detector], and the run's average AlignX/AlignY.</summary>
    public double[,,,] Raw { get; private init; } = new double[0, 0, 0, 0];
    public double AlignX { get; private init; }
    public double AlignY { get; private init; }

    /// <summary>The fit record the waveplate parameters came from, and its Fit Diff.</summary>
    public string FitRecord { get; private init; } = "";
    public double FitDiff { get; private init; }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly System.Text.RegularExpressions.Regex MatrixKey = new(@"^mm([0-3])([0-3])-(\d+)$");

    /// <summary>Reads the calibration from the cal folder's files (<paramref name="readFile"/> gives a file's text by name,
    /// or null). Throws <see cref="FormatException"/> with the reason when the files don't make one calibration.</summary>
    public static Fs1StraightThroughCalibration Parse(Func<string, string?> readFile, int leds = 8, int positions = 8, int gen2 = 4)
    {
        string Need(string name) => readFile(name) ?? throw new FormatException($"{name} is missing from the cal folder.");

        // STcal.txt: per LED 16 matrix elements; per LED 4 rows of (fpol, fsrc1, fsrc3); then fpol[0][4..NP-1].
        var st = Numbers(Need("STcal.txt"));
        int needSt = leds * 16 + leds * 12 + Math.Max(0, positions - 4);
        if (st.Count < needSt) throw new FormatException($"STcal.txt has {st.Count} values; {needSt} expected.");
        int p = 0;
        var fcal = new double[leds][];
        var calinv = new double[leds][];
        for (int m = 0; m < leds; m++)
        {
            fcal[m] = st.GetRange(p, 16).ToArray();
            p += 16;
            calinv[m] = Matrix4.Invert(fcal[m]) ?? throw new FormatException($"LED {m + 1}'s instrument matrix is singular.");
        }
        var fpol = new double[leds][];
        var fsrc1 = new double[leds][];
        var fsrc3 = new double[leds][];
        for (int m = 0; m < leds; m++)
        {
            fpol[m] = new double[4];
            fsrc1[m] = new double[4];
            fsrc3[m] = new double[4];
            for (int j = 0; j < 4; j++)
            {
                fpol[m][j] = st[p++];
                fsrc1[m][j] = st[p++];
                fsrc3[m][j] = st[p++];
            }
        }
        if (leds < 2 || fpol[1][1] <= 990)
            throw new FormatException("This calibration uses the old source calibration (per-wavelength polarizer azimuths), which isn't read.");
        var az = new double[positions];
        for (int j = 0; j < positions; j++) az[j] = j < 4 ? fpol[0][j] : st[p++];
        var ledOffset = new double[leds];
        for (int m = 1; m < leds; m++) ledOffset[m] = fpol[m][0];

        // OScal.txt: fsrcrot, fdetrot, CalAngle, AlignXcal, AlignYcal, PolOffset, ...
        var os = Numbers(Need("OScal.txt"));
        if (os.Count < 6) throw new FormatException("OScal.txt is too short.");

        // STcaldat.txt: AlignXst AlignYst, then [set][position][led] rows of 4 raw intensities.
        var dat = Numbers(Need("STcaldat.txt"));
        int needDat = 2 + Sets * positions * leds * 4;
        if (dat.Count < needDat) throw new FormatException($"STcaldat.txt has {dat.Count} values; {needDat} expected.");
        var raw = new double[Sets, positions, leds, 4];
        int q = 2;
        for (int s = 0; s < Sets; s++)
            for (int j = 0; j < positions; j++)
                for (int m = 0; m < leds; m++)
                    for (int i = 0; i < 4; i++) raw[s, j, m, i] = dat[q++];

        // The fit record whose instrument matrix and azimuths are STcal.txt's, and whose own Fit Diff these data reproduce
        // (every calibration attempt rewrites STcaldat.txt and the records; only a successful one saves the calibration).
        string why = "Neither Cal Fit S-T.txt nor Cal Fit System.txt is the fit that produced STcal.txt's instrument matrix.";
        foreach (var name in new[] { "Cal Fit S-T.txt", "Cal Fit System.txt" })
        {
            var text = readFile(name);
            if (text == null) continue;
            var e = FitEntries(text);
            if (!MatchesMatrix(e, fcal, leds)) continue;
            double[] Take(string key, int count, string what)
            {
                var v = e.Where(x => x.Key == key).Select(x => x.Value).ToArray();
                if (v.Length != count) throw new FormatException($"{name}: {v.Length} {what} values; {count} expected.");
                return v;
            }
            var fpol2 = Take("fpol2's", positions - 1, "polarizer azimuth");
            if (Enumerable.Range(0, positions - 1).Any(j => !(Math.Abs(fpol2[j] - az[j]) <= 2e-6)))
            {
                why = $"{name}'s polarizer azimuths aren't STcal.txt's.";
                continue;
            }
            var fret = Take("fret's", leds, "waveplate retardance");
            var fretaz = Take("fretaz's", 4, "waveplate holder azimuth");
            var fazRest = Take("faz's", leds - 1, "waveplate axis offset");
            var faz = new double[leds];
            Array.Copy(fazRest, 0, faz, 1, leds - 1);
            // The fit's detector rotation: fitted only by a System Calibration ("DetRot"); a straight-through-only fit has none.
            double detRot = e.Where(x => x.Key == "DetRot").Select(x => x.Value).DefaultIfEmpty(0).First();
            var frotpAll = e.Where(x => x.Key == "frotp's").Select(x => x.Value).ToArray();
            var frotp = frotpAll.Length == leds ? frotpAll : new double[leds];   // the auto-compensation fit has none
            var gain = new double[leds][];
            var chg = e.Where(x => x.Key == "chGain's").Select(x => x.Value).ToArray();
            for (int m = 0; m < leds; m++)
            {
                gain[m] = new double[] { 1, 1, 1, 1 };
                if (chg.Length == 3 * leds)
                    for (int i = 1; i < 4; i++) gain[m][i] = chg[3 * m + i - 1];
            }
            var fd = e.Where(x => x.Key == "Fit Diff").Select(x => x.Value).ToArray();
            if (fd.Length == 0 || !(fd[0] >= 0)) { why = $"{name} has no Fit Diff."; continue; }

            var cal = new Fs1StraightThroughCalibration
            {
                Leds = leds, Positions = positions, Gen2 = gen2, Fcal = fcal, Calinv = calinv,
                PolarizerAzimuth = az, LedAzimuthOffset = ledOffset, Fsrc1 = fsrc1, Fsrc3 = fsrc3,
                SourceRotation = os[0], DetectorRotation = detRot, PolOffset = os[5],
                Retardance = fret, HolderAzimuth = fretaz, AxisOffset = faz, RotaryPower = frotp, ChannelGain = gain,
                Raw = raw, AlignX = dat[0], AlignY = dat[1], FitRecord = name, FitDiff = fd[0],
            };
            bool systemFit = name == "Cal Fit System.txt";
            double res = cal.RecordResidual(systemFit);
            bool same = systemFit ? res <= fd[0] + 2e-6 : Math.Abs(res - fd[0]) <= 2e-6;   // false for NaN too
            if (same) return cal;
            why = $"STcaldat.txt is not the data of {name} (Fit Diff {fd[0]:0.000000} there, {res:0.000000} on these data).";
        }
        throw new FormatException(why);
    }

    /// <summary>The GEN2 of the instrument (the standard fit's set weights depend on it).</summary>
    public int Gen2 { get; private init; } = 4;

    /// <summary>The fit record's own Fit Diff, recomputed from the raw data exactly as FitSTCal and fit() form it (both
    /// measured and modelled acquisitions divided by their 4-detector mean, an overloaded mean left as 1; weights 0.9/1.8
    /// for Gen4, 1/2 before, 0 for overloaded values; sqrt(Σ (weighted difference)² / ndat), ndat = 5·NP·NW·4 for a
    /// straight-through fit and 6·NP·NW·4 for a System Calibration fit).</summary>
    public double RecordResidual(bool systemFit)
    {
        double sum = 0;
        for (int s = 0; s < Sets; s++)
            for (int j = 0; j < Positions; j++)
                for (int m = 0; m < Leds; m++)
                {
                    var v = Intensities(m, AtDetector(m, s, SourceState(m, j, 0, applySourceRotation: false)));
                    var I = RawAt(s, j, m);
                    double av = I.Average(), avm = v.Average();
                    if (av < -1) av = 1;
                    double w = Gen2 >= 4 ? (s < AirSet ? .9 : 1.8) : (s < AirSet ? 1.0 : 2.0);
                    for (int i = 0; i < 4; i++)
                    {
                        if (I[i] < -1) continue;
                        double d = (I[i] / av - v[i] / avm) * w;
                        sum += d * d;
                    }
                }
        int ndat = (systemFit ? 6 : 5) * Positions * Leds * 4;
        return Math.Sqrt(sum / ndat);
    }

    /// <summary>The source polarizer's Stokes vector (S0 = 1) at position <paramref name="j"/> for LED <paramref name="m"/>, as
    /// the calibration models it (CalcST / calcNCS, new source calibration). <paramref name="polOffset"/> is added to the azimuth
    /// (calcNCS adds PolOffset at +45 or PolOffset2 at −45 only in ordinary measurements; Mueller runs, calcStokes from 9.13,
    /// home with iPolOffset 0 and add none, as the calibration data were taken), and the source rotation is applied as calcNCS
    /// applies it (zero in a straight-through calibration).</summary>
    public double[] SourceState(int m, int j, double polOffset = 0, bool applySourceRotation = true)
    {
        double pol = PolarizerAzimuth[j] + polOffset + (m > 0 ? LedAzimuthOffset[m] : 0);
        double t = 2 * pol * Math.PI / 180;
        double c2 = Math.Cos(t), s2 = Math.Sin(t), c4 = Math.Cos(2 * t), s4 = Math.Sin(2 * t);
        double s3 = Fsrc3[m][0] + Fsrc3[m][1] * c2 + Fsrc3[m][2] * s2;
        double s1 = c2 * (1 - Fsrc1[m][0]) - Fsrc1[m][1] * c4 - Fsrc1[m][2] * s4;
        double sv2 = s2 * (1 - Fsrc1[m][0]) + Fsrc1[m][1] * s4 - Fsrc1[m][2] * c4;
        if (applySourceRotation && SourceRotation != 0)
        {
            double r = 2 * SourceRotation * Math.PI / 180, cR = Math.Cos(r), sR = Math.Sin(r);
            (s1, sv2) = (s1 * cR - sv2 * sR, sv2 * cR + s1 * sR);
        }
        return new[] { 1.0, s1, sv2, s3 };
    }

    /// <summary>The Stokes vector reaching the detector for calibration set <paramref name="set"/> (CalcST, FS-1.cpp): the
    /// source state through the waveplate (sets 0–3: retardance fret with its second bounce, axis fretaz + faz), then the
    /// rotation by the waveplate's rotary power (sets 0–3) plus the detector rotation.</summary>
    public double[] AtDetector(int m, int set, double[] source)
    {
        double s1 = source[1], s2 = source[2], s3 = source[3];
        double S1 = s1, S2 = s2, S3 = s3;
        double dr = DetectorRotation;
        if (set < AirSet)
        {
            double ret = Retardance[m] * Math.PI / 180;
            const double wt = .045 * .045;
            double cr = (Math.Cos(ret) + wt * Math.Cos(3 * ret)) / (1 + wt);
            double sr = (Math.Sin(ret) + wt * Math.Sin(3 * ret)) / (1 + wt);
            double ca = (HolderAzimuth[set] + AxisOffset[m]) * Math.PI / 180;
            double cR = Math.Cos(2 * ca), sR = Math.Sin(2 * ca), sR2 = sR * sR, cR2 = cR * cR;
            S1 = -s3 * sR * sr + (cr * sR2 + cR2) * s1 - (cR * cr * sR - cR * sR) * s2;
            S2 = s3 * cR * sr - (cR * cr * sR - cR * sR) * s1 + (cR2 * cr + sR2) * s2;
            S3 = s1 * sR * sr - s2 * cR * sr + s3 * cr;
            dr += RotaryPower[m];
        }
        double a = 2 * dr * Math.PI / 180, crp = Math.Cos(a), srp = Math.Sin(a);
        return new[] { 1.0, crp * S1 - srp * S2, crp * S2 + srp * S1, S3 };
    }

    /// <summary>The detector intensities the calibration predicts for a Stokes vector at the detector (unit brightness).</summary>
    public double[] Intensities(int m, double[] atDetector)
    {
        var f = Fcal[m];
        var d = new double[4];
        for (int i = 0; i < 4; i++)
            d[i] = ChannelGain[m][i] * (f[4 * i] * atDetector[0] + f[4 * i + 1] * atDetector[1] + f[4 * i + 2] * atDetector[2] + f[4 * i + 3] * atDetector[3]);
        return d;
    }

    /// <summary>Detected Stokes vector of raw intensities, as calcNCS forms it: calinv · (I / chGain), then the detector
    /// rotation undone.</summary>
    public double[] Detected(int m, double[] raw)
    {
        var ci = Calinv[m];
        var x = new double[4];
        for (int k = 0; k < 4; k++)
            for (int i = 0; i < 4; i++) x[k] += ci[4 * k + i] * raw[i] / ChannelGain[m][i];
        if (DetectorRotation != 0)
        {
            double r = 2 * DetectorRotation * Math.PI / 180, cR = Math.Cos(r), sR = -Math.Sin(r);
            (x[1], x[2]) = (x[1] * cR - x[2] * sR, x[2] * cR + x[1] * sR);
        }
        return x;
    }

    public double[] RawAt(int set, int j, int m) => new[] { Raw[set, j, m, 0], Raw[set, j, m, 1], Raw[set, j, m, 2], Raw[set, j, m, 3] };

    private static List<double> Numbers(string text)
    {
        var list = new List<double>();
        foreach (var tok in text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            if (double.TryParse(tok, NumberStyles.Float, Inv, out double v)) list.Add(v);
        return list;
    }

    /// <summary>fitsave's "name=value (err)" lines, in order (the first is "Fit Diff=value").</summary>
    private static List<(string Key, double Value)> FitEntries(string text)
    {
        var list = new List<(string, double)>();
        foreach (var line in text.Split('\n'))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string rest = line[(eq + 1)..].Trim();
            int sp = rest.IndexOf(' ');
            if (double.TryParse(sp > 0 ? rest[..sp] : rest, NumberStyles.Float, Inv, out double v))
                list.Add((line[..eq].Trim(), v));
        }
        return list;
    }

    /// <summary>True when the record's "mmJK-m" values are STcal.txt's matrix elements (both printed with 6 decimals).</summary>
    private static bool MatchesMatrix(List<(string Key, double Value)> entries, double[][] fcal, int leds)
    {
        int found = 0;
        foreach (var (key, value) in entries)
        {
            var match = MatrixKey.Match(key);   // "mmJK-m": detector J, Stokes K, LED m
            if (!match.Success) continue;
            int j = match.Groups[1].Value[0] - '0', k = match.Groups[2].Value[0] - '0', m = int.Parse(match.Groups[3].Value, Inv);
            if (m >= leds) continue;
            if (!(Math.Abs(fcal[m][4 * j + k] - value) <= 2e-6)) return false;   // NaN fails
            found++;
        }
        return found == 15 * leds;
    }
}
