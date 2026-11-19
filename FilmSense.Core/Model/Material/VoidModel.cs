#nullable disable
using System;
using System.Numerics;
using FilmSenseStudio.Model.Context;

namespace FilmSenseStudio.Model;

/// <summary>Vacuum / air: N = 1 at every wavelength.</summary>
public sealed class VoidModel : IMaterialModel
{
    public MaterialType MaterialType => MaterialType.Void;
    public string DisplayName => "Void (n=1, k=0)";
    public bool HasEditableParameters => false;

    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        int count = wavelengths.Length;
        var n = new double[count];
        var N = new Complex[count];
        Array.Fill(n, 1.0);
        Array.Fill(N, Complex.One);
        return (n, new double[count], N);   // n and k match N (the n,k plot and tabulated saves read them)
    }
}
