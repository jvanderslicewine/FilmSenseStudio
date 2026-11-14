#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Reader for FS-1 instrument model files ("Film_Sense_Model" .txt), mirroring the instrument's own reader
/// (AnalMod.cpp OpenModel). Line 1 is the tag, line 2 a comment (or the IN_SITU_RT / FS_ML special modes),
/// line 3 the tab-separated settings (older files stop early; missing fields keep the instrument's defaults),
/// then optional analysis-mode lines, then one block per layer: backside layers outermost first, the
/// substrate, the films bottom to top, and the roughness layer when enabled. A block is the layer name, the
/// type line, the thickness line (the angle line for the substrate) and one line per parameter. Every value
/// line is "fit value min max increment"; lengths are always nm.
/// </summary>
public static class FsModelFile
{
    public const string Tag = "Film_Sense_Model";

    /// <summary>True when the file starts with the FS-1 model tag (cheap sniff; reads one line).</summary>
    public static bool IsFsModel(string path)
    {
        try
        {
            using var r = new StreamReader(path);
            return (r.ReadLine() ?? "").TrimStart().StartsWith(Tag, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Parses the file into the instrument's raw structure (no conversion).</summary>
    public static FsRawModel Parse(string path) => Parse(FsDataParser.ReadLines(path));

    public static FsRawModel Parse(string[] lines)
    {
        int at = 0;
        string Next() => at < lines.Length ? lines[at++] : "";

        if (!Next().TrimStart().StartsWith(Tag, StringComparison.Ordinal))
            throw new FormatException("Not a Film Sense model file (line 1 is not \"Film_Sense_Model\").");

        var m = new FsRawModel { Comment = Next() };
        if (m.Comment.Contains("IN_SITU_RT") || m.Comment.Contains("FS_ML"))
            throw new NotSupportedException("This Film Sense model uses a special in-situ mode (" +
                (m.Comment.Contains("FS_ML") ? "FS_ML" : "IN_SITU_RT") + ") that FS Studio cannot open.");

        // Settings line; the defaults are the values OpenModel resets before its sscanf.
        var s = Tokens(Next());
        int I(int i, int def = 0) => i < s.Length && TryD(s[i], out double v) ? (int)v : def;
        double D(int i, double def = 0) => i < s.Length && TryD(s[i], out double v) ? v : def;
        m.NLayers = I(0);
        m.NBotLayers = I(1);
        m.UseRough = I(2);
        m.ThickUnits = I(3);
        m.BandwidthConv = I(4);
        m.IncludeBackside = I(5) == 1;
        m.AnalMode = I(6);
        m.FitType = I(7);
        m.ThickVariPts = I(8, 5);
        m.ThickVariLayer = I(9);
        m.ThickVari = new FsRawValue(I(14) == 1, D(10), D(11), D(12), D(13));
        m.UseAmbient = I(15) == 1;
        m.NAmbient = new FsRawValue(I(18) == 1, D(16, 1.332), 0, 0, 0);
        m.NAmbientSlope = new FsRawValue(I(19) == 1, D(17, 0.0022), 0, 0, 0);
        m.UseAddlParms = I(20) == 1;
        m.FitDiffTol = D(22);
        m.EnableSL = I(24);
        m.FitPoi = I(28) == 1;
        m.BacksidePercent = new FsRawValue(I(30) == 1, D(29, 100), 0, 0, 0);
        m.WvlSelected = I(31);
        m.UseAlignCorr = I(34) == 1;
        m.WinBiref = new FsRawValue(I(36) == 1, D(35), 0, 0, 0);
        m.AngSpread = new FsRawValue(I(38) == 1, D(37), 0, 0, 0);

        if (m.AnalMode == 1 || m.AnalMode >= 3) Next();   // in-situ analysis-mode line (not converted)
        if (m.AnalMode == 2)
        {
            string ms = Next();
            var t = Tokens(ms);
            m.MsCount = t.Length > 0 && TryD(t[0], out double n) ? (int)n : 0;
            m.MsLayer = t.Length > 1 && TryD(t[1], out double l) ? (int)l : 0;
            var quoted = ms.Split('"');
            for (int i = 1; i < quoted.Length; i += 2)
                if (quoted[i].Length > 0 && quoted[i] != "(none)") m.MsParms.Add(quoted[i]);
            Next();   // iMS: indices into the data set at the time of saving
            for (int i = 1; i < m.MsCount; i++)
            {
                var v = Tokens(Next());
                m.MsThickness.Add(new FsRawValue(v.Length > 1 && v[1] == "1", v.Length > 0 && TryD(v[0], out double th) ? th : 0, 0, 0, 0));
            }
        }

        // Layer blocks in file order: B(n)..B(1), substrate, film 1..n, then roughness.
        int blocks = m.NBotLayers + 1 + m.NLayers;
        for (int b = 0; b < blocks + (m.UseRough != 0 ? 1 : 0); b++)
        {
            bool rough = b == blocks;
            var layer = ReadBlock(Next, rough ? (m.UseRough == 2 ? 1 : 0) : -1);
            if (rough) m.Roughness = layer;
            else if (b < m.NBotLayers) m.Backside.Insert(0, layer);   // stored B1 (next to the substrate) first
            else if (b == m.NBotLayers) m.Substrate = layer;
            else m.Films.Add(layer);
        }

        if (m.Substrate == null) throw new FormatException("The model file has no substrate block.");
        return m;
    }

    private static FsRawLayer ReadBlock(Func<string> next, int forcedParms)
    {
        var layer = new FsRawLayer { Name = next().Trim() };
        string typeLine = next();
        var t = Tokens(typeLine.Split('"')[0]);
        int I(int i) => i < t.Length && TryD(t[i], out double v) ? (int)v : 0;
        double D(int i) => i < t.Length && TryD(t[i], out double v) ? v : 0;
        layer.Type = I(0);
        int nParms = forcedParms >= 0 ? forcedParms : I(1);
        layer.MixLayer = I(2);
        layer.Mix = new FsRawValue(I(4) == 1, D(3), D(5), D(6), D(7));
        layer.GradeLayer = I(8);
        layer.Grade = new FsRawValue(I(13) == 1, D(9), D(10), D(11), D(12));

        // "MixName" (MixLayer 2: "name1||name2||value2 fit min max incr"), then the n&k node wavelengths.
        var q = typeLine.Split('"');
        if (q.Length >= 3)
        {
            string mix = q[1];
            if (layer.MixLayer == 2)
            {
                var parts = mix.Split("||");
                layer.MixName = parts[0];
                if (parts.Length > 1) layer.MixName2 = parts[1];
                if (parts.Length > 2)
                {
                    var v = Tokens(parts[2]);
                    double V(int i) => i < v.Length && TryD(v[i], out double x) ? x : 0;
                    layer.Mix2 = new FsRawValue(v.Length > 1 && v[1] == "1", V(0), V(2), V(3), V(4));
                }
            }
            else
            {
                layer.MixName = mix;
            }

            foreach (var w in Tokens(string.Join("\"", q.Skip(2))))
                if (TryD(w, out double nm)) layer.NkWavelengths.Add(nm);
        }

        layer.Thickness = ReadValue(next());   // the angle line for the substrate
        for (int j = 0; j < nParms; j++) layer.Parms.Add(ReadValue(next()));
        return layer;
    }

    private static FsRawValue ReadValue(string line)
    {
        var t = Tokens(line);
        double D(int i) => i < t.Length && TryD(t[i], out double v) ? v : 0;
        return new FsRawValue(t.Length > 0 && t[0] == "1", D(1), D(2), D(3), D(4));
    }

    private static string[] Tokens(string line) =>
        line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);

    private static bool TryD(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
}

/// <summary>One "fit value min max increment" entry. Min = Max = 0 means unbounded; Increment &gt; 0 is a grid
/// search over Min..Max.</summary>
public readonly record struct FsRawValue(bool Fit, double Value, double Min, double Max, double Incr)
{
    public bool Bounded => Min != 0 || Max != 0;
}

/// <summary>The instrument's layer types (WtApp.h LAYER_TYPE).</summary>
public enum FsLayerType
{
    Tabulated = 1, Cauchy = 2, Nk = 3, Sellmeier = 4, Lib = 5, Interfacial = 6, Pseudo = 7, CauchyW = 8, CauchyX = 9,
    Drude = 10, TaucLorentz = 11, CauchyUniaxial = 12, NkFlex = 13, Coupled = 14, DrudeLorentz = 15, MultiOsc = 16,
    TabUniaxial = 17, Fo = 18, CauchyXUni = 19,
}

public sealed class FsRawLayer
{
    public string Name = "";
    public int Type;
    public FsLayerType Kind => (FsLayerType)Type;
    public int MixLayer;          // 0 none, 1 Bruggeman with MixName, 2 Maxwell-Garnett with MixName + MixName2
    public FsRawValue Mix;        // % of the mix material
    public string MixName = "";
    public string MixName2 = "";
    public FsRawValue Mix2;
    public int GradeLayer;
    public FsRawValue Grade;      // % index change across the 10 sublayers
    public List<double> NkWavelengths = new();
    public FsRawValue Thickness;  // the angle of incidence for the substrate
    public List<FsRawValue> Parms = new();
}

public sealed class FsRawModel
{
    public string Comment = "";
    public int NLayers, NBotLayers, UseRough, ThickUnits, BandwidthConv, AnalMode, FitType, ThickVariPts, ThickVariLayer;
    public bool IncludeBackside, UseAmbient, UseAddlParms, FitPoi, UseAlignCorr;
    public int EnableSL, WvlSelected;
    public double FitDiffTol;
    public FsRawValue ThickVari, NAmbient, NAmbientSlope, BacksidePercent, WinBiref, AngSpread;

    public int MsCount, MsLayer;                 // multi-sample: sample count; layer whose thickness varies (0 = top)
    public List<string> MsParms = new();         // further per-sample parameters, by instrument fit name
    public List<FsRawValue> MsThickness = new(); // samples 2..n: thickness and fit flag

    public List<FsRawLayer> Backside = new();    // B1 (next to the substrate) first
    public FsRawLayer? Substrate;
    public List<FsRawLayer> Films = new();       // bottom to top
    public FsRawLayer? Roughness;
}
