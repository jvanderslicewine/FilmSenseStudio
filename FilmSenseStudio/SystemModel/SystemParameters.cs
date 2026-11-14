#nullable enable
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.SystemModel;

/// <summary>
/// The Gen4 detector-unit parameters (FS-1.cpp Mat_GEN4_Parms plus the beam-splitter tilt and the compensator's
/// Fresnel loss), each a <see cref="SpectralParameter"/>. Defaults and fit flags are FS-1's: the values it starts
/// every LED's fit from and the parameters its final fit stage varies, so the default setup reproduces FS-1.
/// </summary>
public sealed class SystemParameters
{
    public SpectralParameter RotDet { get; set; } = null!;
    public SpectralParameter RetComp { get; set; } = null!;
    public SpectralParameter RotComp { get; set; } = null!;
    public SpectralParameter CompFL { get; set; } = null!;
    public SpectralParameter Cw { get; set; } = null!;
    public SpectralParameter Sw { get; set; } = null!;
    public SpectralParameter TiltX { get; set; } = null!;
    public SpectralParameter TiltY { get; set; } = null!;

    /// <summary>Detector gains D1..D4 (D1 fixed: the matrix is normalized to its [0,0] element).</summary>
    public List<SpectralParameter> Gains { get; set; } = new();

    /// <summary>Beam-splitter azimuths RotP1..RotP4 (deg).</summary>
    public List<SpectralParameter> BsRotation { get; set; } = new();

    /// <summary>Beam-splitter angles of incidence P1A..P4A (deg).</summary>
    public List<SpectralParameter> BsAoi { get; set; } = new();

    public static SystemParameters CreateDefault(int ledCount)
    {
        SpectralParameter P(string key, string label, string unit, double v, bool fit) => SpectralParameter.Create(key, label, unit, v, fit, ledCount);
        var s = new SystemParameters
        {
            RotDet = P("RotDet", "Detector rotation", "deg", 0, true),
            RetComp = P("RetComp", "Compensator retardance", "deg", 90, true),
            RotComp = P("RotComp", "Compensator azimuth", "deg", -45, true),
            CompFL = P("CompFL", "Compensator transmission", "", 0.91, false),
            Cw = P("Cw", "Lens retardance (0/90)", "deg", 0, true),
            Sw = P("Sw", "Lens retardance (±45)", "deg", 0, true),
            TiltX = P("TiltX", "Detector tilt X", "deg", 0, false),
            TiltY = P("TiltY", "Detector tilt Y", "deg", 0, false),
        };
        for (int k = 1; k <= 4; k++) s.Gains.Add(P($"D{k}", $"Detector {k} gain", "", 1, k > 1));
        double[] rot = { 0, -45, 45, 0 };
        double[] aoi = { 38, 45, 45, 57 };
        bool[] rotFit = { false, true, true, false };
        for (int k = 0; k < 4; k++)
        {
            s.BsRotation.Add(P($"RotP{k + 1}", $"BS{k + 1} azimuth", "deg", rot[k], rotFit[k]));
            s.BsAoi.Add(P($"AOI{k + 1}", $"BS{k + 1} angle of incidence", "deg", aoi[k], true));
        }
        return s;
    }

    /// <summary>Every parameter, grouped as shown in the System panel.</summary>
    public IEnumerable<(string Group, SpectralParameter P)> Grouped()
    {
        yield return ("Compensator", RetComp);
        yield return ("Compensator", RotComp);
        yield return ("Compensator", CompFL);
        yield return ("Lens", Cw);
        yield return ("Lens", Sw);
        yield return ("Detector", RotDet);
        yield return ("Detector", TiltX);
        yield return ("Detector", TiltY);
        foreach (var g in Gains) yield return ("Gains", g);
        for (int k = 0; k < 4; k++)
        {
            yield return ($"Beam splitter {k + 1}", BsAoi[k]);
            yield return ($"Beam splitter {k + 1}", BsRotation[k]);
        }
    }

    public IEnumerable<SpectralParameter> All => Grouped().Select(g => g.P);

    public void EnsureLedCount(int ledCount)
    {
        foreach (var p in All) p.EnsureLedCount(ledCount);
    }
}
