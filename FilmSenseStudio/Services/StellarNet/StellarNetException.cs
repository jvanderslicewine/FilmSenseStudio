#nullable enable
using System;

namespace FilmSenseStudio.Services.StellarNet;

/// <summary>StellarNet SDK failure classes: the SDK's DevError codes plus the two conditions the
/// SDK cannot report itself (its own DLL missing, or a non-x64 process).</summary>
public enum StellarNetError
{
    SdkMissing,          // StellarNetAPI_windows_x64.dll / libusb-1.0.dll not found (or wrong arch)
    DeviceNotFound,      // -12, or get_device returned NULL
    NullHandle = -1,
    InvalidArg = -2,
    Timeout = -3,
    UsbFailure = -4,
    AllocFailure = -5,
    EepromFailure = -6,
    OutOfRange = -7,
    Unsupported = -8,
    Unknown = -9,
}

/// <summary>
/// Hard failure of the StellarNet spectrometer path. Factory Setup NEVER degrades gracefully or
/// substitutes simulated spectra — a technician must see exactly what is broken and how to fix
/// it, so <see cref="UserMessage"/> carries the full remedy text for the error dialog.
/// </summary>
public sealed class StellarNetException : Exception
{
    public StellarNetError Error { get; }

    public StellarNetException(StellarNetError error, string detail)
        : base($"StellarNet: {error} — {detail}")
    {
        Error = error;
    }

    public static StellarNetException FromCode(int code, string operation)
    {
        var err = code switch
        {
            -12 => StellarNetError.DeviceNotFound,
            >= -9 and <= -1 => (StellarNetError)code,
            _ => StellarNetError.Unknown,
        };
        return new StellarNetException(err, $"{operation} returned {code}");
    }

    /// <summary>Full remedy text for the technician-facing error dialog.</summary>
    public string UserMessage => Error switch
    {
        StellarNetError.SdkMissing =>
            "The StellarNet SDK could not be loaded.\n\n" +
            $"Detail: {InnerDetail}\n\n" +
            "Fix: make sure StellarNetAPI_windows_x64.dll and libusb-1.0.dll are present in the " +
            "application's StellarNet folder (they ship with the app; a repair/reinstall restores " +
            "them), and that this is the x64 build of FS Studio.",
        StellarNetError.DeviceNotFound =>
            "No StellarNet spectrometer was found.\n\n" +
            "Fix: check the USB cable, then verify Device Manager shows " +
            "\"libusb-win32 devices → StellarNet Python USB Driver\". If it shows a SpectraWiz " +
            "device instead, run StellarNet-Driver-Switcher.exe (in the StellarNetTools folder) and " +
            "select the StellarPro / Python driver — Windows cannot run both drivers at once.",
        StellarNetError.Timeout or StellarNetError.UsbFailure =>
            $"The spectrometer stopped responding ({Error}).\n\nDetail: {InnerDetail}\n\n" +
            "Fix: reseat the USB cable and press Retry. If it persists, power-cycle the spectrometer.",
        _ =>
            $"The spectrometer reported an error ({Error}).\n\nDetail: {InnerDetail}",
    };

    private string InnerDetail
    {
        get
        {
            int i = Message.IndexOf('—');
            return i >= 0 && i + 2 <= Message.Length ? Message[(i + 2)..] : Message;
        }
    }
}
