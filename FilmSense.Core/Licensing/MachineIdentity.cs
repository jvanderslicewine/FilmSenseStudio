using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace FilmSense.Licensing;

/// <summary>This computer's ids from one read, so the id and its source never disagree (licensing spec §8.4).</summary>
/// <param name="OperatingSystemId">m1 from the operating system's machine id; null when it can't be read.</param>
/// <param name="HostNameId">The id made from the computer's name; null when the name can't be read.</param>
internal readonly record struct MachineIds(string? OperatingSystemId, string? HostNameId)
{
    /// <summary>This computer's id: the operating system's, else the host-name fallback; null when neither can be read.</summary>
    public string? Id => OperatingSystemId ?? HostNameId;

    /// <summary>"os", or "fallback" when the operating system's id can't be read.</summary>
    public string Source => OperatingSystemId != null ? "os" : "fallback";

    /// <summary>The id the v1 SDK computes here (its m1 on Windows and macOS, the host-name id on Linux); v1 files bound
    /// to it stay valid.</summary>
    public string? LegacyId => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? Id : HostNameId;
}

/// <summary>
/// This computer's license id m1, "FS-" + 20 hex digits (licensing spec §8.4): the first 10 bytes of SHA-256 over
/// "FilmSense machine id v1|" + the operating system's machine id, trimmed and uppercased. The id comes from the
/// installation's MachineGuid (Windows), the hardware IOPlatformUUID (macOS) or /etc/machine-id, then
/// /var/lib/dbus/machine-id (Linux). The formula is the v1 SDK's (FilmSense.Sdk/Licensing/MachineIdentity.cs), so
/// machine-bound licenses keep matching; the raw id never leaves the computer.
/// <para>A successful read is kept for the life of the process. A failed one (ioreg can be slow on a busy Mac) is tried
/// again at most once per <see cref="RetryAfterFailure"/>, so one bad moment doesn't last the whole session, and a read
/// that hangs costs its caller at most <see cref="ReadTimeout"/>; while it still hangs no second read starts. Nothing
/// here throws.</para>
/// </summary>
internal static class MachineIdentity
{
    private const string Prefix = "FilmSense machine id v1|";

    /// <summary>How long ioreg may run before it is killed: a busy Mac can take several seconds to answer.</summary>
    internal static readonly TimeSpan IoregTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long one read of the operating system's id may take in all (ioreg's timeout plus time to stop it). A
    /// reader still running then is left on its own background thread and the read counts as failed.</summary>
    internal static readonly TimeSpan ReadTimeout = IoregTimeout + TimeSpan.FromSeconds(2);

    /// <summary>How long a failed read is remembered before the next caller reads again.</summary>
    internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(60);

    // the readers, clock and timeout are fields only so tests can replace them (UseForTesting); _osId is set only by a
    // successful read, _failedAt (a _clock timestamp, monotonic) by a failed one, _abandoned by a read that outlived its
    // timeout; all writes hold Gate
    private static readonly object Gate = new();
    private static Func<string?> _readOperatingSystemId = ReadOperatingSystemId;
    private static Func<string?> _readHostName = () => Environment.MachineName;
    private static TimeProvider _clock = TimeProvider.System;
    private static TimeSpan _timeout = ReadTimeout;
    private static string? _osId;
    private static long? _failedAt;
    private static PendingRead? _abandoned;

    /// <summary>m1 for a raw machine id: "TEST-GUID-1234" gives "FS-7AED32C17F636AF012DA".</summary>
    public static string FromRaw(string raw)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Prefix + raw.Trim().ToUpperInvariant()));
        return "FS-" + Convert.ToHexString(hash, 0, 10);
    }

    /// <summary>m1 from the operating system's machine id; null when that can't be read. After a failure the next read
    /// waits <see cref="RetryAfterFailure"/>; callers meanwhile get null at once.</summary>
    public static string? OperatingSystemId
    {
        get
        {
            if (Volatile.Read(ref _osId) is { } cached) return cached;
            // one reader at a time: a caller that waits here while a read hangs gets that read's failure when it ends,
            // so no caller waits much past the read timeout
            lock (Gate)
            {
                if (_osId != null) return _osId;
                if (_failedAt is { } failedAt && _clock.GetElapsedTime(failedAt) < RetryAfterFailure) return null;
                if (ReadRaw() is { } raw && !string.IsNullOrWhiteSpace(raw))
                {
                    _failedAt = null;
                    Volatile.Write(ref _osId, FromRaw(raw));
                    return _osId;
                }
                _failedAt = _clock.GetTimestamp();
                return null;
            }
        }
    }

    /// <summary>The id made from the computer's name: the v1 SDK's fallback, and its only id on Linux; null when the name
    /// can't be read. It can validate only v1 files.</summary>
    public static string? HostNameId
    {
        get
        {
            try { return Volatile.Read(ref _readHostName)() is { } name ? FromRaw(name) : null; }
            catch (Exception) { return null; }   // Environment.MachineName throws when the name can't be obtained
        }
    }

    /// <summary>This computer's ids, read together: <see cref="MachineIds.Id"/> and <see cref="MachineIds.Source"/>
    /// always describe the same read.</summary>
    public static MachineIds Snapshot => new(OperatingSystemId, HostNameId);

    /// <summary>This computer's id: the operating system's, else the host-name fallback; null when neither can be read.
    /// Use <see cref="Snapshot"/> to know which it is.</summary>
    public static string? Current => Snapshot.Id;

    /// <summary>The id the v1 SDK computes here (its m1 on Windows and macOS, the host-name id on Linux); v1 files bound
    /// to it stay valid. Null when it can't be read.</summary>
    public static string? LegacyId => Snapshot.LegacyId;

    /// <summary>Reads the ids with a test's readers, clock and read timeout, starting from an empty cache, until the
    /// returned scope is disposed; the real readers and the cache as it was come back then. Product code never calls
    /// this.</summary>
    internal static IDisposable UseForTesting(Func<string?> readOperatingSystemId, Func<string?>? readHostName = null,
                                              TimeProvider? clock = null, TimeSpan? timeout = null)
    {
        lock (Gate)
        {
            var saved = (_readOperatingSystemId, _readHostName, _clock, _timeout, _osId, _failedAt, _abandoned);
            _readOperatingSystemId = readOperatingSystemId;
            _readHostName = readHostName ?? _readHostName;
            _clock = clock ?? TimeProvider.System;
            _timeout = timeout ?? ReadTimeout;
            _osId = null;
            _failedAt = null;
            _abandoned = null;
            return new Restore(() =>
            {
                lock (Gate) (_readOperatingSystemId, _readHostName, _clock, _timeout, _osId, _failedAt, _abandoned) = saved;
            });
        }
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) restore();
        }
    }

    // under Gate. The read runs on its own background thread, so a reader that hangs (ioreg on a stalled Mac, a stuck
    // mount) costs the caller at most the timeout and never keeps the process alive. A read that outlives its timeout is
    // kept: while it still runs no second reader starts (a reader that never returns costs one thread, not one per
    // retry), and an id it finds late is used by the next attempt without reading again.
    private static string? ReadRaw()
    {
        if (_abandoned is { } earlier)
        {
            if (!earlier.Join(TimeSpan.Zero)) return null;
            _abandoned = null;
            if (earlier.Result is { } late && !string.IsNullOrWhiteSpace(late)) return late;
        }
        var read = new PendingRead(_readOperatingSystemId);
        if (!read.TryStart()) return null;   // no thread to read on: a failed read, tried again later
        if (read.Join(_timeout)) return read.Result;
        _abandoned = read;
        return null;
    }

    /// <summary>One read of the operating system's id, on its own background thread.</summary>
    private sealed class PendingRead
    {
        private readonly Thread _thread;
        private string? _result;

        public PendingRead(Func<string?> read) => _thread = new Thread(() =>
        {
            try { _result = read(); }
            catch { /* no id */ }
        })
        {
            IsBackground = true,
            Name = "FilmSense machine id",
        };

        /// <summary>What the read found; valid only after <see cref="Join"/> has returned true (Join orders the
        /// read thread's write before this read).</summary>
        public string? Result => _result;

        public bool TryStart()
        {
            try
            {
                _thread.Start();
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Waits up to <paramref name="timeout"/> for the read to end; true when it has.</summary>
        public bool Join(TimeSpan timeout) => _thread.Join(timeout);
    }

    private static string? ReadOperatingSystemId()
    {
        string? raw = OperatingSystem.IsWindows() ? WindowsMachineGuid()
            : OperatingSystem.IsMacOS() ? MacPlatformUuid()
            : OperatingSystem.IsLinux() ? LinuxMachineId()
            : null;
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    private static string? WindowsMachineGuid()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid") as string;
        }
        catch { return null; }
    }

    // ioreg's output is read while it runs, and it is killed after IoregTimeout
    private static string? MacPlatformUuid()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("/usr/sbin/ioreg", "-rd1 -c IOPlatformExpertDevice")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (p == null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(IoregTimeout))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return null;
            }
            if (!output.Wait(1000)) return null;
            foreach (var line in output.Result.Split('\n'))
                if (line.Contains("\"IOPlatformUUID\"", StringComparison.Ordinal))
                    return line.Split('"', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(s => s.Trim().Length > 8)?.Trim();
        }
        catch { /* no id */ }
        return null;
    }

    private static string? LinuxMachineId()
    {
        foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            try
            {
                if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } id) return id;
            }
            catch { /* try the next */ }
        }
        return null;
    }
}
