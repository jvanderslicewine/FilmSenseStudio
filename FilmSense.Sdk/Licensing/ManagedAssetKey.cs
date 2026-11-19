using System.Security.Cryptography;

namespace FilmSense.Sdk.Licensing;

/// <summary>
/// The AI networks in the SDK package ship encrypted (AES-256-GCM, "name.fse"), with a key of the .NET SDK's own — not
/// the native library's, so taking this assembly apart reveals nothing about the native distribution. File layout:
/// "FSE1" | nonce (12 bytes) | tag (16 bytes) | ciphertext (the format of FilmSense.Native's AssetKey). The key is two
/// scrambled halves combined at run time. FilmSense.Native/tools/protect (--managed) encrypts with it at build time.
/// </summary>
internal static class ManagedAssetKey
{
    private static readonly byte[] A = { 0xEA, 0xF7, 0x3E, 0x1B, 0x20, 0x72, 0x8C, 0x10, 0xF7, 0x7D, 0x17, 0x47, 0x83, 0x57, 0x9C, 0x20, 0x72, 0xB1, 0x26, 0xBC, 0x3E, 0xE9, 0xBF, 0xAF, 0x88, 0xCE, 0x88, 0x66, 0xBB, 0x55, 0x4B, 0x3E };
    private static readonly byte[] B = { 0x17, 0x80, 0x85, 0xF9, 0xC6, 0x5B, 0x0B, 0x64, 0x93, 0x79, 0xB5, 0x71, 0x03, 0xE0, 0x74, 0x3B, 0x25, 0x8C, 0xEA, 0xC4, 0x3B, 0x5F, 0x7B, 0xB4, 0xEF, 0x0D, 0xF1, 0xCB, 0x82, 0x41, 0x65, 0x8D };
    private static ReadOnlySpan<byte> Magic => "FSE1"u8;

    private static byte[] Key()
    {
        var k = new byte[32];
        for (int i = 0; i < 32; i++) k[i] = (byte)(A[(i * 11 + 5) % 32] ^ B[i]);
        return k;
    }

    internal static byte[] Decrypt(byte[] file)
    {
        if (file.Length < 32 || !file.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("A protected FilmSense file is damaged.");
        var key = Key();
        try
        {
            var plain = new byte[file.Length - 32];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(file.AsSpan(4, 12), file.AsSpan(32), file.AsSpan(16, 16), plain);
            return plain;
        }
        catch (CryptographicException)
        {
            throw new InvalidDataException("A protected FilmSense file is damaged or belongs to another version of the SDK.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    internal static byte[] Encrypt(byte[] plain)
    {
        var key = Key();
        try
        {
            var file = new byte[plain.Length + 32];
            Magic.CopyTo(file);
            RandomNumberGenerator.Fill(file.AsSpan(4, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(file.AsSpan(4, 12), plain, file.AsSpan(32), file.AsSpan(16, 16));
            return file;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

}
