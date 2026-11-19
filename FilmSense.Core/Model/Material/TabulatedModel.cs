#nullable disable
using System;
using System.Collections.Generic;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// n, k from a table, linearly interpolated in wavelength. Outside the table the end value holds; a wavelength that
/// is not positive and finite gives NaN.
/// </summary>
public sealed class TabulatedModel : IMaterialModel
{
    [JsonConstructor]
    public TabulatedModel([JsonProperty("Params")] TabulatedParameters @params)
    {
        Params = @params ?? new TabulatedParameters();
    }

    public TabulatedModel() : this(new TabulatedParameters()) { }

    // Member order is the JSON field order of saved models; keep it.
    public MaterialType MaterialType => MaterialType.Tabulated;

    public string DisplayName => string.Equals(Params.Units, "eV", StringComparison.OrdinalIgnoreCase)
        ? "Tabulated (eV)"
        : "Tabulated (nm)";

    [JsonProperty("Params")]
    public TabulatedParameters Params { get; set; } = new TabulatedParameters();

    public bool HasEditableParameters => false;

    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        var table = Params.Wavelengths;
        // library files are ascending: a binary search finds the bracketing row (a linear scan cost ~20 % of an AI
        // fit); an unsorted table falls back to the first row at or above the wavelength
        bool sorted = IsAscending(table);
        int count = wavelengths.Length;
        var n = new double[count];
        var k = new double[count];
        var N = new Complex[count];

        for (int i = 0; i < count; i++)
        {
            double wl = wavelengths[i];
            if (!double.IsFinite(wl) || wl <= 0)
            {
                n[i] = k[i] = double.NaN;
                N[i] = new Complex(double.NaN, double.NaN);
                continue;
            }

            int above = sorted ? FirstNotBelow(table, wl) : table.FindIndex(w => w >= wl);
            var (nv, kv) = Lookup(above, wl);
            if (!double.IsFinite(nv) || !double.IsFinite(kv)) nv = kv = double.NaN;
            n[i] = nv;
            k[i] = kv;
            N[i] = new Complex(nv, -kv);
        }

        return (n, k, N);
    }

    /// <summary>n, k at <paramref name="wl"/> given the first table row at or above it (-1: none).</summary>
    private (double n, double k) Lookup(int above, double wl)
    {
        var p = Params;
        if (above < 0)
            return p.Wavelengths.Count > 0 ? (p.N[p.N.Count - 1], p.K[p.K.Count - 1]) : (double.NaN, double.NaN);
        if (above == 0)
            return (p.N[0], p.K[0]);

        int below = above - 1;
        double t = (wl - p.Wavelengths[below]) / (p.Wavelengths[above] - p.Wavelengths[below]);
        if (!(double.IsFinite(t) && t >= 0 && t <= 1))
            return (p.N[below], p.K[below]);
        return (p.N[below] + t * (p.N[above] - p.N[below]), p.K[below] + t * (p.K[above] - p.K[below]));
    }

    private static bool IsAscending(List<double> w)
    {
        for (int j = 1; j < w.Count; j++)
            if (!(w[j] >= w[j - 1])) return false;
        return true;
    }

    /// <summary>Index of the first entry of the ascending list that is ≥ <paramref name="x"/>, or -1.</summary>
    private static int FirstNotBelow(List<double> w, double x)
    {
        int lo = 0, hi = w.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (w[mid] >= x) hi = mid;
            else lo = mid + 1;
        }
        return lo == w.Count ? -1 : lo;
    }
}
