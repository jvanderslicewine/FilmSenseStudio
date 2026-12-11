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
/// thermal oxides); the thermal oxide sits on Herzinger's 1 nm Si-SiO2 interface layer. Film thickness is
/// always Fit-enabled, plus the film's dispersion parameters where it has any. The library layers carry
/// "Herzinger" in their names, so the stack shows whose optical constants it holds. Built fresh on every
/// request, so the caller owns the returned model.
/// </summary>
public static class PrebuiltModels
{
    public const string CauchyOnSi = "Cauchy on Si";
    public const string NativeOxideOnSi = "Native Oxide on Si";
    public const string ThermalOxideOnSi = "Thermal Oxide on Si";
    public const string TaucLorentzOnSi = "Tauc-Lorentz on Si";

    public static readonly IReadOnlyList<string> Names =
        new[] { CauchyOnSi, NativeOxideOnSi, ThermalOxideOnSi, TaucLorentzOnSi };

    // The library's Si.txt is Herzinger's silicon (the FS-1 software's "Si (Herzinger)"; its plain "Si" is
    // Jellison's, here Si_Jellison.txt), so the substrate is named for what it holds.
    private const string SiFile = @"Semiconductors\Si.txt";
    private const string SiLabel = "Si (Herzinger)";
    // Herzinger oxides: the matched set for the Herzinger Si substrate (FS-1's "Herzinger" reference
    // model). The Jellison Sellmeier oxides (SiO2 (Native/Thermal).txt) belong with Jellison Si.
    private const string NativeOxideFile = @"Dielectrics\SiO2 (Native - Herzinger).txt";
    private const string ThermalOxideFile = @"Dielectrics\SiO2 (Thermal - Herzinger).txt";
    // Herzinger's thermal oxide sits on a thin interface layer with an index of its own (2.03 at 633 nm, between
    // the oxide's 1.46 and silicon's): 1 nm, thickness and optical constants fixed, as in the wavelength-calibration
    // model (Calibration/WvlCalModel.cs). The native oxide file is one effective layer and takes none.
    private const string InterfaceFile = "Si-SiO2 Interface (Herzinger).txt";
    private const double InterfaceNm = 1.0;

    public static ModelObject Build(string name)
    {
        var (film, label, thicknessNm) = name switch
        {
            CauchyOnSi => (CreateCauchy(), "Cauchy", 100.0),
            NativeOxideOnSi => LibraryFilm(NativeOxideFile, 2.0),
            ThermalOxideOnSi => LibraryFilm(ThermalOxideFile, 100.0),
            TaucLorentzOnSi => (CreateTaucLorentz(), "Tauc-Lorentz", 100.0),
            _ => throw new ArgumentException($"Unknown prebuilt model '{name}'.", nameof(name)),
        };

        var model = new ModelObject();
        model.Layers.Add(LayerFactory.CreateSubstrate(LoadLibrary(SiFile).Material, SiLabel));
        if (name == ThermalOxideOnSi)
        {
            var (interfaceMaterial, interfaceLabel) = LoadLibrary(InterfaceFile);
            var interfaceLayer = LayerFactory.CreateFilm(interfaceMaterial, 0, interfaceLabel, InterfaceNm);
            interfaceLayer.Thickness.Fit = false;
            model.Layers.Add(interfaceLayer);
        }
        model.Layers.Add(LayerFactory.CreateFilm(film, model.Layers.Count - 1, label, thicknessNm));   // colors by layer number
        LayerFactory.RecalculateLayerIndices(model);
        return model;
    }

    /// <summary>A library film under the library's own name ("SiO2 (Thermal - Herzinger)").</summary>
    private static (IMaterialModel Material, string Label, double ThicknessNm) LibraryFilm(string relativePath, double thicknessNm)
    {
        var (material, label) = LoadLibrary(relativePath);
        return (material, label, thicknessNm);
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
