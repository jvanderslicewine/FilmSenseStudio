#nullable disable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Loads a material from a file, auto-detecting the format: a parameterized layer (material JSON), a Film Sense
/// layer file, or a plain table of wavelength (nm), n, k rows. Returns the material plus a friendly label (the
/// file name without extension).
/// </summary>
public static class MaterialFileLoader
{
    private static readonly char[] Separators = { '\t', ' ' };

    public static (IMaterialModel material, string label) Load(string filePath)
    {
        filePath = Services.PortablePath.Normalize(filePath);   // library paths are written Windows-style
        string label = Path.GetFileNameWithoutExtension(filePath);

        string[] lines;
        try
        {
            lines = FsDataParser.ReadLines(filePath);   // tolerates FS_Win's CR CR LF line ends
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn($"Material file not readable, using a default Cauchy: {filePath} ({ex.Message})");
            return (new CauchyModel(new CauchyParameters()), label);
        }

        // A "parameterized" layer save is full-fidelity JSON of the material (starts with '{'); restore
        // the exact concrete material via its $type. Falls through to the text parsers if it is not JSON.
        if (lines.Length >= 1 && lines[0].TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                var mat = MaterialSerializer.Deserialize(string.Join("\n", lines));
                if (mat != null) return (mat, label);
            }
            catch
            {
                // Not a material JSON after all - fall through to the other format detectors.
            }
        }

        // FilmSense layer files start with "Film_Sense_Layer [TYPE]" on line 1, a description on line 2,
        // and values on line 3+ (tabulated wavelength/n/k when there is no TYPE, otherwise the model
        // parameters).
        if (lines.Length >= 1 && lines[0].TrimStart().StartsWith("Film_Sense_Layer", StringComparison.OrdinalIgnoreCase))
            return (LoadFilmSenseLayer(lines), label);

        // Any other Film Sense file (a measurement's LED rows would read as a wavelength / n / k table).
        if (lines.Length >= 1 && lines[0].TrimStart().StartsWith("Film_Sense_", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This is a Film Sense data or model file, not a material file.");

        // Anything else: a plain wavelength (nm) / n / k table; non-numeric lines (headers, comments) are skipped. A
        // table whose wavelengths can't be nanometres (all below 100, e.g. a µm or eV file) is refused rather than
        // loaded wrong.
        var table = ReadNumericTable(lines, 0);
        if (table.Wavelengths.Count == 0 || table.Wavelengths.Max() < 100.0)
            throw new InvalidDataException(
                "Not a recognized material file: expected a Film Sense layer file or a table of wavelength (nm), n, k.");
        return (new TabulatedModel(table), label);
    }

    /// <summary>
    /// Loads a FilmSense layer file. Line 1 is "Film_Sense_Layer [TYPE]" (empty TYPE = tabulated n,k),
    /// line 2 is a description, and line 3+ holds the tabulated rows or the model parameters. Maps the
    /// layer types this app has a model for (tabulated, Cauchy, Tauc-Lorentz, Sellmeier as a computed
    /// n,k table, a composition/temperature library as its table at the default value, Void); any other parametric type (Drude, Drude-Lorentz, Multi-Osc, ...) loads as a neutral transparent
    /// Cauchy placeholder so the file still opens and is editable instead of mis-reading its parameter
    /// line as tabulated data.
    /// </summary>
    private static IMaterialModel LoadFilmSenseLayer(string[] lines)
    {
        const string tag = "Film_Sense_Layer";
        string first = lines[0].Trim();
        string type = first.Length > tag.Length
            ? first.Substring(tag.Length).Trim().ToUpperInvariant()
            : string.Empty;

        if (type.Length == 0)
            return new TabulatedModel(LoadFilmSenseTabulated(lines));
        if (type.StartsWith("LIB"))
        {
            // Composition/temperature library: the n,k table at the file's default value.
            var lib = FsLibLayer.Read(lines);
            var table = lib?.Tabulate(lib.DefaultValue);
            if (table != null) return new TabulatedModel(table);
        }
        if (type == "CAUCHY_X")
            return LoadCauchyXTokens(FindFsParamTokens(lines, 2));
        if (type.Contains("CAUCHY"))
            return LoadCauchyTokens(FindFsParamTokens(lines, 2));
        if (type.Contains("TAUC"))
            return LoadFilmSenseTaucLorentz(lines);
        if (type.Contains("SELLMEIER"))
            return new TabulatedModel(LoadFilmSenseSellmeier(lines));
        if (type.Contains("N&K") || type == "NK")
            return new TabulatedModel(LoadFilmSenseNk(lines));
        if (type.Contains("VOID"))
            return new VoidModel();
        if (type.Contains("COUPLED"))
            return new Model.CoupledModel();   // target layer is asked for at placement time
        if (type.Contains("INTERFACIAL"))
            return LayerFactory.CreateInterfacial();   // mixes its neighbors once it is in the stack
        if (type.Contains("EMA"))
            return LayerFactory.CreateEmaFilm();

        return new CauchyModel(new CauchyParameters());
    }

    /// <summary>
    /// Reads a FilmSense SELLMEIER layer (Jellison form) as a transparent n,k table:
    /// n² = 1 + Σ A_i·λ²/(λ² − λ0_i²), λ in µm, parameter row "A1 λ01² A2 λ02² A3 λ03²". Verified
    /// against the shipped fused-silica file (A=1.09905, λ0²=0.008514 → n(633nm)=1.4570, Malitson).
    /// Tabulated over 190–2500 nm so the library's native/thermal SiO2 carry their real dispersion
    /// instead of loading as the generic Cauchy placeholder.
    /// </summary>
    private static TabulatedParameters LoadFilmSenseSellmeier(string[] lines)
    {
        var p = new TabulatedParameters { Units = "nm" };
        var t = FindFsParamTokens(lines, 2);
        if (t == null) return p;

        var terms = new System.Collections.Generic.List<(double A, double L2)>();
        for (int i = 0; i + 1 < t.Length; i += 2)
            if (TryD(t[i], out double a) && TryD(t[i + 1], out double l2) && a != 0.0)
                terms.Add((a, l2));
        if (terms.Count == 0) return p;

        for (double wl = 190.0; wl <= 2500.0 + 1e-9; wl += 5.0)
        {
            double um2 = (wl / 1000.0) * (wl / 1000.0);
            double n2 = 1.0;
            foreach (var (a, l2) in terms) n2 += a * um2 / (um2 - l2);
            if (!(n2 > 0.0) || !double.IsFinite(n2)) continue;
            p.Wavelengths.Add(wl);
            p.N.Add(Math.Sqrt(n2));
            p.K.Add(0.0);
        }

        return p;
    }

    /// <summary>
    /// Reads a FilmSense "N&amp;K" layer: TRANSPOSED tabulated rows - one row of n values per LED,
    /// one row of k values, and (in instrument-generated files) one row of the LED wavelengths in
    /// nm. The wavelength row is recognized as the one whose every value exceeds 100 (all
    /// FS LEDs are 300-1000 nm while metals never reach n or k of 100); template files without a
    /// wavelength row fall back to the nominal 8-LED set (or an even spread for other counts).
    /// </summary>
    private static TabulatedParameters LoadFilmSenseNk(string[] lines)
    {
        var rows = new System.Collections.Generic.List<double[]>();
        for (int i = 1; i < lines.Length; i++)   // from 1: skips a (non-numeric) description if present
        {
            var t = lines[i].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length == 0) continue;

            var vals = new System.Collections.Generic.List<double>();
            bool numeric = true;
            foreach (var s in t)
            {
                if (TryD(s, out double v)) vals.Add(v);
                else { numeric = false; break; }
            }

            if (numeric && vals.Count > 0) rows.Add(vals.ToArray());
        }

        var p = new TabulatedParameters { Units = "nm" };
        if (rows.Count < 2) return p;

        int wlRow = rows.FindIndex(r => r.All(v => v > 100.0));
        double[] wl;
        var dataRows = new System.Collections.Generic.List<double[]>(rows);
        if (wlRow >= 0)
        {
            wl = rows[wlRow];
            dataRows.RemoveAt(wlRow);
        }
        else
        {
            int m = rows[0].Length;
            wl = m == 8
                ? new[] { 368.0, 450.0, 519.0, 594.0, 657.0, 735.0, 851.0, 945.0 }
                : Enumerable.Range(0, m)
                    .Select(i => 368.0 + (945.0 - 368.0) * i / Math.Max(1, m - 1)).ToArray();
        }

        if (dataRows.Count < 2) return p;
        double[] nRow = dataRows[0], kRow = dataRows[1];   // FS writes n first, then k
        int len = Math.Min(wl.Length, Math.Min(nRow.Length, kRow.Length));

        foreach (int i in Enumerable.Range(0, len).OrderBy(i => wl[i]))
        {
            p.Wavelengths.Add(wl[i]);
            p.N.Add(nRow[i]);
            p.K.Add(Math.Max(0.0, kRow[i]));
        }

        return p;
    }

    /// <summary>Reads the FilmSense tabulated body ("wavelength[nm], n, k" per row). Scanning starts at line
    /// index 1: a free-text description line never parses as numeric and is skipped naturally, while files
    /// WITHOUT a description (some instrument exports) still load.</summary>
    private static TabulatedParameters LoadFilmSenseTabulated(string[] lines) => ReadNumericTable(lines, 1);

    /// <summary>Rows of at least three numbers (wavelength nm, n, k) from line <paramref name="first"/> on; any
    /// other line is skipped.</summary>
    private static TabulatedParameters ReadNumericTable(string[] lines, int first)
    {
        var p = new TabulatedParameters { Units = "nm" };
        for (int i = first; i < lines.Length; i++)
        {
            var t = lines[i].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 3) continue;
            if (TryD(t[0], out double wl) && TryD(t[1], out double n) && TryD(t[2], out double k)
                && double.IsFinite(wl) && wl > 0)
            {
                p.Wavelengths.Add(wl);
                p.N.Add(n);
                p.K.Add(k);
            }
        }

        return p;
    }

    /// <summary>
    /// First line at index >= 1 whose tokens are ALL numeric (and at least <paramref name="minTokens"/>
    /// of them) - the FS layer parameter row. Instrument-generated files vary in layout: the
    /// description line may be present, blank, or absent entirely, with extra blank separator lines,
    /// so reading a FIXED line index mis-parses real files (a leadframe CuOx Tauc-Lorentz whose
    /// values sat one line off loaded as ALL DEFAULTS). A free-text description never parses as
    /// all-numeric, so scanning is unambiguous.
    /// </summary>
    private static string[] FindFsParamTokens(string[] lines, int minTokens)
    {
        for (int i = 1; i < lines.Length; i++)
        {
            var t = lines[i].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < minTokens) continue;

            bool allNumeric = true;
            foreach (var s in t)
                if (!TryD(s, out _)) { allNumeric = false; break; }

            if (allNumeric) return t;
        }

        return null;
    }

    /// <summary>
    /// Maps a FilmSense Tauc-Lorentz layer ("Einf Amp En Br Eg" on the first all-numeric line -
    /// panel order per the FS manual section 8.2.9) to a Oscillator with a single Tauc-Lorentz
    /// oscillator. The ordering is confirmed by the manual's screenshot (panel Einf/A/E0/C/Eg with
    /// the template's exact values 1/100/3.5/1/1.1) and by Multi-Osc.txt embedding the same block.
    /// </summary>
    private static IMaterialModel LoadFilmSenseTaucLorentz(string[] lines)
    {
        var p = new OscillatorParameters();
        var t = FindFsParamTokens(lines, 4);
        if (t != null)
        {
            double einf = 1.0, amp = 10.0, en = 3.5, br = 0.1, eg = 1.8;
            if (t.Length >= 1 && TryD(t[0], out double v0)) einf = v0;
            if (t.Length >= 2 && TryD(t[1], out double v1)) amp = v1;
            if (t.Length >= 3 && TryD(t[2], out double v2)) en = v2;
            if (t.Length >= 4 && TryD(t[3], out double v3)) br = v3;
            if (t.Length >= 5 && TryD(t[4], out double v4)) eg = v4;

            p.Background.Einf.Value = einf;
            p.Oscillators.Add(new TaucLorentzOscillator(amp, br, en, eg, enabled: true));
        }

        return new OscillatorModel(p);
    }

    /// <summary>
    /// FS-1 Cauchy_X layer "n633 Bn Cn Dn k633 k_slope" (anchored at 633 nm: n = n633 + Bn·(w² − w633²) +
    /// Cn·(w⁴ − w633⁴) + Dn·(1/w² − 1/w633²), w = 1/λ µm; same order as <see cref="FsModelImporter"/>'s CAUCHY_X) as the
    /// STANDARD Cauchy_X: n = A + B/λ² + C/λ⁴ + D·λ² with B = Bn, C = Cn, D = Dn and A = n633 minus the other terms at
    /// 633 nm (exactly the same n). Marked Cauchy_X so D shows in the editor at 0. An absorbing one (k633 ≠ 0) keeps the
    /// FS form: its 633-nm-anchored Urbach tail has no exact standard-Cauchy equivalent.
    /// </summary>
    private static IMaterialModel LoadCauchyXTokens(string[] t)
    {
        var v = new double[6];
        for (int i = 0; t != null && i < Math.Min(t.Length, v.Length); i++)
            if (TryD(t[i], out double x)) v[i] = x;
        if (v[4] != 0)
        {
            var f = new CauchyFsParameters { CauchyX = true };
            var slots = new[] { f.N633, f.Nslope, f.Cn, f.Dn, f.K633, f.Kslope };
            for (int i = 0; i < slots.Length; i++) slots[i].Value = v[i];
            return new CauchyFsModel(f);
        }
        double w2 = Math.Pow(1000.0 / 633.0, 2);
        var p = new CauchyParameters { CauchyX = true };
        p.B.Value = v[1];
        p.C.Value = v[2];
        p.D.Value = v[3];
        p.A.Value = v[0] - v[1] * w2 - v[2] * w2 * w2 - v[3] / w2;
        return new CauchyModel(p);
    }

    private static IMaterialModel LoadCauchyTokens(string[] t)
    {
        var p = new CauchyParameters();
        if (t != null)
        {
            if (t.Length >= 1 && TryD(t[0], out double a)) p.A.Value = a;
            if (t.Length >= 2 && TryD(t[1], out double b)) p.B.Value = b;
            if (t.Length >= 3 && TryD(t[2], out double c)) p.C.Value = c;
            if (t.Length >= 4 && TryD(t[3], out double kamp)) p.kAmp.Value = kamp;
            if (t.Length >= 5 && TryD(t[4], out double exp)) p.Exp.Value = exp;
            if (t.Length >= 6 && TryD(t[5], out double eg)) p.Eg.Value = eg;
        }

        return new CauchyModel(p);
    }

    private static bool TryD(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
}
