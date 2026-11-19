using System.Runtime.InteropServices;

namespace FilmSenseStudio.Tutorial;

/// <summary>
/// The macOS open/save panels (NSOpenPanel / NSSavePanel) behind <see cref="NativeOpenFileDialog"/> on the Mac: run
/// modally on the UI thread, starting in a given folder, like the Win32 dialogs they stand in for. Called through the
/// Objective-C runtime directly (no extra framework).
/// </summary>
internal static class MacFileDialogs
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const nint ModalResponseOk = 1;

    [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendBool(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.I1)] bool arg);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendNInt(IntPtr receiver, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nuint SendNUInt(IntPtr receiver, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr SendIndex(IntPtr receiver, IntPtr selector, nuint index);

    private static IntPtr Sel(string name) => sel_registerName(name);
    private static IntPtr Class(string name) => objc_getClass(name);

    private static IntPtr NSString(string s)
    {
        IntPtr utf8 = Marshal.StringToCoTaskMemUTF8(s);
        try { return Send(Class("NSString"), Sel("stringWithUTF8String:"), utf8); }
        finally { Marshal.FreeCoTaskMem(utf8); }
    }

    private static string? FromNSString(IntPtr s) => s == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(s, Sel("UTF8String")));

    private static string? PathOf(IntPtr url) => url == IntPtr.Zero ? null : FromNSString(Send(url, Sel("path")));

    /// <summary>Files (or, with <paramref name="folders"/>, one folder) chosen in an open panel; empty when cancelled.</summary>
    public static string[] PickFiles(string? initialDirectory, string? title, IEnumerable<string> extensions, bool folders = false)
    {
        IntPtr panel = Send(Class("NSOpenPanel"), Sel("openPanel"));
        SendBool(panel, Sel("setCanChooseFiles:"), !folders);
        SendBool(panel, Sel("setCanChooseDirectories:"), folders);
        SendBool(panel, Sel("setAllowsMultipleSelection:"), !folders);
        Configure(panel, initialDirectory, title, extensions);
        BringAppToFront();
        if (SendNInt(panel, Sel("runModal")) != ModalResponseOk) return Array.Empty<string>();

        IntPtr urls = Send(panel, Sel("URLs"));
        nuint n = SendNUInt(urls, Sel("count"));
        var paths = new List<string>();
        for (nuint i = 0; i < n; i++)
            if (PathOf(SendIndex(urls, Sel("objectAtIndex:"), i)) is { } p) paths.Add(p);
        return paths.ToArray();
    }

    /// <summary>The path chosen in a save panel (with the first type's extension when none was typed); null when cancelled.</summary>
    public static string? PickSaveFile(string? initialDirectory, string? title, string? suggestedFileName, IReadOnlyList<string> extensions)
    {
        IntPtr panel = Send(Class("NSSavePanel"), Sel("savePanel"));
        Configure(panel, initialDirectory, title, extensions);
        SendBool(panel, Sel("setCanCreateDirectories:"), true);
        if (!string.IsNullOrEmpty(suggestedFileName)) Send(panel, Sel("setNameFieldStringValue:"), NSString(suggestedFileName));
        BringAppToFront();
        if (SendNInt(panel, Sel("runModal")) != ModalResponseOk) return null;

        string? path = PathOf(Send(panel, Sel("URL")));
        if (path != null && extensions.Count > 0 && string.IsNullOrEmpty(Path.GetExtension(path)))
            path += "." + extensions[0].TrimStart('.');
        return path;
    }

    /// <summary>A panel run by an app that is not the active one stays behind other apps; make FS Studio active first.</summary>
    private static void BringAppToFront()
    {
        IntPtr app = Send(Class("NSApplication"), Sel("sharedApplication"));
        if (app != IntPtr.Zero) SendBool(app, Sel("activateIgnoringOtherApps:"), true);
    }

    private static void Configure(IntPtr panel, string? directory, string? title, IEnumerable<string> extensions)
    {
        if (!string.IsNullOrEmpty(title))
        {
            Send(panel, Sel("setTitle:"), NSString(title));
            Send(panel, Sel("setMessage:"), NSString(title));
        }
        if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            Send(panel, Sel("setDirectoryURL:"), Send(Class("NSURL"), Sel("fileURLWithPath:"), NSString(directory)));

        var types = extensions.Select(e => e.Trim().TrimStart('*').TrimStart('.')).Where(e => e.Length > 0).Distinct().ToList();
        if (types.Count == 0) return;
        IntPtr array = Send(Class("NSMutableArray"), Sel("array"));
        foreach (var t in types) Send(array, Sel("addObject:"), NSString(t));
        Send(panel, Sel("setAllowedFileTypes:"), array);   // file-name extensions ("fs", "mod", ...)
    }
}
