#nullable disable
using System;

namespace FilmSenseStudio.Tutorial;

/// <summary>
/// Byte-level WAV helpers for the narrator, with NO WinRT dependencies so the audio pipeline is
/// unit-testable headlessly. Audio endpoints take a moment to wake from silence and swallow the
/// first words of playback; splicing lead-in silence INTO the same PCM stream (rather than
/// playing a separate silence item, where the item transition can glitch) guarantees the wake-up
/// happens on silence and speech starts intact.
/// </summary>
public static class WavUtil
{
    /// <summary>Builds a valid mono 16-bit PCM WAV of silence.</summary>
    public static byte[] CreateSilenceWav(int milliseconds, int sampleRate = 24000)
    {
        int samples = Math.Max(1, sampleRate * milliseconds / 1000);
        var wav = new byte[44 + samples * 2];
        WriteAscii(wav, 0, "RIFF");
        WriteU32(wav, 4, (uint)(36 + samples * 2));
        WriteAscii(wav, 8, "WAVE");
        WriteAscii(wav, 12, "fmt ");
        WriteU32(wav, 16, 16);
        WriteU16(wav, 20, 1);                    // PCM
        WriteU16(wav, 22, 1);                    // mono
        WriteU32(wav, 24, (uint)sampleRate);
        WriteU32(wav, 28, (uint)(sampleRate * 2));
        WriteU16(wav, 32, 2);                    // block align
        WriteU16(wav, 34, 16);                   // bits/sample
        WriteAscii(wav, 36, "data");
        WriteU32(wav, 40, (uint)(samples * 2));
        return wav;
    }

    /// <summary>
    /// Inserts <paramref name="milliseconds"/> of digital silence at the START of a PCM WAV's
    /// data chunk, walking the chunk list properly (some encoders emit LIST/fact chunks before
    /// data) and patching the RIFF and data sizes. Returns null when the input is not a PCM WAV
    /// this routine understands — callers then play the original bytes unmodified.
    /// </summary>
    public static byte[] PrependSilence(byte[] wav, int milliseconds)
    {
        try
        {
            if (wav is null || wav.Length < 44) return null;
            if (ReadAscii(wav, 0, 4) != "RIFF" || ReadAscii(wav, 8, 4) != "WAVE") return null;

            int pos = 12;
            int fmtPos = -1, dataPos = -1;
            while (pos + 8 <= wav.Length)
            {
                string id = ReadAscii(wav, pos, 4);
                uint size = ReadU32(wav, pos + 4);
                if (id == "fmt ") fmtPos = pos;
                if (id == "data") { dataPos = pos; break; }
                pos += 8 + (int)size + ((size & 1) == 1 ? 1 : 0);   // chunks are word-aligned
            }

            if (fmtPos < 0 || dataPos < 0) return null;

            ushort audioFormat = ReadU16(wav, fmtPos + 8);
            if (audioFormat != 1 && audioFormat != 0xFFFE) return null;   // PCM / extensible only
            uint byteRate = ReadU32(wav, fmtPos + 16);
            ushort blockAlign = ReadU16(wav, fmtPos + 20);
            if (byteRate == 0 || blockAlign == 0) return null;

            int silenceBytes = (int)(byteRate * (uint)milliseconds / 1000);
            silenceBytes -= silenceBytes % blockAlign;
            if (silenceBytes <= 0) return (byte[])wav.Clone();

            int dataStart = dataPos + 8;
            int actualData = wav.Length - dataStart;
            if (actualData <= 0) return null;

            var result = new byte[wav.Length + silenceBytes];
            Buffer.BlockCopy(wav, 0, result, 0, dataStart);                  // header + pre-data chunks
            // silence gap is already zero-initialized
            Buffer.BlockCopy(wav, dataStart, result, dataStart + silenceBytes, actualData);

            // NEVER trust the declared sizes: streamed WAV writers (OpenAI TTS included) emit
            // placeholder RIFF/data sizes (0 or 0xFFFFFFFF) because the length isn't known when
            // the header is written. Patching those placeholders truncated playback to the
            // silence alone. Recompute both from the bytes actually in hand.
            WriteU32(result, 4, (uint)(result.Length - 8));                  // RIFF size
            WriteU32(result, dataPos + 4, (uint)(actualData + silenceBytes)); // data size
            return result;
        }
        catch
        {
            return null;
        }
    }

    // ---- primitives ----
    private static void WriteAscii(byte[] b, int off, string s)
    {
        for (int i = 0; i < s.Length; i++) b[off + i] = (byte)s[i];
    }

    private static string ReadAscii(byte[] b, int off, int len)
    {
        var chars = new char[len];
        for (int i = 0; i < len; i++) chars[i] = (char)b[off + i];
        return new string(chars);
    }

    private static void WriteU32(byte[] b, int off, uint v)
    {
        b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
    }

    private static uint ReadU32(byte[] b, int off)
        => (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24));

    private static void WriteU16(byte[] b, int off, ushort v)
    {
        b[off] = (byte)v; b[off + 1] = (byte)(v >> 8);
    }

    private static ushort ReadU16(byte[] b, int off)
        => (ushort)(b[off] | (b[off + 1] << 8));
}
