using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FilmSense.Licensing;

/// <summary>
/// The writer lock of one computer's license state (licensing spec §8.5): the file state/{m1}/.lock, opened with
/// FileShare.None, so one writer at a time across every process of this user on this computer. Writers take it, re-read
/// every file they change, write and release it; readers never take it, and it is never held across a network call.
/// A writer that can't get it within 5 s gives up with <see cref="BusyMessage"/>. The lock file itself stays (it is
/// empty); only the open handle is the lock, so a process that dies releases it.
/// </summary>
internal sealed class FileLock : IDisposable
{
    /// <summary>How long a writer waits for the lock.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>What an interactive command says when the lock stays taken (spec §8.5; the CLI exits 1).</summary>
    public const string BusyMessage = "License files are busy; try again.";

    private FileStream? _stream;

    private FileLock(string path, FileStream stream)
    {
        Path = path;
        _stream = stream;
    }

    /// <summary>The lock file.</summary>
    public string Path { get; }

    /// <summary>Takes the lock at <paramref name="path"/> (creating its folder and the file when missing), waiting while
    /// another writer holds it. Null when it can't: <paramref name="error"/> is then <see cref="BusyMessage"/> after the
    /// timeout, or the "Couldn't save the license files" text when the folder can't be written at all.</summary>
    public static FileLock? TryAcquire(string path, out string? error, TimeSpan? timeout = null)
    {
        error = null;
        var limit = timeout ?? DefaultTimeout;
        var watch = Stopwatch.StartNew();
        int delay = 5;
        while (true)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                return new FileLock(path, stream);
            }
            catch (Exception ex) when (AtomicFile.IsBusy(ex))
            {
                var left = limit - watch.Elapsed;
                if (left <= TimeSpan.Zero)
                {
                    error = BusyMessage;
                    return null;
                }
                Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(delay, Math.Max(1, left.TotalMilliseconds))));
                delay = Math.Min(delay * 2, 100);
            }
            catch (Exception ex) when (AtomicFile.IsFileError(ex))
            {
                error = AtomicFile.SaveFailed(ex);
                return null;
            }
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
}

/// <summary>
/// How the license store writes and reads files (licensing spec §8.5):
/// <list type="bullet">
/// <item>a write goes to a temp file in the destination folder (".&lt;name&gt;.&lt;random&gt;.tmp"), is flushed to disk and
/// closed, then moved over the destination; the state file is swapped in with File.Replace, which keeps the previous
/// version as "&lt;name&gt;.bak". Loaders ignore *.tmp. A failed write deletes its temp and leaves the old file as it was,
/// except a state swap that stopped halfway (the old file already renamed to the .bak): its temp is then kept, for the
/// next writer to recover;</item>
/// <item>moves retry for up to 2 s while another handle is in the way: a sharing or lock violation, File.Replace's
/// "couldn't rename" errors that leave both files as they were, and File.Move's access denied over a file a reader holds
/// (where the rename with POSIX semantics isn't supported); on macOS and Linux, a file another process holds;</item>
/// <item>a file made for all users (a Unix mode that lets group or others read) gets exactly that mode, whatever the
/// process umask; an owner-only file keeps what open(2) made of its mode, which a umask can only narrow, so a file
/// system that refuses chmod (vfat, exFAT, some CIFS or FUSE mounts) still takes the write;</item>
/// <item>readers open with FileShare.ReadWrite | FileShare.Delete and read at most a fixed number of bytes, so a writer
/// can replace a file a reader holds, and a huge file costs no memory;</item>
/// <item>file errors are turned into one-sentence reasons, never raw exceptions.</item>
/// </list>
/// </summary>
internal static class AtomicFile
{
    /// <summary>How long a move retries a sharing violation.</summary>
    public static readonly TimeSpan RetryFor = TimeSpan.FromSeconds(2);

    // the mode bits that let other users read or write a file (group and others)
    private const UnixFileMode SharedBits = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    /// <summary>Writes <paramref name="bytes"/> to a new temp file next to <paramref name="target"/>, flushed to disk and
    /// closed; returns its path. Nothing is left behind when it fails.</summary>
    public static string WriteTemp(string target, ReadOnlySpan<byte> bytes, FaultInjector? faults = null, UnixFileMode? unixMode = null)
    {
        string dir = Path.GetDirectoryName(target) ?? throw new ArgumentException("A file path is needed.", nameof(target));
        Directory.CreateDirectory(dir);
        string temp = Path.Combine(dir, $".{Path.GetFileName(target)}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (unixMode is { } mode && !OperatingSystem.IsWindows()) options.UnixCreateMode = mode;
            using (var stream = new FileStream(temp, options))
            {
                // open(2) applies the process umask (sudo with a user's 027 or 077 would make a file for all users unreadable
                // to them): a mode for all users is set exactly. An owner-only mode is left as open(2) made it: the umask can
                // only narrow it, and a chmod there would fail the whole write on a file system that refuses chmod
                if (unixMode is { } exact && (exact & SharedBits) != 0 && !OperatingSystem.IsWindows()) File.SetUnixFileMode(stream.SafeFileHandle, exact);
                faults?.Hit("write");
                stream.Write(bytes);
                faults?.Hit("flush");
                stream.Flush(flushToDisk: true);
            }
            return temp;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>Moves a temp file over <paramref name="target"/>; the temp is deleted when that fails. A reader that holds
    /// the target open (readers open with FileShare.Delete) doesn't stop the move, and keeps reading the old file.</summary>
    public static void MoveIntoPlace(string temp, string target, FaultInjector? faults = null)
    {
        try
        {
            faults?.Hit("move");
            Retry(() => MoveTemp(temp, target));
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    // the temp over the target. Windows: a rename with POSIX semantics (Windows 10 1809 and later, on NTFS) replaces the
    // target even while readers hold it open with FileShare.Delete: the name is freed at once and the old file lives on for
    // its readers (File.Move's replace, MoveFileEx, fails with "access denied" while any handle is open). File.Move only
    // where that rename isn't supported (older Windows, FAT and exFAT, some network shares); any other failure keeps its
    // own error, and a sharing violation is waited for. Elsewhere rename(2) already replaces atomically.
    private static void MoveTemp(string temp, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(temp, target, overwrite: true);
            return;
        }
        int error = ReplaceWithPosixRename(temp, target);
        if (error == 0) return;
        if (error is not (ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter)) throw ForWin32Error(error);
        try { File.Move(temp, target, overwrite: true); }
        catch (UnauthorizedAccessException ex) when (File.Exists(target))
        {
            // MoveFileEx can't replace a file that any handle holds, even one that shares delete: worth waiting for
            throw new HeldTargetException(ex);
        }
    }

    // SetFileInformationByHandle(FileRenameInfoEx) with FILE_RENAME_FLAG_REPLACE_IF_EXISTS | FILE_RENAME_FLAG_POSIX_SEMANTICS:
    // 0 when it worked, else the Win32 error
    private static int ReplaceWithPosixRename(string source, string target)
    {
        // both paths extended-length ("\\?\"), as .NET's own file calls pass them, so a path past MAX_PATH works too
        string name = Extended(Path.GetFullPath(target));
        try
        {
            using var handle = CreateFileW(Extended(Path.GetFullPath(source)), Delete | Synchronize, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) return Marshal.GetLastPInvokeError();
            // FILE_RENAME_INFO { union { BOOLEAN ReplaceIfExists; DWORD Flags; }; HANDLE RootDirectory; DWORD FileNameLength;
            // WCHAR FileName[1]; }: on 64-bit Windows (x64 and ARM64 alike, LLP64 with 8-byte alignment) Flags at 0,
            // RootDirectory at 8, FileNameLength at 16 and FileName at 20, 24 bytes in all; on x86 at 0, 4, 8 and 12, 16
            // bytes. RootDirectory stays null (a full path), FileNameLength is in bytes without the NUL, and the buffer is
            // the struct's size plus the name, so it always holds the name and its NUL.
            bool wide = IntPtr.Size == 8;
            int lengthOffset = wide ? 16 : 8, nameOffset = wide ? 20 : 12, structSize = wide ? 24 : 16, nameBytes = name.Length * 2;
            var info = new byte[structSize + nameBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(info, RenameReplaceIfExists | RenamePosixSemantics);
            BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(lengthOffset), nameBytes);
            Encoding.Unicode.GetBytes(name, info.AsSpan(nameOffset));
            IntPtr buffer = Marshal.AllocHGlobal(info.Length);
            try
            {
                Marshal.Copy(info, 0, buffer, info.Length);
                return SetFileInformationByHandle(handle, FileRenameInfoEx, buffer, info.Length) ? 0 : Marshal.GetLastPInvokeError();
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return ErrorNotSupported; }
    }

    // a full path in the extended-length form Win32 takes past MAX_PATH: "\\?\C:\…", or "\\?\UNC\server\share\…"
    private static string Extended(string full) =>
        full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal) ? full
        : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..]
        : @"\\?\" + full;

    // a Win32 error of the rename as the exception .NET's own file calls throw for it, so the messages and the waiting stay
    // the same whichever call failed
    private static Exception ForWin32Error(int error) => error switch
    {
        ErrorFileNotFound => new FileNotFoundException(new Win32Exception(error).Message),
        ErrorPathNotFound => new DirectoryNotFoundException(new Win32Exception(error).Message),
        ErrorAccessDenied => new UnauthorizedAccessException(new Win32Exception(error).Message),
        ErrorFilenameTooLong => new PathTooLongException(new Win32Exception(error).Message),
        _ => new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error),
    };

    private const int ErrorInvalidFunction = 1, ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorNotSupported = 50,
                      ErrorInvalidParameter = 87, ErrorFilenameTooLong = 206;
    private const uint Delete = 0x00010000, Synchronize = 0x00100000, ShareAll = 0x7, OpenExisting = 3;
    private const uint RenameReplaceIfExists = 0x1, RenamePosixSemantics = 0x2;
    private const int FileRenameInfoEx = 22;

    // File.Replace's errors (HRESULT_FROM_WIN32): 1175 and 1176 leave both files under their own names (a backup name is
    // always given), so the swap can be tried again; after 1177 the old file already carries the backup name and the new
    // one is still the temp
    private const int UnableToRemoveReplaced = 1175, UnableToMoveReplacement = 1176;
    private const int UnableToMoveReplacement2 = unchecked((int)0x80070499);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
                                                                                 uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int fileInformationClass, IntPtr fileInformation, int bufferSize);

    /// <summary>Writes <paramref name="target"/> through a temp file (write, flush, move).</summary>
    public static void Write(string target, ReadOnlySpan<byte> bytes, FaultInjector? faults = null, UnixFileMode? unixMode = null) =>
        MoveIntoPlace(WriteTemp(target, bytes, faults, unixMode), target, faults);

    /// <summary>Writes the state file through a temp file, swapping it in with File.Replace so that the previous version
    /// is kept as "&lt;target&gt;.bak" (a plain move when there is no previous version). When File.Replace stops halfway
    /// (ERROR_UNABLE_TO_MOVE_REPLACEMENT_2: the old file already renamed to the .bak, the new one still the temp), the temp
    /// is moved into place; if even that fails, the temp is kept as the only copy of the new state, for the next writer to
    /// recover.</summary>
    public static void Replace(string target, ReadOnlySpan<byte> bytes, FaultInjector? faults = null, UnixFileMode? unixMode = null)
    {
        string temp = WriteTemp(target, bytes, faults, unixMode);
        bool halfway = false;
        try
        {
            faults?.Hit("move");
            Retry(() =>
            {
                if (!File.Exists(target))
                {
                    MoveTemp(temp, target);
                    return;
                }
                try
                {
                    // a test's stand-in for a swap that stops halfway and whose move can't finish it either: the old file
                    // renamed to the .bak, the new state left as the temp
                    try { faults?.Hit("halfway"); }
                    catch (InjectedFaultException)
                    {
                        File.Move(target, target + ".bak", overwrite: true);
                        halfway = true;
                        throw;
                    }
                    File.Replace(temp, target, target + ".bak", ignoreMetadataErrors: true);
                }
                catch (IOException ex) when (ex.HResult == UnableToMoveReplacement2)
                {
                    halfway = true;
                    MoveTemp(temp, target);
                }
            });
        }
        catch
        {
            if (!halfway || File.Exists(target)) TryDelete(temp);
            throw;
        }
    }

    /// <summary>Deletes a file if it can; never throws.</summary>
    public static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception) { return false; }
    }

    /// <summary>Deletes a file if it can, waiting up to <paramref name="wait"/> while another handle is in the way (a
    /// program that opened it without FILE_SHARE_DELETE, such as a virus scanner looking at a file just written); never
    /// throws. Whether the file is gone: a delete that returned counts, also where the file system only marks the file
    /// while another handle that shares delete holds it (an SMB share, FAT): it can't be opened again, and goes when that
    /// handle closes.</summary>
    public static bool TryDelete(string path, TimeSpan wait)
    {
        var watch = Stopwatch.StartNew();
        int delay = 10;
        while (true)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception ex) when (IsBusy(ex)) { /* waited for below */ }
            catch (Exception) { return false; }
            if (watch.Elapsed >= wait) return false;
            Thread.Sleep(delay);
            delay = Math.Min(delay * 2, 200);
        }
    }

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> bytes of a file (FileShare.ReadWrite | FileShare.Delete). Null when it
    /// can't be read (<paramref name="error"/> says why, "Couldn't read &lt;path&gt;: &lt;reason&gt;.") or is longer than that
    /// (<paramref name="tooLarge"/>; nothing past the cap is read).
    /// </summary>
    public static byte[]? ReadCapped(string path, int maxBytes, out string? error, out bool tooLarge) =>
        ReadCapped(path, maxBytes, out error, out tooLarge, out _);

    /// <summary><see cref="ReadCapped(string, int, out string?, out bool)"/>, with the exception of a read that failed in
    /// <paramref name="failure"/> (a file renamed away meanwhile reads as FileNotFoundException, another program's handle
    /// as a sharing violation, <see cref="IsBusy"/>).</summary>
    public static byte[]? ReadCapped(string path, int maxBytes, out string? error, out bool tooLarge, out Exception? failure)
    {
        error = null;
        tooLarge = false;
        failure = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            // writers replace files by renaming new ones over them, so an open file keeps its length while it is read
            long length = stream.Length;
            if (length > maxBytes)
            {
                tooLarge = true;
                return null;
            }
            var buffer = new byte[length];
            int total = 0;
            while (total < buffer.Length)
            {
                int n = stream.Read(buffer, total, buffer.Length - total);
                if (n == 0) break;
                total += n;
            }
            return total == buffer.Length ? buffer : buffer.AsSpan(0, total).ToArray();
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            error = $"Couldn't read {path}: {Reason(ex)}.";
            failure = ex;
            return null;
        }
    }

    /// <summary>Whether <paramref name="ex"/> is a file error the store reports instead of throwing.</summary>
    public static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException or ArgumentException;

    /// <summary>Whether <paramref name="ex"/> says another handle is in the way: worth waiting for. Windows: a sharing or
    /// lock violation, or File.Replace's 1175 and 1176 (it renamed nothing). macOS and Linux: EWOULDBLOCK, which .NET
    /// raises for a file another process holds (its FileShare emulation, an flock); every other error fails at once.</summary>
    public static bool IsBusy(Exception ex)
    {
        if (ex is not IOException io || ex is InjectedFaultException) return false;
        if (OperatingSystem.IsWindows()) return (io.HResult & 0xFFFF) is 32 or 33 or UnableToRemoveReplaced or UnableToMoveReplacement;
        // .NET reports an errno it has no exception type for as a plain IOException with the errno as its HResult
        return io.GetType() == typeof(IOException) && io.HResult == WouldBlock;
    }

    // EWOULDBLOCK (EAGAIN): 11 on Linux, 35 on macOS and the BSDs
    private static int WouldBlock => OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 11 : 35;

    // ENOSPC is 28 everywhere; EDQUOT, a user's disk quota used up, is 122 on Linux and 69 on macOS and the BSDs
    private static bool IsDiskFull(Exception ex) =>
        ex is IOException && (OperatingSystem.IsWindows()
            ? (ex.HResult & 0xFFFF) is 39 or 112
            : ex.HResult == 28 || ex.HResult == (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 122 : 69));

    /// <summary>"Couldn't save the license files: &lt;reason&gt;." (spec §8.5).</summary>
    public static string SaveFailed(Exception ex) => $"Couldn't save the license files: {Reason(ex)}.";

    /// <summary>A file error in a few words, for the one-sentence messages.</summary>
    public static string Reason(Exception ex)
    {
        if (ex is InjectedFaultException) return ex.Message;
        if (ex is UnauthorizedAccessException or System.Security.SecurityException) return "access was denied";
        if (ex is PathTooLongException) return "the path is too long";
        if (ex is DirectoryNotFoundException) return "the folder doesn't exist";
        if (ex is FileNotFoundException) return "the file doesn't exist";
        if (IsBusy(ex)) return "another program is using them";
        if (IsDiskFull(ex)) return "the disk is full";
        string message = ex.Message.Trim();
        return message.Length == 0 ? ex.GetType().Name : message.TrimEnd('.');
    }

    // a move or replace, retried while another handle is in the way (IsBusy, or File.Move's access denied over a file a
    // reader holds), for up to RetryFor
    private static void Retry(Action action)
    {
        var watch = Stopwatch.StartNew();
        int delay = 10;
        while (true)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when ((IsBusy(ex) || ex is HeldTargetException) && watch.Elapsed < RetryFor)
            {
                Thread.Sleep(delay);
                delay = Math.Min(delay * 2, 200);
            }
        }
    }

    /// <summary>File.Move's "access denied" over an existing file, where the rename with POSIX semantics isn't supported:
    /// what any handle on the target gives there, readers' included. Retried like a sharing violation; when the retries run
    /// out, the reason is still "access was denied".</summary>
    private sealed class HeldTargetException(UnauthorizedAccessException inner) : UnauthorizedAccessException(inner.Message, inner);
}

/// <summary>
/// Faults a test injects into the license store (fslicense selftest; never set by product code): "write", "flush" and
/// "move" fail the write mechanics, "tombstone" fails a tombstone write and "state" a save of the state file, all as file
/// errors the store reports; "halfway" makes a state swap stop halfway (the old file renamed to the .bak, the new one kept
/// as its temp), as File.Replace's error 1177 does when the move after it fails too; "load" throws an unexpected exception
/// from loading the license files, a stand-in for a bug (spec §8.12c). A point written "&lt;point&gt;@&lt;n&gt;" passes its
/// first n − 1 hits and fails from the n-th on (for example "state@2": the first state save of a write works, the next
/// ones fail).
/// </summary>
internal sealed class FaultInjector
{
    /// <summary>The points a test can name.</summary>
    public static readonly IReadOnlyList<string> Points = ["write", "flush", "tombstone", "move", "state", "halfway", "load"];

    private readonly Dictionary<string, int> _from = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _hits = new(StringComparer.Ordinal);

    public FaultInjector(params string[] points)
    {
        foreach (string point in points)
        {
            int at = point.IndexOf('@');
            if (at < 0) _from[point] = 1;
            else _from[point[..at]] = Math.Max(1, int.Parse(point.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture));
        }
    }

    public void Hit(string point)
    {
        if (!_from.TryGetValue(point, out int from)) return;
        int hit;
        lock (_hits) _hits[point] = hit = _hits.GetValueOrDefault(point) + 1;
        if (hit < from) return;
        if (point == "load") throw new InvalidOperationException("A licensing fault injected by a test while loading the license files.");
        throw new InjectedFaultException(point);
    }
}

/// <summary>A file error injected by a test (<see cref="FaultInjector"/>).</summary>
internal sealed class InjectedFaultException(string point) : IOException($"a fault injected by a test at \"{point}\"")
{
    public string Point { get; } = point;
}
