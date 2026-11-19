#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Oscillators;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Ready-made starting models offered by the Analysis toolbar's model button. Each is a single film
/// on a Si substrate (Herzinger Si from the bundled library, with Herzinger's matching native and
/// thermal oxides); film thickness is always Fit-enabled, plus the film's dispersion parameters
/// where it has any. Built fresh on every request, so the caller owns the returned model.
/// </summary>
public static class PrebuiltModels
{
    public const string CauchyOnSi = "Cauchy on Si";
    public const string NativeOxideOnSi = "Native Oxide on Si";
    public const string ThermalOxideOnSi = "Thermal Oxide on Si";
    public const string TaucLorentzOnSi = "Tauc-Lorentz on Si";

    public static readonly IReadOnlyList<string> Names =
        new[] { CauchyOnSi, NativeOxideOnSi, ThermalOxideOnSi, TaucLorentzOnSi };

    private const string SiFile = @"Semiconductors\Si.txt";
    // Herzinger oxides: the matched set for the Herzinger Si substrate (FS-1's "Herzinger" reference
    // model). The Jellison Sellmeier oxides (SiO2 (Native/Thermal).txt) belong with Jellison Si.
    private const string NativeOxideFile = @"Dielectrics\SiO2 (Native - Herzinger).txt";
    private const string ThermalOxideFile = @"Dielectrics\SiO2 (Thermal - Herzinger).txt";

    public static ModelObject Build(string name)
    {
        var (film, label, thicknessNm) = name switch
        {
            CauchyOnSi => (CreateCauchy(), "Cauchy", 100.0),
            NativeOxideOnSi => (LoadLibrary(NativeOxideFile).Material, "SiO2 (Native)", 2.0),
            ThermalOxideOnSi => (LoadLibrary(ThermalOxideFile).Material, "SiO2 (Thermal)", 100.0),
            TaucLorentzOnSi => (CreateTaucLorentz(), "Tauc-Lorentz", 100.0),
            _ => throw new ArgumentException($"Unknown prebuilt model '{name}'.", nameof(name)),
        };

        var (si, siLabel) = LoadLibrary(SiFile);
        var model = new ModelObject();
        model.Layers.Add(LayerFactory.CreateSubstrate(si, siLabel));
        model.Layers.Add(LayerFactory.CreateFilm(film, 0, label, thicknessNm));
        LayerFactory.RecalculateLayerIndices(model);
        return model;
    }

    /// <summary>Transparent Cauchy start (the library template's A=1.46, B=0.003); A and B fit.</summary>
    private static IMaterialModel CreateCauchy()
    {
        var p = new CauchyParameters();
        p.A.Value = 1.46; p.A.Fit = true;
        p.B.Value = 0.003; p.B.Fit = true;
        return new CauchyModel(p);
    }

    /// <summary>
    /// One Tauc-Lorentz oscillator with the Film Sense template values (Einf 1, A 100, E0 3.5, C 1,
    /// Eg 1.1). A, E0, C fit; Eg and Einf start fixed (the app's convention - freeing Eg together
    /// with A/C from a cold start is poorly conditioned; tick it once the fit has settled).
    /// </summary>
    private static IMaterialModel CreateTaucLorentz()
    {
        var p = new OscillatorParameters();
        p.Background.Einf.Value = 1.0;
        var tl = new TaucLorentzOscillator(amp: 100.0, br: 1.0, en: 3.5, eg: 1.1, enabled: true);
        tl.Amp.Fit = true;
        tl.En.Fit = true;
        tl.Br.Fit = true;
        p.Oscillators.Add(tl);
        return new OscillatorModel(p);
    }

    private static (IMaterialModel Material, string Label) LoadLibrary(string relativePath)
    {
        string path = Services.PortablePath.Combine(MaterialLibrary.FolderPath, relativePath);
        if (!File.Exists(path))
            throw new FileNotFoundException($"The material library file '{relativePath}' is missing from the install.", path);
        var (material, label) = MaterialFileLoader.Load(path);
        LayerFactory.DisableFits(material);
        return (material, label);
    }
}
