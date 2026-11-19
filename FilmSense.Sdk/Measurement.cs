using FilmSense.Sdk.Licensing;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Optimization;

namespace FilmSense.Sdk;

/// <summary>An ellipsometry measurement (a Film Sense data file): wavelengths, angle(s) of incidence and N, C, S.</summary>
public sealed class Measurement
{
    internal EllipsometryData Data { get; }

    private Measurement(EllipsometryData data, string? path)
    {
        Data = data;
        FilePath = path;
    }

    /// <summary>A measurement from engine data (projects); files without LED shapes get the instrument's standard ones.</summary>
    internal static Measurement FromData(EllipsometryData data, string? path)
    {
        if (data.LedLineshapes == null || data.LedLineshapes.Count == 0)
            data.LedLineshapes = FsLedDefaults.LedsFor(isFs8: data.Wavelengths.Length == 8);
        return new Measurement(data, path);
    }

    /// <summary>Opens a Film Sense data file (.fs, or the instrument's text export).</summary>
    public static Measurement Open(string path)
    {
        Guard.Enter();
        var data = FsDataParser.Open(path) ?? throw new InvalidDataException($"Not a Film Sense data file: {path}");
        return FromData(data, path);
    }

    /// <summary>
    /// Data simulated from a model, as FS Studio's Simulate data: the model's N, C, S (and depolarization) at the
    /// instrument's LEDs, with their bandwidths, at the given angles of incidence (65° when none are given). No noise.
    /// </summary>
    /// <param name="model">The model to simulate.</param>
    /// <param name="instrument">"FS-8" (8 LEDs) or "FS-4" (4 LEDs).</param>
    /// <param name="angles">Angles of incidence, degrees.</param>
    public static Measurement Simulate(FilmModel model, string instrument = "FS-8", params double[] angles)
    {
        Guard.Enter();
        bool fs8 = instrument.Replace("-", "").Trim().ToUpperInvariant() switch
        {
            "FS8" => true,
            "FS4" => false,
            _ => throw new ArgumentException("The instrument is \"FS-8\" or \"FS-4\".", nameof(instrument)),
        };
        var leds = FsLedDefaults.LedsFor(fs8);
        return Simulate(model, leds.Select(l => l.P).ToArray(), leds, angles);
    }

    /// <summary>Data simulated from a model at any wavelengths (nm; monochromatic) and angles (65° when none are given).</summary>
    public static Measurement Simulate(FilmModel model, IReadOnlyList<double> wavelengthsNm, params double[] angles)
    {
        Guard.Enter();
        return Simulate(model, wavelengthsNm.ToArray(), null, angles);
    }

    private static Measurement Simulate(FilmModel model, double[] wavelengths, List<LedLineshape>? leds, double[] angles)
    {
        Guard.Enter();
        if (wavelengths.Length == 0) throw new ArgumentException("Simulation needs at least one wavelength.");
        if (angles.Length == 0) angles = new[] { 65.0 };
        var data = new EllipsometryData
        {
            Wavelengths = wavelengths,
            AnglesOfIncidence = angles.ToList(),
            SelectedAngles = angles.ToList(),
            LedLineshapes = leds,
        };
        var calc = new Optimize(data, model.Model, maxIter: 1).ComputeModel();
        foreach (var angle in angles)
        {
            var (psi, delta, n, c, s, depol) = calc[angle];
            data.Psi.Add(psi);
            data.Delta.Add(delta);
            data.N.Add(n);
            data.C.Add(c);
            data.S.Add(s);
            data.Depolarization.Add(depol);
        }
        return new Measurement(data, null);
    }

    /// <summary>A copy with Gaussian noise of <paramref name="sigma"/> added to N, C and S (0.001 is about an
    /// instrument's noise, RMSE ≈ 1); <paramref name="seed"/> makes it repeatable.</summary>
    public Measurement WithNoise(double sigma = 0.001, int? seed = null)
    {
        var rng = seed is { } s ? new Random(s) : new Random();
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
        List<double[]> Noisy(List<double[]> src) => src.Select(a => a.Select(v => v + sigma * Gauss()).ToArray()).ToList();
        var d = Data;
        var copy = new EllipsometryData
        {
            Wavelengths = d.Wavelengths.ToArray(),
            AnglesOfIncidence = d.AnglesOfIncidence.ToList(),
            SelectedAngles = d.SelectedAngles?.ToList() ?? d.AnglesOfIncidence.ToList(),
            LedLineshapes = d.LedLineshapes,
            Psi = d.Psi.Select(a => a.ToArray()).ToList(),
            Delta = d.Delta.Select(a => a.ToArray()).ToList(),
            N = Noisy(d.N), C = Noisy(d.C), S = Noisy(d.S),
            Depolarization = d.Depolarization.Select(a => a.ToArray()).ToList(),
        };
        return new Measurement(copy, FilePath);
    }

    /// <summary>
    /// Saves the measurement as a Film Sense data file (.fs) that FS Studio opens: LED shapes, then N, C, S and the
    /// degree of polarization. The instrument format holds one angle (the first). Stamped "Powered by Film Sense" on a
    /// line after the data (readers stop at the end of the data).
    /// </summary>
    public void Save(string path)
    {
        Guard.Enter();
        string text = DataWriter.ToFilmSenseData(Data);
        if (Attribution.FileStamp is { Length: > 0 } stamp) text += stamp + Environment.NewLine;
        File.WriteAllText(path, text);
    }

    /// <summary>The file it was opened from (null when simulated or built in code).</summary>
    public string? FilePath { get; }

    /// <summary>Measurement wavelengths, nm.</summary>
    public IReadOnlyList<double> Wavelengths => Data.Wavelengths;

    /// <summary>Angles of incidence, degrees (one per measured angle).</summary>
    public IReadOnlyList<double> AnglesOfIncidence => Data.AnglesOfIncidence;

    /// <summary>N, C and S at angle <paramref name="angleIndex"/>, one value per wavelength.</summary>
    public (double[] N, double[] C, double[] S) Ncs(int angleIndex = 0) =>
        (Data.N[angleIndex].ToArray(), Data.C[angleIndex].ToArray(), Data.S[angleIndex].ToArray());

    /// <summary>Depolarization (1 − degree of polarization) at angle <paramref name="angleIndex"/>, one value per
    /// wavelength (zeros when the file has none).</summary>
    public double[] Depolarization(int angleIndex = 0) =>
        angleIndex < Data.Depolarization.Count ? Data.Depolarization[angleIndex].ToArray() : new double[Data.Wavelengths.Length];
}
