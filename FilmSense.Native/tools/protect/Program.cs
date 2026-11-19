// Encrypts AI files with the native library's key (default) or the .NET SDK's own key (--managed):
//   protect [--managed] <folder>                    every file in the folder -> name.fse (the plain file is removed)
//   protect [--managed] --out <dir> <file>...       each file -> <dir>/name.fse (the inputs are left alone)
// Each result is decrypted again and compared with the original before it is written.
using FilmSense.Native;
using FilmSense.Sdk.Licensing;

var list = args.ToList();
bool managed = list.Remove("--managed");
Func<byte[], byte[]> encrypt = managed ? ManagedAssetKey.Encrypt : AssetKey.Encrypt;
Func<byte[], byte[]> decrypt = managed ? ManagedAssetKey.Decrypt : AssetKey.Decrypt;

byte[] Seal(string file)
{
    var plain = File.ReadAllBytes(file);
    var sealedBytes = encrypt(plain);
    if (!decrypt(sealedBytes).AsSpan().SequenceEqual(plain)) throw new InvalidOperationException("Round trip failed: " + file);
    return sealedBytes;
}

if (list.Count >= 3 && list[0] == "--out")
{
    Directory.CreateDirectory(list[1]);
    foreach (var file in list.Skip(2))
        File.WriteAllBytes(Path.Combine(list[1], Path.GetFileName(file) + ".fse"), Seal(file));
    Console.WriteLine($"Protected {list.Count - 2} files into {list[1]}{(managed ? " (SDK key)" : "")}");
    return 0;
}

if (list.Count != 1 || !Directory.Exists(list[0]))
{
    Console.Error.WriteLine("usage: protect [--managed] <folder> | protect [--managed] --out <dir> <file>...");
    return 1;
}

int n = 0;
foreach (var file in Directory.GetFiles(list[0]).Where(f => !f.EndsWith(".fse", StringComparison.OrdinalIgnoreCase)))
{
    File.WriteAllBytes(file + ".fse", Seal(file));
    File.Delete(file);
    n++;
}
Console.WriteLine($"Protected {n} files in {list[0]}{(managed ? " (SDK key)" : "")}");
return 0;
