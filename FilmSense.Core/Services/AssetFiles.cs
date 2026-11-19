namespace FilmSenseStudio.Services;

/// <summary>
/// Reads the bundled AI files (Assets/ML). A host that ships them protected (encrypted, "name.fse" in place of
/// "name") sets <see cref="Decrypt"/>; without it only the plain files are read, as always. Internal: a public
/// reader would hand anyone the decrypted networks.
/// </summary>
internal static class AssetFiles
{
    /// <summary>Turns a protected file's bytes into the original file's bytes (set by the native SDK library).</summary>
    public static Func<byte[], byte[]>? Decrypt { get; set; }

    private static string Protected(string path) => path + ".fse";

    public static bool Exists(string path) => File.Exists(path) || File.Exists(Protected(path));

    public static byte[] ReadAllBytes(string path)
    {
        if (File.Exists(path) || !File.Exists(Protected(path))) return File.ReadAllBytes(path);
        var decrypt = Decrypt ?? throw new InvalidOperationException("The AI files are protected: only a licensed AI fit reads them.");
        return decrypt(File.ReadAllBytes(Protected(path)));
    }

    public static string ReadAllText(string path)
    {
        var bytes = ReadAllBytes(path);
        int bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return System.Text.Encoding.UTF8.GetString(bytes, bom, bytes.Length - bom);
    }
}
