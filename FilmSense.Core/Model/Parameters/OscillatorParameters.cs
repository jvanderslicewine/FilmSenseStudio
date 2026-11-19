#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FilmSenseStudio.Model.Context;
using FilmSenseStudio.Model.Oscillators;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>An oscillator layer's parameters: the real background and the list of oscillators.</summary>
public sealed class OscillatorParameters : ParameterOwner
{
    public OscillatorParameters() : this(new UniversalBackground(), new List<OscillatorBase>()) { }

    public OscillatorParameters(UniversalBackground background, List<OscillatorBase> oscillators)
    {
        ArgumentNullException.ThrowIfNull(background);
        ArgumentNullException.ThrowIfNull(oscillators);
        (Background, Oscillators) = (background, oscillators);
    }

    public UniversalBackground Background { get; }
    public List<OscillatorBase> Oscillators { get; }

    /// <summary>Every parameter with its editor group: the background's four, then each oscillator's.</summary>
    public IEnumerable<(string Group, Parameter Param)> EnumerateAllParameters()
    {
        foreach (var p in BackgroundParameters()) yield return ("Background", p);
        int number = 0;
        foreach (var osc in Oscillators)
        {
            string group = $"Oscillator #{++number} ({osc.Label})";
            foreach (var p in osc.Parameters) yield return (group, p);
        }
    }

    [JsonIgnore]
    public override IReadOnlyList<Parameter> Parameters
    {
        get
        {
            var all = new List<Parameter>(BackgroundParameters());
            foreach (var osc in Oscillators) all.AddRange(osc.Parameters);
            return all;
        }
    }

    public OscillatorParameters DeepClone() =>
        new(Background.DeepClone<UniversalBackground>(), Oscillators.Select(o => o.DeepClone<OscillatorBase>()).ToList());

    private Parameter[] BackgroundParameters() => new[] { Background.Einf, Background.UVAmp, Background.UVEn, Background.IRAmp };
}

/// <summary>
/// Dispersion from a sum of oscillators on a real background: ε = Δε₁(background) + Σ Δε(oscillator), evaluated at
/// E = 1240/λ eV; N = √ε on the branch with k ≥ 0 (N = n − ik).
/// </summary>
public sealed class OscillatorModel : IMaterialModel
{
    public OscillatorModel(OscillatorParameters @params)
    {
        Params = @params ?? new OscillatorParameters();
    }

    // Member order is the JSON field order of saved models; keep it.
    [JsonProperty("Params")]
    public OscillatorParameters Params { get; set; } = new();

    public MaterialType MaterialType => MaterialType.Oscillator;
    public string DisplayName => "Oscillator";
    public bool HasEditableParameters => true;

    public (double[] n, double[] k, Complex[] N) CalculateOpticalConstants(double[] wavelengths, IOpticalContext ctx = null)
    {
        int count = wavelengths.Length;
        var n = new double[count];
        var k = new double[count];
        var N = new Complex[count];

        for (int i = 0; i < count; i++)
        {
            var index = RefractiveIndex(Permittivity(1240.0 / wavelengths[i]));
            (n[i], k[i], N[i]) = (index.Real, -index.Imaginary, index);
        }

        return (n, k, N);
    }

    /// <summary>ε = ε₁ − iε₂ at photon energy <paramref name="E"/> (eV): the background plus every enabled oscillator.</summary>
    private Complex Permittivity(double E)
    {
        double real = Params.Background.DeltaEps1(E), loss = 0.0;
        foreach (var osc in Params.Oscillators)
        {
            if (!osc.Enabled) continue;
            var (dReal, dLoss) = osc.EvaluateEpsilon(E);
            real += dReal;
            loss += dLoss;
        }
        return new Complex(real, -loss);
    }

    /// <summary>N = √ε on the branch with a non-positive imaginary part (k ≥ 0 in N = n − ik).</summary>
    private static Complex RefractiveIndex(Complex eps)
    {
        Complex root = Complex.Sqrt(eps);
        return root.Imaginary > 0 ? Complex.Conjugate(root) : root;
    }
}
