#nullable disable
using System.Numerics;
using FilmSenseStudio.Model.Context;

namespace FilmSenseStudio.Model;

/// <summary>A layer material: complex refractive index N = n − ik over a wavelength grid (nm).</summary>
public interface IMaterialModel
{
    /// <summary>Which family the material belongs to (stable across versions).</summary>
    MaterialType MaterialType { get; }

    string DisplayName { get; }

    /// <summary>Whether the layer editor shows parameters for it.</summary>
    bool HasEditableParameters { get; }

    /// <summary>n, k and N = n − ik at each wavelength. <paramref name="ctx"/> gives other layers' N to materials
    /// that reference them (EMA constituents, couplings); others ignore it.</summary>
    (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null);
}

/// <summary>Material families. The numeric values are stored in saved models; append new members at the end.</summary>
public enum MaterialType
{
    Tabulated,
    Oscillator,
    Cauchy,
    CauchyFS,
    EMA,
    Void,
    Coupled,
    Calibration,
    Uniaxial,
    Graded,
    BSpline,
}
