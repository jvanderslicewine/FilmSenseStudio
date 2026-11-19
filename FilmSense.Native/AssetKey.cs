using System.Security.Cryptography;

namespace FilmSense.Native;

/// <summary>
/// The bundled AI files (Assets/ML) ship encrypted (AES-256-GCM, "name.fse"); the key is compiled into this library as
/// two scrambled halves combined at run time, so it is in no file and in no readable string. File layout:
/// "FSE1" | nonce (12 bytes) | tag (16 bytes) | ciphertext. sdk/build/protect encrypts with the same key.
/// </summary>
internal static class AssetKey
{
    private static readonly byte[] A = { 0x87, 0x3D, 0x63, 0x08, 0xB3, 0x5F, 0xC3, 0xF2, 0x06, 0x47, 0xB6, 0xD6, 0x1A, 0xE2, 0xFF, 0x12, 0x12, 0xA0, 0xBA, 0xB2, 0x7C, 0xD4, 0xCE, 0x65, 0x7C, 0x8F, 0x7E, 0x0E, 0x5D, 0x25, 0x66, 0x7E };
    private static readonly byte[] B = { 0x21, 0x11, 0xB1, 0x3B, 0xCE, 0x31, 0xE9, 0xC6, 0x48, 0xA6, 0xC7, 0x08, 0x12, 0x83, 0x0A, 0xFB, 0xC9, 0x90, 0xE5, 0x6F, 0xDE, 0xFC, 0xD5, 0x52, 0x16, 0xBE, 0xA8, 0x1B, 0x02, 0x04, 0xFF, 0x22 };
    private static ReadOnlySpan<byte> Magic => "FSE1"u8;

    internal static byte[] Key()
    {
        var k = new byte[32];
        for (int i = 0; i < 32; i++) k[i] = (byte)(A[i] ^ B[(i * 7 + 3) % 32]);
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
            throw new InvalidDataException("A protected FilmSense file is damaged or belongs to another version of the library.");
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
