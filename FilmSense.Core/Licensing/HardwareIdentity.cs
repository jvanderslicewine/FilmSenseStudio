using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FilmSense.Licensing;

/// <summary>
/// This computer's hardware id h1 (licensing spec §8.4), Windows only: null on macOS and Linux.
/// <list type="number">
/// <item>The SMBIOS type-1 (System Information) UUID, read with GetSystemFirmwareTable('RSMB'); only when that read
/// fails, the UUID Windows recorded in HKLM\SYSTEM\HardwareConfig, value LastConfig.</item>
/// <item>Written as RFC 4122 text (lowercase) in the SMBIOS 2.6 byte order, the first three fields little-endian.</item>
/// <item>Null when the UUID is a placeholder in either byte order: all zeros, all F, any one digit repeated, or
/// 03000200-0400-0500-0006-000700080009 (so also its swapped form).</item>
/// <item>h1 = "FS-" + the uppercase hex of the first 10 bytes of SHA-256 over "FilmSense hardware id v1|" + that text.</item>
/// </list>
/// Read once per process (the hardware doesn't change while a program runs). Nothing here throws. The raw UUID never
/// leaves the computer.
/// </summary>
internal static class HardwareIdentity
{
    private const string Prefix = "FilmSense hardware id v1|";
    /// <summary>A UUID some firmware ships in place of a real one (in the SMBIOS 2.6 byte order).</summary>
    internal const string KnownPlaceholder = "03000200-0400-0500-0006-000700080009";
    private const uint Rsmb = ('R' << 24) | ('S' << 16) | ('M' << 8) | 'B';

    private static readonly Lazy<string?> Cached = new(ReadThisComputer, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>This computer's h1; null on macOS and Linux, and on Windows when no real UUID can be read.</summary>
    public static string? Current => Cached.Value;

    /// <summary>h1 for the 16 UUID bytes of an SMBIOS type-1 structure, in the order the firmware stores them; null when
    /// they are a placeholder (or not 16 bytes).</summary>
    public static string? FromSmbiosBytes(ReadOnlySpan<byte> uuid) => Normalize(uuid) is { } text ? FromUuid(text) : null;

    /// <summary>The RFC 4122 text (lowercase) of 16 SMBIOS UUID bytes read in the SMBIOS 2.6 byte order; null when the
    /// bytes are a placeholder in either byte order, or not 16 bytes.</summary>
    public static string? Normalize(ReadOnlySpan<byte> uuid)
    {
        if (uuid.Length != 16) return null;
        string smbios26 = new Guid(uuid, bigEndian: false).ToString("D");   // first three fields little-endian
        string asStored = new Guid(uuid, bigEndian: true).ToString("D");    // the bytes as they are
        return IsPlaceholder(smbios26) || IsPlaceholder(asStored) ? null : smbios26;
    }

    /// <summary>The normalized text of a UUID written as Windows writes the SMBIOS UUID (the registry fallback: the SMBIOS
    /// 2.6 order, with or without braces, any case); null when it isn't a UUID or is a placeholder.</summary>
    public static string? NormalizeText(string? text)
    {
        if (!Guid.TryParse(text?.Trim(), out var guid)) return null;
        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes, bigEndian: false, out _);   // back to the bytes as SMBIOS 2.6 stores them
        return Normalize(bytes);
    }

    /// <summary>h1 for a normalized UUID text.</summary>
    public static string FromUuid(string normalizedText) =>
        "FS-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Prefix + normalizedText)), 0, 10);

    /// <summary>Whether a UUID text ("xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx", lowercase) is a placeholder: the known one, or
    /// one hex digit repeated 32 times (all zeros and all F among them).</summary>
    internal static bool IsPlaceholder(string text)
    {
        if (text == KnownPlaceholder) return true;
        char first = text[0];
        foreach (char c in text)
            if (c != '-' && c != first) return false;
        return true;
    }

    /// <summary>The UUID bytes of the first SMBIOS type-1 structure in a GetSystemFirmwareTable('RSMB') buffer (the
    /// RawSMBIOSData header, 8 bytes, then the structure table); null when there is none or the buffer is cut short.</summary>
    internal static byte[]? SmbiosUuid(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 8) return null;
        long declared = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(4, 4));
        int end = (int)Math.Min(raw.Length, 8 + declared);
        int p = 8;
        while (p + 4 <= end)
        {
            byte type = raw[p], length = raw[p + 1];
            if (length < 4) return null;                          // a broken table
            if (type == 1)   // the UUID is at offset 8, in structures of SMBIOS 2.1 and later (length 0x19 or more)
                return length >= 0x19 && p + 8 + 16 <= end ? raw.Slice(p + 8, 16).ToArray() : null;
            if (type == 127) return null;                         // end of table
            int q = p + length;                                   // the strings that follow: up to a double NUL
            while (q + 1 < end && (raw[q] != 0 || raw[q + 1] != 0)) q++;
            p = q + 2;
        }
        return null;
    }

    private static string? ReadThisComputer()
    {
        if (!OperatingSystem.IsWindows()) return null;
        // a firmware table that reads gives the answer, placeholder (null) included; only a failed read falls back to the
        // registry, which holds the same UUID as Windows saw it
        try
        {
            if (FirmwareTable() is { } table && SmbiosUuid(table) is { } uuid) return FromSmbiosBytes(uuid);
        }
        catch (Exception) { /* no firmware table: try the registry */ }
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\HardwareConfig");
            return NormalizeText(key?.GetValue("LastConfig") as string) is { } text ? FromUuid(text) : null;
        }
        catch (Exception) { return null; }
    }

    private static byte[]? FirmwareTable()
    {
        if (!OperatingSystem.IsWindows()) return null;
        uint size = GetSystemFirmwareTable(Rsmb, 0, null, 0);
        if (size is 0 or > 1 << 20) return null;
        var buffer = new byte[size];
        uint read = GetSystemFirmwareTable(Rsmb, 0, buffer, size);
        return read == 0 || read > size ? null : buffer.AsSpan(0, (int)read).ToArray();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint firmwareTableProviderSignature, uint firmwareTableId, byte[]? buffer, uint bufferSize);
}
