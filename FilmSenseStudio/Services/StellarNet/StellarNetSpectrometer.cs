#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FilmSenseStudio.Services.StellarNet;

/// <summary>
/// A connected StellarNet spectrometer. The ONLY public surface over the SDK: open with
/// <see cref="Open"/> (throws <see cref="StellarNetException"/> — never returns a dead object,
/// never simulates), acquire with <see cref="AcquireAsync"/>, configure with
/// <see cref="ApplySettingsAsync"/>, and Dispose when the tool page unloads.
///
/// Threading: the SDK's thread safety is undocumented, so EVERY native call is serialized
/// through one SemaphoreSlim and executed on the thread pool. A native acquisition cannot be
/// interrupted mid-call — cancellation takes effect between calls, so Dispose/Cleanup may wait
/// up to one integration × scans period (≈300 ms at FS-8 defaults). That wait is by design; do
/// not "fix" it by abandoning the thread. Dispose calls close_device only — shutdown_usb tears
/// down the whole libusb context with undocumented re-init behavior, so global cleanup is left
/// to process exit.
/// </summary>
public sealed class StellarNetSpectrometer : ISpectrumSource
{
    private readonly IntPtr _dev;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly double[] _yBuffer;
    private bool _disposed;

    public string SerialNumber { get; }
    public string DeviceId { get; }
    public string SdkVersion { get; }
    public int PixelCount { get; }

    /// <summary>Wavelength-calibration coefficients C1..C4 from the device EEPROM
    /// (λ(p) = C1·p + C2·p² + C3 + C4·p³, SpectraWiz convention).</summary>
    public double[] Coefficients { get; }

    /// <summary>Per-pixel wavelength axis in nm, read once from getSpectrum_X at open.</summary>
    public double[] WavelengthAxis { get; }

    private StellarNetSpectrometer(IntPtr dev, string serial, string id, string version,
        int pixels, double[] coeffs, double[] axis)
    {
        _dev = dev;
        SerialNumber = serial;
        DeviceId = id;
        SdkVersion = version;
        PixelCount = pixels;
        Coefficients = coeffs;
        WavelengthAxis = axis;
        _yBuffer = new double[pixels];
    }

    /// <summary>Opens spectrometer <paramref name="channel"/>. Throws on ANY failure with a
    /// technician-actionable message; never returns null and never falls back to simulation.</summary>
    public static StellarNetSpectrometer Open(byte channel = 0)
        => TryOpen(channel) ?? throw new StellarNetException(StellarNetError.DeviceNotFound,
            $"get_device({channel}) returned NULL (0 device(s) enumerated)");

    /// <summary>
    /// Like <see cref="Open"/>, except that "no spectrometer connected" — the SDK enumerating ZERO
    /// devices — is an EXPECTED outcome and returns null instead of throwing, so a caller can idle
    /// (and offer a Retry) without raising a hardware error. Every other failure still throws: SDK
    /// missing / wrong architecture, a device that is present but will not open, bad pixel or
    /// coefficient reads. Never falls back to simulation.
    /// </summary>
    public static StellarNetSpectrometer TryOpen(byte channel = 0)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new StellarNetException(StellarNetError.SdkMissing,
                "the StellarNet SDK is x64-only; run the x64 build of FS Studio");

        IntPtr dev;
        try
        {
            dev = StellarNetNative.get_device(channel);
        }
        catch (DllNotFoundException ex)
        {
            // libusb-1.0.dll missing beside the API DLL surfaces here.
            throw new StellarNetException(StellarNetError.SdkMissing,
                $"a required DLL failed to load from {StellarNetNative.SdkFolder} ({ex.Message})");
        }

        if (dev == IntPtr.Zero)
        {
            int count = StellarNetNative.total_device_count();
            if (count == 0) return null;   // nothing plugged in: a normal state, not a fault

            // A device IS enumerated but this channel won't open — that is a real problem.
            throw new StellarNetException(StellarNetError.DeviceNotFound,
                $"get_device({channel}) returned NULL ({count} device(s) enumerated)");
        }

        try
        {
            string serial = Marshal.PtrToStringAnsi(StellarNetNative.getSerialNumber(dev)) ?? "?";
            string id = Marshal.PtrToStringAnsi(StellarNetNative.getFullDeviceID(dev)) ?? "?";
            string version = Marshal.PtrToStringAnsi(StellarNetNative.get_version()) ?? "?";

            int pixels = StellarNetNative.getPixelCount(dev);
            if (pixels <= 0 || pixels > 65535)
                throw new StellarNetException(StellarNetError.Unknown, $"getPixelCount returned {pixels}");

            var coeffs = new double[4];
            int rc = StellarNetNative.getCoeffs_array(dev, coeffs);
            if (rc != 0) throw StellarNetException.FromCode(rc, "getCoeffs_array");

            var axis = new double[pixels];
            rc = StellarNetNative.getSpectrum_X(dev, axis);
            if (rc != 0) throw StellarNetException.FromCode(rc, "getSpectrum_X");

            return new StellarNetSpectrometer(dev, serial, id, version, pixels, coeffs, axis);
        }
        catch
        {
            StellarNetNative.close_device(dev);
            throw;
        }
    }

    /// <summary>Applies acquisition settings in one setParams call with clear=1 (the SDK-recommended
    /// way to guarantee the next spectrum reflects the new settings; the first acquisition after
    /// this takes integration × scans to fill).</summary>
    public async Task ApplySettingsAsync(uint intTimeMs, uint scansAvg, byte smooth, byte xtiming,
        bool tempComp, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            int rc = await Task.Run(
                () => StellarNetNative.setParams(_dev, intTimeMs, scansAvg, smooth, xtiming,
                    (byte)(tempComp ? 1 : 0), 1), ct).ConfigureAwait(false);
            if (rc != 0) throw StellarNetException.FromCode(rc, "setParams");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Acquires one intensity spectrum (counts per pixel). Returns a fresh array each
    /// call (the caller may hold it across further acquisitions).</summary>
    public async Task<double[]> AcquireAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            int rc = await Task.Run(() => StellarNetNative.getSpectrum_Y(_dev, _yBuffer), ct)
                .ConfigureAwait(false);
            if (rc != 0) throw StellarNetException.FromCode(rc, "getSpectrum_Y");
            return (double[])_yBuffer.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new StellarNetException(StellarNetError.NullHandle, "spectrometer already closed");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _gate.Wait();   // never race an in-flight native call (bounded by one acquisition)
        try
        {
            if (_disposed) return;
            _disposed = true;
            StellarNetNative.close_device(_dev);
        }
        finally
        {
            _gate.Release();
        }
    }
}
