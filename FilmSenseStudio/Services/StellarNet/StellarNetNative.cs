#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace FilmSenseStudio.Services.StellarNet;

/// <summary>
/// Raw P/Invoke surface of the StellarNet Universal SDK (StellarNetAPI_windows_x64.dll).
/// Signatures follow the SDK's own C# example loader (UniversalSDK example_csharp-dotnet);
/// x64 has a unified calling convention (the SDK header defines DLL_CALL empty under _WIN64).
///
/// The DLL is resolved from &lt;install&gt;\StellarNet\ via a DllImportResolver — NOT the SDK's
/// documented "working directory or PATH": FS Studio is MSIX-packaged, and a packaged app's
/// working directory is not its install directory. NativeLibrary.Load with an absolute path uses
/// the altered search path, so libusb-1.0.dll sitting beside the API DLL resolves as well.
///
/// const char* returns are IntPtr (Marshal.PtrToStringAnsi) — a string return type would make
/// the marshaller free SDK-owned memory.
/// </summary>
internal static class StellarNetNative
{
    internal const string Lib = "StellarNetAPI_windows_x64";

    /// <summary>Absolute folder the SDK DLLs must live in (shown verbatim in error text).</summary>
    internal static string SdkFolder => Path.Combine(AppContext.BaseDirectory, "StellarNet");

    static StellarNetNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(StellarNetNative).Assembly, (name, _, _) =>
        {
            if (name != Lib) return IntPtr.Zero;
            string full = Path.Combine(SdkFolder, Lib + ".dll");
            if (!File.Exists(full))
                throw new StellarNetException(StellarNetError.SdkMissing, $"{full} not found");
            return NativeLibrary.Load(full);
        });
    }

    // ---- device management ----
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr get_device(byte channel);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int total_device_count();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int is_device_connected(IntPtr dev);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int close_device(IntPtr dev);

    // ---- device information ----
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern ushort getPixelCount(IntPtr dev);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr getSerialNumber(IntPtr dev);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr getFullDeviceID(IntPtr dev);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int getCoeffs_array(IntPtr dev, [Out] double[] coeffs4);

    // ---- acquisition ----
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int getSpectrum_X(IntPtr dev, [Out] double[] x);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int getSpectrum_Y(IntPtr dev, [Out] double[] y);

    // ---- configuration ----
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int setParams(IntPtr dev, uint inttime, uint scansavg, byte smooth,
        byte xtiming, byte tempComp, byte clear);

    // ---- version ----
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr get_version();
}
