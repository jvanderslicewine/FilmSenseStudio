#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FilmSenseStudio.Services.StellarNet;

/// <summary>
/// A spectrum source for the wavelength-calibration tool — the REAL StellarNet spectrometer
/// (<see cref="StellarNetSpectrometer"/>). Hardware failures hard-error; there is no simulated
/// fallback.
/// </summary>
public interface ISpectrumSource : IDisposable
{
    string SerialNumber { get; }
    string DeviceId { get; }
    string SdkVersion { get; }
    int PixelCount { get; }

    /// <summary>Wavelength-calibration coefficients C1..C4 (λ(p) = C1·p + C2·p² + C3 + C4·p³).</summary>
    double[] Coefficients { get; }

    /// <summary>Per-pixel wavelength axis in nm.</summary>
    double[] WavelengthAxis { get; }

    Task ApplySettingsAsync(uint intTimeMs, uint scansAvg, byte smooth, byte xtiming, bool tempComp,
        CancellationToken ct = default);

    Task<double[]> AcquireAsync(CancellationToken ct = default);
}
