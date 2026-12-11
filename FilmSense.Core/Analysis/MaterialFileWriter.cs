#nullable disable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Saves a single layer's material to a file, either "parameterized" (full-fidelity JSON of the
/// dispersion model) or "tabulated" (n,k sampled on a wavelength grid). Both formats are loadable
/// again through <see cref="MaterialFileLoader"/> (the "from File" material kind).
/// </summary>
public static class MaterialFileWriter
{
    /// <summary>Saves the material as JSON so the exact parametric model is restored on load.</summary>
    public static void SaveParameterized(IMaterialModel material, string path)
    {
        if (material == null) throw new ArgumentNullException(nameof(material));
        File.WriteAllText(path, MaterialSerializer.Serialize(material));
    }

    /// <summary>
    /// Samples the material's n,k on <paramref name="wavelengthsNm"/> and writes a FilmSense tabulated
    /// layer file ("Film_Sense_Layer" / description / "wavelength[nm]  n  k" rows) that
    /// <see cref="MaterialFileLoader"/> loads back as a <see cref="TabulatedModel"/>. Anisotropic
    /// materials are sampled along their ordinary (XY) axis; the parameterized save preserves anisotropy.
    /// </summary>
    public static void SaveTabulated(IMaterialModel material, double[] wavelengthsNm, string label, string path)
    {
        if (material == null) throw new ArgumentNullException(nameof(material));
        if (wavelengthsNm == null || wavelengthsNm.Length == 0)
            throw new ArgumentException("No wavelengths to tabulate.", nameof(wavelengthsNm));

        // A coupled material (EMA roughness coupled to the layer beneath it, or a Coupled layer) has no
        // well-defined n,k on its own - it needs the in-stack optical context. Tabulating it here (with
        // no context) would write a wrong, position-independent table, so refuse with a clear message.
        if (RequiresOpticalContext(material))
            throw new InvalidOperationException(
                "This layer's optical constants depend on the layer beneath it (e.g. coupled roughness), so it cannot be tabulated. Save it Parameterized instead.");

        var (n, k, _) = material.CalculateOpticalConstants(wavelengthsNm);
        if (n == null || k == null || n.Length < wavelengthsNm.Length || k.Length < wavelengthsNm.Length)
            throw new InvalidOperationException("This material did not produce n,k for the requested wavelengths.");

        var sb = new StringBuilder();
        sb.Append("Film_Sense_Layer\n");
        sb.Append(string.IsNullOrWhiteSpace(label) ? "Tabulated n,k" : label).Append('\n');
        for (int i = 0; i < wavelengthsNm.Length; i++)
        {
            sb.Append(wavelengthsNm[i].ToString("R", CultureInfo.InvariantCulture)).Append('\t');
            sb.Append(n[i].ToString("R", CultureInfo.InvariantCulture)).Append('\t');
            sb.Append(k[i].ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }

        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>
    /// True when the material's optical constants depend on the surrounding stack (a Coupled layer, or
    /// an EMA whose constituents reference another layer) and so cannot be tabulated in isolation.
    /// </summary>
    public static bool RequiresOpticalContext(IMaterialModel material) => material switch
    {
        CoupledModel => true,
        EMAModel ema => ema.Params?.Constituents != null
            && ema.Params.Constituents.Any(c => !c.IsVoid && c.Material == null && c.CoupledLayerIndex >= 0),
        UniaxialModel u => RequiresOpticalContext(u.MaterialXY) || RequiresOpticalContext(u.MaterialZ)
            || (u.Biaxial && RequiresOpticalContext(u.MaterialY)),
        GradedModel g => RequiresOpticalContext(g.Inner),
        _ => false,
    };
}
