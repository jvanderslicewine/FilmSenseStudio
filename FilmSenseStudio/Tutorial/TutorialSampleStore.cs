using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;

namespace FilmSenseStudio.Tutorial;

/// <summary>
/// Resolves tutorial sample files from the installed <c>Examples</c> folder
/// (shipped next to the app, same pattern as <c>layers</c>).
/// </summary>
public static class TutorialSampleStore
{
    public const string TransparentFilmRelativeDir = "TransparentFilm";
    public const string TransparentFilmFileName = "SiNx on Si.fs";

    /// <summary>True thickness (nm) of the tutorial SiNₓ film.</summary>
    public const double TargetThicknessNm = 105.0;

    /// <summary>True Cauchy A of the tutorial SiNₓ film.</summary>
    public const double TargetCauchyA = 1.78;

    /// <summary>Relative window (%) of target thickness before scroll steps advance.</summary>
    public const double ThicknessTolerancePercent = 20.0;

    /// <summary>Relative window (%) of target Cauchy A before scroll steps advance.</summary>
    public const double CauchyATolerancePercent = 10.0;

    /// <summary>Required relative Fit Diff drop to keep an added complexity term.</summary>
    public const double ComplexityImprovementFraction = 0.20;

    /// <summary>Max |Δλ| (nm) between measured and model Ψ-peak wavelengths to advance thickness coaching.</summary>
    public const double PeakWavelengthToleranceNm = 6.0;

    /// <summary>Max |ΔΨ| (deg) between measured and model Ψ-peak amplitudes to advance A coaching.</summary>
    public const double PeakAmplitudeToleranceDeg = 1.5;

    /// <summary>Installed Examples root: &lt;install&gt;\Examples</summary>
    public static string ExamplesRoot => Path.Combine(AppContext.BaseDirectory, "Examples");

    public static string TransparentFilmFolder => Path.Combine(ExamplesRoot, TransparentFilmRelativeDir);

    public static string TransparentFilmSamplePath => Path.Combine(TransparentFilmFolder, TransparentFilmFileName);

    /// <summary>Legacy name used by Options hint; same as <see cref="ExamplesRoot"/>.</summary>
    public static string TutorialsRoot => ExamplesRoot;

    /// <summary>Ensures the sample file exists on disk and returns its absolute path.</summary>
    public static Task<string> EnsureTransparentFilmSampleAsync()
    {
        string path = TransparentFilmSamplePath;
        if (File.Exists(path) && new FileInfo(path).Length > 32)
            return Task.FromResult(path);

        // Dev fallback only — the shipped Examples file should always be present in a real install.
        try
        {
            Directory.CreateDirectory(TransparentFilmFolder);
            File.WriteAllText(path, GenerateTransparentFilmSampleText());
            if (File.Exists(path) && new FileInfo(path).Length > 32)
                return Task.FromResult(path);
        }
        catch
        {
            // Install directory may be read-only when packaged.
        }

        throw new FileNotFoundException(
            $"Tutorial sample not found. Expected installed file:\n{path}",
            path);
    }

    public static bool IsSamplePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(TransparentFilmSamplePath),
                    StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch
        {
            // Fall through to file-name match.
        }

        return string.Equals(Path.GetFileName(path), TransparentFilmFileName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWithinPercent(double value, double target, double percent = 20.0)
    {
        if (!double.IsFinite(value) || !double.IsFinite(target) || target == 0)
            return false;
        double tol = Math.Abs(target) * (percent / 100.0);
        return Math.Abs(value - target) <= tol;
    }

    public static bool IsThicknessNearTarget(double value)
        => IsWithinPercent(value, TargetThicknessNm, ThicknessTolerancePercent);

    public static bool IsCauchyANearTarget(double value)
        => IsWithinPercent(value, TargetCauchyA, CauchyATolerancePercent);

    /// <summary>Finds the Ψ maximum (first AOI) and its wavelength (nm).</summary>
    public static bool TryFindPsiPeak(EllipsometryData? data, out double wavelengthNm, out double psiDeg)
    {
        wavelengthNm = double.NaN;
        psiDeg = double.NaN;
        if (data?.Wavelengths is not { Length: > 0 } wl || data.Psi.Count == 0)
            return false;

        double[] psi;
        try { psi = data.GetData("psi", 0); }
        catch { psi = data.Psi[0]; }
        if (psi is null || psi.Length == 0) return false;

        int best = -1;
        double bestVal = double.NegativeInfinity;
        int n = Math.Min(psi.Length, wl.Length);
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(psi[i])) continue;
            if (psi[i] > bestVal)
            {
                bestVal = psi[i];
                best = i;
            }
        }

        if (best < 0) return false;
        wavelengthNm = wl[best];
        psiDeg = bestVal;
        return true;
    }

    public static bool IsPsiPeakWavelengthAligned(EllipsometryData? measured, EllipsometryData? generated)
    {
        if (!TryFindPsiPeak(measured, out double wlM, out _)
            || !TryFindPsiPeak(generated, out double wlG, out _))
            return false;
        return Math.Abs(wlM - wlG) <= PeakWavelengthToleranceNm;
    }

    public static bool IsPsiPeakAmplitudeAligned(EllipsometryData? measured, EllipsometryData? generated)
    {
        if (!TryFindPsiPeak(measured, out _, out double psiM)
            || !TryFindPsiPeak(generated, out _, out double psiG))
            return false;
        return Math.Abs(psiM - psiG) <= PeakAmplitudeToleranceDeg;
    }

    /// <summary>Fallback synthesizer (SiNₓ-like Cauchy on Si) if the Examples file is missing in a dev build.</summary>
    public static string GenerateTransparentFilmSampleText()
    {
        var model = new ModelObject();

        string siPath = Path.Combine(AppContext.BaseDirectory, "layers", "Semiconductors", "Si.txt");
        IMaterialModel substrateMat;
        string substrateLabel;
        if (File.Exists(siPath))
        {
            (substrateMat, substrateLabel) = MaterialFileLoader.Load(siPath);
        }
        else
        {
            substrateMat = new CauchyModel(new CauchyParameters
            {
                A = new Parameter("A", 3.85, false, 0.5, 5.0, 0),
                B = new Parameter("B", 0.02, false, -0.05, 0.1),
                C = new Parameter("C", 0.0, false, 0, 0.05),
            });
            substrateLabel = "Si";
        }

        model.Layers.Add(LayerFactory.CreateSubstrate(substrateMat, substrateLabel));

        var filmParams = new CauchyParameters
        {
            A = new Parameter("A", TargetCauchyA, false, 0.5, 5.0, 0),
            B = new Parameter("B", 0.01, false, -0.05, 0.1),
            C = new Parameter("C", 0.0, false, 0, 0.05),
        };
        var film = LayerFactory.CreateFilm(new CauchyModel(filmParams), 0, "SiNx", thicknessNm: TargetThicknessNm);
        film.Thickness.Fit = false;
        model.Layers.Add(film);
        LayerFactory.RecalculateLayerIndices(model);

        var wavelengths = new double[51];
        for (int i = 0; i < wavelengths.Length; i++)
            wavelengths[i] = 400.0 + i * 10.0;
        var angles = new List<double> { 65.0 };

        var data = new EllipsometryData
        {
            Wavelengths = wavelengths,
            AnglesOfIncidence = new List<double>(angles),
            SelectedAngles = new List<double>(angles),
        };

        var calc = new Optimize(data, model, maxIter: 1).ComputeModel();
        var (psi, delta, nArr, cArr, sArr, dArr) = calc[65.0];
        data.Psi.Add(psi);
        data.Delta.Add(delta);
        data.N.Add(nArr);
        data.C.Add(cArr);
        data.S.Add(sArr);
        data.Depolarization.Add(dArr);

        return DataWriter.ToFilmSenseData(data);
    }
}
