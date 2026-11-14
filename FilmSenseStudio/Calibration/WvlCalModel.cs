#nullable enable
using System;
using System.IO;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.Calibration;

/// <summary>
/// The wavelength-cal model: the thermal-oxide pads (1–5 µm on Si) the factory Wavelength Calibration fits.
/// <see cref="BuildAniso"/> is the FS-1 model "WvlCal Aniso.txt" converted to an FS Studio model:
///   Si (Herzinger) substrate / Si–SiO2 Interface (Herzinger) 1.0 nm (fixed) / SiO2 "Cauchy_X_Uni" (thickness per
///   pad; the optical constants fixed): n(633) 1.4604, Bn 0.003401, Cn 0, Dn −0.002796, k 0; z-axis index
///   + 0.001 (diff_n(633); diff_n_slope 0). The angle of incidence comes from each measurement (the FS-1 model
///   does not fit it), and the LED convolution is the FS-1's "Auto" (iBWconv 4).
/// FS Studio's Si.txt and Si-SiO2 Interface (Herzinger).txt carry the same data as the FS-1's layer files.
/// </summary>
public static class WvlCalModel
{
    public const string DefaultFileName = "WvlCal Aniso.mod";

    /// <summary>The pads, in measuring order.</summary>
    public static readonly string[] PadNames = { "1 µm", "2 µm", "3 µm", "4 µm", "5 µm" };

    /// <summary>The FS-1 model's per-pad starting thicknesses (nm).</summary>
    public static readonly double[] DefaultPadStartNm = { 995.46, 2026.84, 3047.20, 3876.46, 5019.45 };

    /// <summary>The default model file: next to the run files and the production history.</summary>
    public static string DefaultPath => Path.Combine(Data.WvlCalArchive.ArchiveRoot, DefaultFileName);

    public static ModelObject BuildAniso()
    {
        var (si, _) = MaterialFileLoader.Load(Path.Combine(MaterialLibrary.FolderPath, "Semiconductors", "Si.txt"));
        var (interfaceMat, _) = MaterialFileLoader.Load(Path.Combine(MaterialLibrary.FolderPath, "Si-SiO2 Interface (Herzinger).txt"));

        var cauchy = new CauchyFsParameters();
        cauchy.N633.Value = 1.4604;
        cauchy.Nslope.Value = 0.003401;
        cauchy.Cn.Value = 0.0;
        cauchy.Dn.Value = -0.002796;
        cauchy.K633.Value = 0.0;
        cauchy.Kslope.Value = 0.0;
        foreach (var p in new[] { cauchy.N633, cauchy.Nslope, cauchy.Cn, cauchy.Dn, cauchy.K633, cauchy.Kslope }) p.Fit = false;

        // FS-1: n_z = n_xy + diff_n(633) + diff_n_slope·[(1000/λ)² − (1000/633)²]
        //  = n_xy + dA + dB/λ²(µm) with dA = diff_n(633) − diff_n_slope·(1000/633)², dB = diff_n_slope.
        const double diffN633 = 0.001, diffSlope = 0.0;
        var oxide = new UniaxialModel(new CauchyFsModel(cauchy)) { DifferenceMode = true };
        oxide.DiffA.Value = diffN633 - diffSlope * (1000.0 / 633.0) * (1000.0 / 633.0);
        oxide.DiffB.Value = diffSlope;
        oxide.DiffC.Value = 0.0;
        oxide.DiffA.Fit = oxide.DiffB.Fit = oxide.DiffC.Fit = false;

        var model = new ModelObject();
        model.Layers.Add(LayerFactory.CreateSubstrate(si, "Si (Herzinger)"));

        var interfaceLayer = LayerFactory.CreateFilm(interfaceMat, 0, "Si-SiO2 Interface (Herzinger)", 1.0);
        interfaceLayer.Thickness.Fit = false;
        model.Layers.Add(interfaceLayer);

        var film = LayerFactory.CreateFilm(oxide, 1, "SiO2 (Cauchy_X_Uni)", DefaultPadStartNm[0]);
        film.Thickness.Fit = true;
        film.Thickness.IsMSA = true;   // one thickness per pad
        film.Thickness.Min = 300;
        film.Thickness.Max = 8000;
        model.Layers.Add(film);

        LayerFactory.RecalculateLayerIndices(model);
        model.LedCorrectionEnabled = true;
        return model;
    }

    /// <summary>The film whose thickness differs per pad: the topmost film (a surface-roughness layer skipped).</summary>
    public static int FilmLayer(ModelObject m)
    {
        int top = m.Layers.Count - 1;
        if (top > 0 && !m.Layers[top].IsSubstrate && m.Layers[top].Material is EMAModel { IsRoughness: true }) top--;
        return top;
    }

    /// <summary>Loads a model file (.mod).</summary>
    public static ModelObject Load(string path)
    {
        var session = new AnalysisSession();
        session.LoadModel(path);
        return session.Model;
    }

    /// <summary>Saves <paramref name="model"/> as a model file (.mod) — openable in Analysis.</summary>
    public static void Save(ModelObject model, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var session = new AnalysisSession();
        session.SetModel(model);
        session.SaveModel(path);
    }

    /// <summary>Writes the converted FS-1 model to <see cref="DefaultPath"/> when it doesn't exist yet.
    /// Returns the path.</summary>
    public static string EnsureDefaultFile()
    {
        string path = DefaultPath;
        if (!File.Exists(path)) Save(BuildAniso(), path);
        return path;
    }
}
