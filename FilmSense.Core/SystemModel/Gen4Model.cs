#nullable enable
using System;

namespace FilmSenseStudio.SystemModel;

/// <summary>
/// The Gen4 detector-unit model, transcribed from FS-1.cpp MatFitCalc4_GEN4 and its helpers (RotSV, BSMulR, BSMulT,
/// LensRet, CompMult) so the arithmetic matches the instrument. Each detector row is the analysis vector obtained by
/// taking (1,0,0,0) back through that detector's optics:
/// <list type="bullet">
/// <item>Detector 1: BS1 reflection.</item>
/// <item>Detector 2: BS2 reflection, BS1 transmission.</item>
/// <item>Detector 3: BS3 reflection, BS2 and BS1 transmissions.</item>
/// <item>Detector 4: BS4 reflection, compensator, BS3, BS2 and BS1 transmissions.</item>
/// </list>
/// then the lens retardance and the detector rotation, times the detector gain. The 4x4 result is divided by its
/// [0,0] element. Beam-splitter optics come from <see cref="BeamSplitterOptics"/>.
/// </summary>
public static class Gen4Model
{
    private const double toRAD = Math.PI / 180, toDEG = 180 / Math.PI;

    /// <summary>The system parameters' values at one LED.</summary>
    public sealed class LedValues
    {
        public double RotDet, RetComp, RotComp, CompFL, Cw, Sw, TiltX, TiltY;
        public readonly double[] Gain = new double[4], RotP = new double[4], Aoi = new double[4];
    }

    public static LedValues Values(SystemParameters p, int led, double lambdaNm)
    {
        var v = new LedValues
        {
            RotDet = p.RotDet.Value(led, lambdaNm),
            RetComp = p.RetComp.Value(led, lambdaNm),
            RotComp = p.RotComp.Value(led, lambdaNm),
            CompFL = p.CompFL.Value(led, lambdaNm),
            Cw = p.Cw.Value(led, lambdaNm),
            Sw = p.Sw.Value(led, lambdaNm),
            TiltX = p.TiltX.Value(led, lambdaNm),
            TiltY = p.TiltY.Value(led, lambdaNm),
        };
        for (int k = 0; k < 4; k++)
        {
            v.Gain[k] = p.Gains[k].Value(led, lambdaNm);
            v.RotP[k] = p.BsRotation[k].Value(led, lambdaNm);
            v.Aoi[k] = p.BsAoi[k].Value(led, lambdaNm);
        }
        return v;
    }

    /// <summary>
    /// Fills <paramref name="output"/>[offset..offset+16) with the normalized matrix (row-major: detector, Stokes).
    /// <paramref name="optics"/>(bs, aoiDeg) returns that beam splitter's reflection and transmission at the given
    /// (tilt-corrected) angle of incidence.
    /// </summary>
    public static void Matrix(LedValues v, Func<int, double, (PassMueller R, PassMueller T)> optics, double[] output, int offset)
    {
        // Each beam splitter's tilt-corrected angle and azimuth (BSMulR/BSMulT), and its optics at that angle.
        var aoi = new double[4];
        var rot = new double[4];
        var r = new PassMueller[4];
        var t = new PassMueller[4];
        for (int k = 0; k < 4; k++)
        {
            Misalign(v.RotP[k], v.Aoi[k], v.TiltX, v.TiltY, out aoi[k], out rot[k]);
            (r[k], t[k]) = optics(k, aoi[k]);
        }

        var a = new double[4, 4];
        var s = new double[4];

        Start(s);
        Pass(s, rot[0], r[0]);
        LensRet(s, v.Cw, v.Sw);
        RotSV(s, v.RotDet);
        for (int i = 0; i < 4; i++) a[0, i] = s[i] * v.Gain[0];

        Start(s);
        Pass(s, rot[1], r[1]);
        Pass(s, rot[0], t[0]);
        LensRet(s, v.Cw, v.Sw);
        RotSV(s, v.RotDet);
        for (int i = 0; i < 4; i++) a[1, i] = s[i] * v.Gain[1];

        Start(s);
        Pass(s, rot[2], r[2]);
        Pass(s, rot[1], t[1]);
        Pass(s, rot[0], t[0]);
        LensRet(s, v.Cw, v.Sw);
        RotSV(s, v.RotDet);
        for (int i = 0; i < 4; i++) a[2, i] = s[i] * v.Gain[2];

        Start(s);
        Pass(s, rot[3], r[3]);
        CompMult(s, v.RetComp, v.RotComp, v.CompFL);
        Pass(s, rot[2], t[2]);
        Pass(s, rot[1], t[1]);
        Pass(s, rot[0], t[0]);
        LensRet(s, v.Cw, v.Sw);
        RotSV(s, v.RotDet);
        for (int i = 0; i < 4; i++) a[3, i] = s[i] * v.Gain[3];

        double norm = a[0, 0];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++) output[offset + 4 * i + j] = a[i, j] / norm;
    }

    private static void Start(double[] s)
    {
        s[0] = 1; s[1] = s[2] = s[3] = 0;
    }

    /// <summary>FS-1's mis-aligned angle of incidence and azimuth for a detector tilted by (tiltX, tiltY) (BSMulR).</summary>
    public static void Misalign(double rotDeg, double aoiDeg, double tiltX, double tiltY, out double aoiOut, out double rotOut)
    {
        double AOI = aoiDeg * toRAD, rot = rotDeg * toRAD;
        double sA = Math.Sin(AOI), cA = Math.Cos(AOI), sR = Math.Sin(rot), cR = Math.Cos(rot);
        double tx = tiltX * toRAD, ty = tiltY * toRAD;
        aoiOut = toDEG * Math.Acos(cA - tx * sA * sR - ty * sA * cR);
        rotOut = toDEG * Math.Atan2(sA * sR + tx * cA, sA * cR + ty * cA);
    }

    /// <summary>A beam-splitter pass (BSMulR / BSMulT after the angle correction).</summary>
    private static void Pass(double[] s, double rot, PassMueller mu)
    {
        RotSV(s, rot);
        double s0 = mu.P * s[0] + mu.M * s[1];
        double s1 = mu.M * s[0] + mu.P * s[1];
        s[0] = s0; s[1] = s1;
        if (mu.D == 0)
        {
            s[2] *= mu.C; s[3] *= mu.C;   // FS-1: s[2]*=sqr; s[3]*=sqr;
        }
        else
        {
            double s2 = mu.C * s[2] - mu.D * s[3];
            double s3 = mu.D * s[2] + mu.C * s[3];
            s[2] = s2; s[3] = s3;
        }
        RotSV(s, -rot);
    }

    public static void RotSV(double[] s, double R)
    {
        double cr = Math.Cos(2 * R * toRAD), sr = Math.Sin(2 * R * toRAD);
        double s1 = cr * s[1] + sr * s[2];
        double s2 = -sr * s[1] + cr * s[2];
        s[1] = s1; s[2] = s2;
    }

    public static void LensRet(double[] s, double Cw, double Sw)
    {
        double s1 = s[1], s2 = s[2], s3 = s[3];
        Cw *= toRAD; Sw *= toRAD;
        s[1] = s1 - s3 * Sw;
        s[2] = s2 + s3 * Cw;
        s[3] = s3 + s1 * Sw - s2 * Cw;
    }

    public static void CompMult(double[] s, double ret, double rot, double compFL)
    {
        RotSV(s, rot);
        double cr = Math.Cos(ret * toRAD), sr = Math.Sin(ret * toRAD);
        double s2 = cr * s[2] - sr * s[3];
        double s3 = sr * s[2] + cr * s[3];
        s[2] = s2; s[3] = s3;
        for (int i = 0; i < 4; i++) s[i] *= compFL;
        RotSV(s, -rot);
    }
}
