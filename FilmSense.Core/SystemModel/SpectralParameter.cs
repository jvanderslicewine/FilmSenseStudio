#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.SystemModel;

/// <summary>How a system parameter varies across the LEDs.</summary>
public enum SpectralMode
{
    /// <summary>An independent value at every LED (FS-1's per-LED fit).</summary>
    PerLed,

    /// <summary>One value for all LEDs.</summary>
    Shared,

    /// <summary>c0 + c1·(λref/λ) + c2·(λref/λ)², λref = 500 nm (the delta-offset form).</summary>
    Parameterized,
}

/// <summary>
/// A system-model parameter whose wavelength dependence is chosen per parameter: per LED, the same for all LEDs, or
/// a short series in λref/λ. Each mode keeps its own <see cref="Parameter"/>s (value, Fit, limits), so switching
/// modes never loses a setup. Limits: Min = Max = 0 means unbounded, as on the instrument.
/// </summary>
public sealed class SpectralParameter
{
    public const double RefNm = 500.0;

    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Unit { get; init; } = "";

    /// <summary>FS-1's starting value (used for resets and the FS-1 fit sequence).</summary>
    public double Default { get; init; }

    /// <summary>Fit flag FS-1's final stage uses for this parameter.</summary>
    public bool DefaultFit { get; init; }

    public SpectralMode Mode { get; set; } = SpectralMode.PerLed;
    public List<Parameter> PerLed { get; set; } = new();
    public Parameter Shared { get; set; } = new("", 0, false, 0, 0);

    /// <summary>Series coefficients c0..c2; only the first <see cref="Order"/> + 1 are used.</summary>
    public List<Parameter> Coeffs { get; set; } = new();
    public int Order { get; set; } = 1;

    public static SpectralParameter Create(string key, string label, string unit, double value, bool fit, int ledCount)
    {
        var p = new SpectralParameter { Key = key, Label = label, Unit = unit, Default = value, DefaultFit = fit };
        p.Shared = new Parameter(key, value, fit, 0, 0, 0, unit);
        p.Coeffs = new List<Parameter>
        {
            new($"{key}.c0", value, fit, 0, 0, 0, unit),
            new($"{key}.c1", 0, false, 0, 0, 0, unit),
            new($"{key}.c2", 0, false, 0, 0, 0, unit),
        };
        p.EnsureLedCount(ledCount);
        return p;
    }

    /// <summary>Value at LED <paramref name="led"/> (peak <paramref name="lambdaNm"/>).</summary>
    public double Value(int led, double lambdaNm) => Mode switch
    {
        SpectralMode.PerLed => PerLed[led].Value,
        SpectralMode.Shared => Shared.Value,
        _ => Series(lambdaNm),
    };

    private double Series(double lambdaNm)
    {
        double x = RefNm / lambdaNm, v = 0, pw = 1;
        for (int k = 0; k <= Math.Min(Order, Coeffs.Count - 1); k++) { v += Coeffs[k].Value * pw; pw *= x; }
        return v;
    }

    /// <summary>Makes <see cref="PerLed"/> hold one parameter per LED (new ones copy the shared value and fit flag).</summary>
    public void EnsureLedCount(int ledCount)
    {
        while (PerLed.Count < ledCount)
            PerLed.Add(new Parameter($"{Key}@{PerLed.Count}", Shared.Value, Shared.Fit, Shared.Min, Shared.Max, 0, Unit));
        if (PerLed.Count > ledCount) PerLed.RemoveRange(ledCount, PerLed.Count - ledCount);
    }

    /// <summary>The parameters active in the current mode (what a fit may vary), with the LED each belongs to (-1 = all).</summary>
    public IEnumerable<(Parameter P, int Led)> Active()
    {
        switch (Mode)
        {
            case SpectralMode.PerLed:
                for (int i = 0; i < PerLed.Count; i++) yield return (PerLed[i], i);
                break;
            case SpectralMode.Shared:
                yield return (Shared, -1);
                break;
            default:
                for (int k = 0; k <= Math.Min(Order, Coeffs.Count - 1); k++) yield return (Coeffs[k], -1);
                break;
        }
    }

    /// <summary>Switches mode, carrying the current values over: per LED → shared takes the mean; shared or series → per
    /// LED takes the values at each LED; anything → series fits c0..cOrder to the per-LED values by least squares.</summary>
    public void SetMode(SpectralMode mode, double[] wavelengths)
    {
        if (mode == Mode) return;
        var current = wavelengths.Select((w, i) => Value(i, w)).ToArray();
        bool fit = Active().Any(a => a.P.Fit);
        switch (mode)
        {
            case SpectralMode.PerLed:
                for (int i = 0; i < PerLed.Count && i < current.Length; i++) { PerLed[i].Value = current[i]; PerLed[i].Fit = fit; }
                break;
            case SpectralMode.Shared:
                Shared.Value = current.Length > 0 ? current.Average() : Shared.Value;
                Shared.Fit = fit;
                break;
            default:
                FitSeries(wavelengths, current);
                for (int k = 0; k < Coeffs.Count; k++) Coeffs[k].Fit = fit && k <= Order;
                break;
        }
        Mode = mode;
    }

    /// <summary>Least-squares c0..cOrder through (λref/λ_i, v_i).</summary>
    public void FitSeries(double[] wavelengths, double[] values)
    {
        int m = Math.Min(Order, Math.Max(0, values.Length - 1)) + 1;
        var a = new double[m, m + 1];
        for (int i = 0; i < values.Length; i++)
        {
            double x = RefNm / wavelengths[i];
            for (int r = 0; r < m; r++)
            {
                for (int c = 0; c < m; c++) a[r, c] += Math.Pow(x, r + c);
                a[r, m] += Math.Pow(x, r) * values[i];
            }
        }
        for (int c = 0; c < m; c++)
        {
            int piv = c;
            for (int r = c + 1; r < m; r++) if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c])) piv = r;
            for (int k = 0; k <= m; k++) (a[c, k], a[piv, k]) = (a[piv, k], a[c, k]);
            if (a[c, c] == 0) continue;
            for (int r = 0; r < m; r++)
            {
                if (r == c) continue;
                double f = a[r, c] / a[c, c];
                for (int k = c; k <= m; k++) a[r, k] -= f * a[c, k];
            }
        }
        for (int k = 0; k < Coeffs.Count; k++) Coeffs[k].Value = k < m && a[k, k] != 0 ? a[k, m] / a[k, k] : 0;
    }

    /// <summary>FS-1's starting value and fit flag in every mode.</summary>
    public void Reset()
    {
        foreach (var p in PerLed) { p.Value = Default; p.Fit = DefaultFit; }
        Shared.Value = Default; Shared.Fit = DefaultFit;
        Coeffs[0].Value = Default; Coeffs[0].Fit = DefaultFit;
        for (int k = 1; k < Coeffs.Count; k++) { Coeffs[k].Value = 0; Coeffs[k].Fit = false; }
    }
}
