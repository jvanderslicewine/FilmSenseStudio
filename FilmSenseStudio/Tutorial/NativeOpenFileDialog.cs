using System;
using System.Runtime.InteropServices;
using System.Text;

namespace FilmSenseStudio.Tutorial;

/// <summary>Win32 open-file dialog that can start in an arbitrary folder (WinUI FileOpenPicker cannot).</summary>
internal static class NativeOpenFileDialog
{
    private const int OfnExplorer = 0x00080000;
    private const int OfnFileMustExist = 0x00001000;
    private const int OfnPathMustExist = 0x00000800;
    private const int OfnAllowMultiSelect = 0x00000200;
    private const int OfnHidereadonly = 0x00000004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public string? lpstrFilter;
        public string? lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public string? lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public string? lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    private const int OfnOverwritePrompt = 0x00000002;

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileName(ref OpenFileName ofn);

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetSaveFileName(ref OpenFileName ofn);

    /// <summary>
    /// Save dialog starting in <paramref name="initialDirectory"/>. Returns the chosen path (the
    /// selected type's extension appended when none was typed), or null when cancelled.
    /// </summary>
    public static string? PickSaveFile(IntPtr ownerHwnd, string initialDirectory, string title,
        string suggestedFileName, params (string Label, string Ext)[] types)
    {
#if HAS_UNO
        // macOS: the native save panel (FilmSenseStudio.Uno, Platforms/Desktop/MacFileDialogs.cs)
        return MacFileDialogs.PickSaveFile(initialDirectory, title, suggestedFileName, types.Select(t => t.Ext).ToList());
#else
        string filter = BuildTypedFilter(types);
        const int bufChars = 4096;
        var fileBuffer = Marshal.AllocHGlobal(bufChars * 2);
        try
        {
            for (int i = 0; i < bufChars * 2; i++)
                Marshal.WriteByte(fileBuffer, i, 0);
            if (!string.IsNullOrEmpty(suggestedFileName))
            {
                var nameBytes = Encoding.Unicode.GetBytes(suggestedFileName);
                Marshal.Copy(nameBytes, 0, fileBuffer, Math.Min(nameBytes.Length, (bufChars - 1) * 2));
            }

            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf<OpenFileName>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = filter,
                nFilterIndex = 1,
                lpstrFile = fileBuffer,
                nMaxFile = bufChars,
                lpstrInitialDir = initialDirectory,
                lpstrTitle = title,
                lpstrDefExt = types is { Length: > 0 } ? types[0].Ext.TrimStart('.') : null,
                Flags = OfnExplorer | OfnPathMustExist | OfnOverwritePrompt | OfnHidereadonly,
            };

            if (!GetSaveFileName(ref ofn))
                return null;

            string path = Marshal.PtrToStringUni(fileBuffer) ?? string.Empty;
            if (path.Length == 0) return null;

            if (types is { Length: > 0 })
            {
                // lpstrDefExt appends the FIRST type's extension when none is typed; when the user
                // picked a different filter row, honor that row's extension instead.
                int ti = Math.Clamp(ofn.nFilterIndex - 1, 0, types.Length - 1);
                string want = types[ti].Ext.StartsWith('.') ? types[ti].Ext : "." + types[ti].Ext;
                string defExt = "." + types[0].Ext.TrimStart('.');
                string have = System.IO.Path.GetExtension(path);
                if (string.IsNullOrEmpty(have))
                    path += want;
                else if (ti != 0
                         && have.Equals(defExt, StringComparison.OrdinalIgnoreCase)
                         && !want.Equals(defExt, StringComparison.OrdinalIgnoreCase))
                    path = System.IO.Path.ChangeExtension(path, want);
            }

            return path;
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuffer);
        }
#endif
    }

    private static string BuildTypedFilter((string Label, string Ext)[] types)
    {
        if (types is not { Length: > 0 })
            return "All files (*.*)\0*.*\0\0";

        var sb = new StringBuilder();
        foreach (var (label, ext) in types)
        {
            string e = ext.StartsWith('.') ? ext : "." + ext;
            sb.Append(label).Append(" (*").Append(e).Append(")\0*").Append(e).Append('\0');
        }

        sb.Append('\0');
        return sb.ToString();
    }

    /// <summary>Shows a multi-select open dialog starting in <paramref name="initialDirectory"/>.</summary>
    public static string[] PickFiles(IntPtr ownerHwnd, string initialDirectory, string title, params string[] extensions)
    {
#if HAS_UNO
        // macOS: the native open panel (FilmSenseStudio.Uno, Platforms/Desktop/MacFileDialogs.cs)
        return MacFileDialogs.PickFiles(initialDirectory, title, extensions);
#else
        var filter = BuildFilter(extensions);
        const int bufChars = 64 * 1024;
        var fileBuffer = Marshal.AllocHGlobal(bufChars * 2);
        try
        {
            // Double-null-terminated empty buffer for multi-select.
            for (int i = 0; i < bufChars * 2; i++)
                Marshal.WriteByte(fileBuffer, i, 0);

            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf<OpenFileName>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = filter,
                nFilterIndex = 1,
                lpstrFile = fileBuffer,
                nMaxFile = bufChars,
                lpstrInitialDir = initialDirectory,
                lpstrTitle = title,
                Flags = OfnExplorer | OfnFileMustExist | OfnPathMustExist | OfnAllowMultiSelect | OfnHidereadonly,
            };

            if (!GetOpenFileName(ref ofn))
                return Array.Empty<string>();

            return ParseMultiSelect(fileBuffer, bufChars);
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuffer);
        }
#endif
    }

    /// <summary>
    /// Single-select open dialog starting in <paramref name="initialDirectory"/>, listing <paramref name="type"/> first
    /// (then all files). Returns the chosen path, or null when cancelled.
    /// </summary>
    public static string? PickFile(IntPtr ownerHwnd, string initialDirectory, string title, (string Label, string Ext) type)
    {
#if HAS_UNO
        // macOS: the native open panel (FilmSenseStudio.Uno, Platforms/Desktop/MacFileDialogs.cs)
        return MacFileDialogs.PickFiles(initialDirectory, title, new[] { type.Ext }).FirstOrDefault();
#else
        string ext = type.Ext.StartsWith('.') ? type.Ext : "." + type.Ext;
        string filter = $"{type.Label} (*{ext})\0*{ext}\0All files (*.*)\0*.*\0\0";
        const int bufChars = 4096;
        var fileBuffer = Marshal.AllocHGlobal(bufChars * 2);
        try
        {
            for (int i = 0; i < bufChars * 2; i++)
                Marshal.WriteByte(fileBuffer, i, 0);

            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf<OpenFileName>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = filter,
                nFilterIndex = 1,
                lpstrFile = fileBuffer,
                nMaxFile = bufChars,
                lpstrInitialDir = initialDirectory,
                lpstrTitle = title,
                Flags = OfnExplorer | OfnFileMustExist | OfnPathMustExist | OfnHidereadonly,
            };

            if (!GetOpenFileName(ref ofn))
                return null;

            string path = Marshal.PtrToStringUni(fileBuffer) ?? string.Empty;
            return path.Length == 0 ? null : path;
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuffer);
        }
#endif
    }

    /// <summary>The documents folder: the start folder when no working folder is known yet.</summary>
    public static string DefaultFolder => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    /// <summary>Where this dialog should start: the last folder; with none yet, null on Windows (callers then use the
    /// WinRT picker's Documents location) and the documents folder on macOS (where this dialog is the only one).</summary>
    public static string? StartFolder(string? lastFolder) =>
#if HAS_UNO
        lastFolder ?? DefaultFolder;
#else
        lastFolder;
#endif

    private static string BuildFilter(string[] extensions)
    {
        if (extensions is not { Length: > 0 })
            return "All files (*.*)\0*.*\0\0";

        var patterns = new string[extensions.Length];
        for (int i = 0; i < extensions.Length; i++)
        {
            string ext = extensions[i].StartsWith('.') ? extensions[i] : "." + extensions[i];
            patterns[i] = "*" + ext;
        }

        string joined = string.Join(";", patterns);
        return $"Data files ({joined})\0{joined}\0All files (*.*)\0*.*\0\0";
    }

    private static string[] ParseMultiSelect(IntPtr buffer, int maxChars)
    {
        // Multi-select: directory\0file1\0file2\0\0  — or single: fullpath\0\0
        var bytes = new byte[maxChars * 2];
        Marshal.Copy(buffer, bytes, 0, bytes.Length);
        string raw = Encoding.Unicode.GetString(bytes);
        var parts = raw.Split('\0', StringSplitOptions.None);
        var tokens = new System.Collections.Generic.List<string>();
        foreach (var p in parts)
        {
            if (string.IsNullOrEmpty(p)) break;
            tokens.Add(p);
        }

        if (tokens.Count == 0) return Array.Empty<string>();
        if (tokens.Count == 1) return new[] { tokens[0] };

        string dir = tokens[0];
        var files = new string[tokens.Count - 1];
        for (int i = 1; i < tokens.Count; i++)
            files[i - 1] = System.IO.Path.Combine(dir, tokens[i]);
        return files;
    }
}
