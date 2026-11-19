using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>
/// A verified signed document (licensing spec §3.2–3.3). The envelope is
/// <c>{ "format", "kid", "payload": base64(payload bytes), "signature": base64(r‖s) }</c>; the signature is ECDSA P-256
/// with SHA-256 over the exact payload bytes, 64-byte IEEE P1363. <see cref="Verify"/> checks, in order:
/// <list type="number">
/// <item>the text is at most <see cref="MaxTextLength"/> characters, then the envelope is strict JSON and its format is
/// one of the allowed ones (exact, case-sensitive);</item>
/// <item>a kid picks a trusted key, which must be bound to that format;</item>
/// <item>without a kid, only keys that accept kid-less files of that format are tried (only "dev-1", for License-1);</item>
/// <item>strict standard base64, then the signature over the payload bytes as they are (never re-serialized);</item>
/// <item>the payload is strict UTF-8 (no BOM) holding a strict JSON object bound to the format: a License-1 payload
/// carries neither "fmt" nor a v2-only field, every other payload has fmt = the envelope's format.</item>
/// </list>
/// The website's verifyEnvelope (lib/licensing/envelopes.ts) runs the same steps in the same order. Field types are
/// the format parser's (<see cref="LicenseTerms"/>).
/// </summary>
internal sealed class SignedDocument
{
    /// <summary>The longest text read as a document, 64 KiB (licensing spec §8.5; a license file is under 10 KiB). Longer
    /// text, such as a large file picked by mistake, is damaged before any parsing.</summary>
    public const int MaxTextLength = 65_536;

    private SignedDocument(string text, string format, string? kid, TrustedKey key, byte[] payloadBytes, JObject payload)
    {
        Text = text;
        Format = format;
        Kid = kid;
        Key = key;
        PayloadBytes = payloadBytes;
        Payload = payload;
        PayloadSha256 = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
    }

    /// <summary>The envelope text as given.</summary>
    public string Text { get; }
    /// <summary>The envelope's format, one of the allowed ones.</summary>
    public string Format { get; }
    /// <summary>The envelope's key id; null for a kid-less file.</summary>
    public string? Kid { get; }
    /// <summary>The trusted key that verified the signature.</summary>
    public TrustedKey Key { get; }
    /// <summary>The signed payload bytes, exactly as in the envelope.</summary>
    public ReadOnlyMemory<byte> PayloadBytes { get; }
    /// <summary>Lowercase hex SHA-256 of the payload bytes: the hash the server keeps as payloadSha256, for the compromise
    /// allowlist (licensing spec §3.9). Tombstones and marks match by activation id, not by this hash.</summary>
    public string PayloadSha256 { get; }
    /// <summary>The payload: a JSON object, its dates left as text.</summary>
    public JObject Payload { get; }

    /// <summary>Verifies <paramref name="text"/> as a document of one of <paramref name="allowedFormats"/>; throws
    /// <see cref="LicenseException"/> with the one message for the first check that fails.</summary>
    public static SignedDocument Verify(string text, IReadOnlyCollection<string> allowedFormats)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(allowedFormats);
        if (text.Length > MaxTextLength) throw LicenseException.Damaged();
        var envelope = StrictJson.TryParseObject(text) ?? throw LicenseException.Damaged();

        // 1. the format
        if (envelope["format"] is not JValue { Type: JTokenType.String, Value: string format } ||
            !allowedFormats.Any(f => string.Equals(f, format, StringComparison.Ordinal)))
            throw LicenseException.NotALicense();

        // 2–3. the candidate keys: the one the kid names, bound to this format; without a kid (absent or null), only
        // keys that accept kid-less files of this format
        IReadOnlyList<TrustedKey> candidates;
        string? kid = envelope["kid"] switch
        {
            null or JValue { Type: JTokenType.Null } => null,
            JValue { Type: JTokenType.String, Value: string { Length: > 0 } k } => k,
            _ => throw LicenseException.Damaged(),
        };
        if (kid != null)
        {
            var named = LicenseTrust.Find(kid) ?? throw LicenseException.UnknownKey();
            if (!named.Formats.Contains(format)) throw LicenseException.BadSignature();
            candidates = [named];
        }
        else
        {
            candidates = LicenseTrust.Keys.Where(k => k.KidlessFormats.Contains(format)).ToList();
            if (candidates.Count == 0) throw LicenseException.BadSignature();
        }

        // 4. strict standard base64, then the 64-byte P1363 signature over the payload bytes
        byte[] payload = StrictBase64.Decode(envelope["payload"]) ?? throw LicenseException.Damaged();
        byte[] signature = StrictBase64.Decode(envelope["signature"]) ?? throw LicenseException.Damaged();
        var key = candidates.FirstOrDefault(k => k.Verify(payload, signature)) ?? throw LicenseException.BadSignature();

        // 5. the payload, bound to the format: License-1 refuses "fmt" and the v2-only fields, every other format needs
        // fmt = the envelope's format (the format parsers check their own fields on top)
        var obj = StrictJson.TryParseObject(payload) ?? throw LicenseException.Damaged();
        if (format == LicenseFormats.License1
                ? obj.ContainsKey("fmt") || LicenseFormats.V2OnlyFields.Any(obj.ContainsKey)
                : obj["fmt"] is not JValue { Type: JTokenType.String, Value: string fmt } || fmt != format)
            throw LicenseException.Damaged();
        return new SignedDocument(text, format, kid, key, payload, obj);
    }
}

/// <summary>
/// Strict JSON for licensing documents: RFC 8259 syntax, at most 16 levels deep, no duplicate member names, a single
/// value. System.Text.Json's reader checks the syntax (Newtonsoft alone accepts comments, single quotes, unquoted names,
/// trailing commas, NaN, hex and octal numbers); Newtonsoft then builds the tree with DateParseHandling.None, so
/// date-like strings stay exactly as written.
/// </summary>
internal static class StrictJson
{
    public const int MaxDepth = 16;

    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonLoadSettings LoadSettings = new()
    {
        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
        CommentHandling = CommentHandling.Load,
        LineInfoHandling = LineInfoHandling.Ignore,
    };

    /// <summary>The object in <paramref name="text"/>; null when it is not strict JSON or not an object.</summary>
    public static JObject? TryParseObject(string text)
    {
        byte[] utf8;
        try { utf8 = Utf8Strict.GetBytes(text); }
        catch (EncoderFallbackException) { return null; }   // an unpaired surrogate
        return Parse(utf8, text);
    }

    /// <summary>The object in UTF-8 <paramref name="utf8"/>; null when the bytes are not strict UTF-8 without a BOM, not
    /// strict JSON or not an object.</summary>
    public static JObject? TryParseObject(byte[] utf8)
    {
        if (utf8.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return null;
        string text;
        try { text = Utf8Strict.GetString(utf8); }
        catch (DecoderFallbackException) { return null; }
        return Parse(utf8, text);
    }

    private static JObject? Parse(byte[] utf8, string text)
    {
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(utf8, new System.Text.Json.JsonReaderOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
                MaxDepth = MaxDepth,
            });
            while (reader.Read()) { }
        }
        catch (System.Text.Json.JsonException) { return null; }

        try
        {
            using var sr = new StringReader(text);
            using var jr = new JsonTextReader(sr)
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Double,
                MaxDepth = MaxDepth,
            };
            var token = JToken.ReadFrom(jr, LoadSettings);
            return jr.Read() ? null : token as JObject;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>Standard base64 with padding, decoded strictly (spec §3.2): only <c>[A-Za-z0-9+/]</c> then at most two "=",
/// a length that is a multiple of 4, and canonical (it re-encodes to the same text). Convert.FromBase64String alone also
/// takes whitespace and stray low bits.</summary>
internal static class StrictBase64
{
    /// <summary>The bytes of a JSON string holding strict base64; null for anything else (empty included).</summary>
    public static byte[]? Decode(JToken? token) =>
        token is JValue { Type: JTokenType.String, Value: string s } ? Decode(s) : null;

    /// <summary>The bytes of strict base64 <paramref name="text"/>; null when it isn't.</summary>
    public static byte[]? Decode(string text)
    {
        if (text.Length == 0 || text.Length % 4 != 0) return null;
        int padding = text.EndsWith("==", StringComparison.Ordinal) ? 2 : text.EndsWith('=') ? 1 : 0;
        for (int i = 0; i < text.Length - padding; i++)
        {
            char c = text[i];
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/')) return null;
        }
        byte[] bytes;
        try { bytes = Convert.FromBase64String(text); }
        catch (FormatException) { return null; }
        return string.Equals(Convert.ToBase64String(bytes), text, StringComparison.Ordinal) ? bytes : null;
    }
}
