using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>This computer's ids as a client document sends them (licensing spec §3.5): m1, and h1 or null. The server
/// drops h1 unless os is windows.</summary>
internal readonly record struct ClientMachine(string M1, string? H1);

/// <summary>What a FilmSense-Deactivation-1 carries (licensing spec §3.5): the activation to deactivate and its 32-byte
/// deactivation key, which together are the whole proof of the deactivation. On its own it is a .fsdeact file and the
/// body of the deactivate POST; inside Activate-1 and LicenseRequest-1 it is the retire member.</summary>
internal sealed record DeactivationProof(string ActivationId, byte[] Key);

/// <summary>
/// The four plain-JSON documents clients send (licensing spec §3.5): FilmSense-Activate-1, FilmSense-CheckIn-Request-1,
/// FilmSense-Deactivation-1 and FilmSense-LicenseRequest-1. Nothing in them is signed and nothing is enveloped; the
/// server checks each with its zod schema (the website's lib/licensing/schemas.ts) and strips members it doesn't know.
/// <list type="bullet">
/// <item>Each document has exactly the members §3.5 lists, in its order, with fmt first; kids is always
/// <see cref="LicenseTrust.Kids"/>. An Activate-1 without a retire writes "retire": null, a LicenseRequest-1 without one
/// has no retire member.</item>
/// <item>The text is compact JSON (no whitespace, no trailing newline); <see cref="Utf8"/> gives its bytes, UTF-8 without
/// a BOM, the same for a POST body and a saved .fsreq or .fsdeact file.</item>
/// <item>The builders refuse (ArgumentException) any value the server's schema would refuse, so a document they return
/// always passes it. The one value they correct instead is the label, which the user types: it is cleaned the way the
/// server cleans a client's label, or, in a process that can't normalize, cleaned and capped for the server to finish
/// (<see cref="CleanLabel(string?)"/>), so a long or odd name never fails a request.</item>
/// </list>
/// The website's lib/licensing/__tests__/client-docs.test.ts checks samples made with these builders
/// (fslicense make-client-fixtures) against the zod schemas.
/// </summary>
internal static class ClientDocuments
{
    /// <summary>A deactivation key is 32 random bytes (spec §3.7).</summary>
    public const int DeactivationKeyBytes = 32;
    /// <summary>A check-in nonce is 16 random bytes, base64url without padding (22 characters).</summary>
    public const int NonceBytes = 16;
    /// <summary>The longest License-2 text a check-in request may embed (the schema's MAX_LICENSE_TEXT_CHARS).</summary>
    public const int MaxLicenseTextChars = 8_192;
    /// <summary>The largest licensing request body the server reads (MAX_REQUEST_BODY_BYTES).</summary>
    public const int MaxBodyBytes = 16_384;
    /// <summary>The longest activation id (MAX_ACTIVATION_ID_CHARS).</summary>
    public const int MaxActivationIdChars = 64;
    /// <summary>A client's label is cut to this many characters (spec §5.4 step 1); the schema refuses more than 256.</summary>
    public const int MaxLabelChars = 64;
    /// <summary>The most UTF-16 units of a label a client sends (the schema's limit), for a process that can't normalize
    /// and so leaves the cut to the server.</summary>
    public const int MaxSentLabelUnits = 256;
    /// <summary>The longest license key "as typed" the schema accepts.</summary>
    public const int MaxLicenseKeyChars = 64;

    /// <summary>The operating systems a document may name in os.</summary>
    public static readonly IReadOnlyList<string> OsNames = ["windows", "macos", "linux"];

    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>This computer's os member: "windows", "macos", or "linux" for every other system.</summary>
    public static string ThisOs => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    /// <summary>A new deactivation key: 32 random bytes, made for each activation request and kept on this computer.</summary>
    public static byte[] NewDeactivationKey() => RandomNumberGenerator.GetBytes(DeactivationKeyBytes);

    /// <summary>The dkh of a deactivation key: standard base64 of its SHA-256 (32 bytes, 44 characters). The bytes 0x00 to
    /// 0x1f give "Yw3NKWbEM2aRElRIu7JbT/QSpJxzLbLIq8G4WBvXEN0=" (spec §3.7).</summary>
    public static string DeactivationKeyHash(ReadOnlySpan<byte> key)
    {
        if (key.Length != DeactivationKeyBytes) throw new ArgumentException("A deactivation key is 32 bytes.", nameof(key));
        return Convert.ToBase64String(SHA256.HashData(key));
    }

    /// <summary>A new check-in nonce: 16 random bytes, base64url without padding. Used once.</summary>
    public static string NewNonce() => Base64Url(RandomNumberGenerator.GetBytes(NonceBytes));

    /// <summary>The bytes of a document: UTF-8 without a BOM.</summary>
    public static byte[] Utf8(string document) => Utf8Strict.GetBytes(document);

    // ---- the four documents ---------------------------------------------------------------------------------------

    /// <summary>FilmSense-Activate-1, the activate POST body: fmt, licenseKey, machine {m1, h1}, os, label, dkh, kids,
    /// retire. <paramref name="licenseKey"/> is the key as typed (surrounding white space removed); the server normalizes
    /// it. <paramref name="dkh"/> is the hash of the new deactivation key made for this request.</summary>
    public static string Activate(string licenseKey, ClientMachine machine, string os, string? label, string dkh, DeactivationProof? retire)
    {
        string key = (licenseKey ?? throw new ArgumentNullException(nameof(licenseKey))).Trim();
        if (key.Length is 0 or > MaxLicenseKeyChars)
            throw new ArgumentException($"A license key as typed is 1–{MaxLicenseKeyChars} characters.", nameof(licenseKey));
        return Text(new JObject
        {
            ["fmt"] = LicenseFormats.Activate1,
            ["licenseKey"] = key,
            ["machine"] = Machine(machine),
            ["os"] = Os(os),
            ["label"] = CleanLabel(label),
            ["dkh"] = Dkh(dkh),
            ["kids"] = Kids(),
            ["retire"] = retire is null ? JValue.CreateNull() : DeactivationObject(retire),
        });
    }

    /// <summary>FilmSense-CheckIn-Request-1, the check-in POST body: fmt, license, nonce, os, kids.
    /// <paramref name="license"/> is the License-2 envelope text of the file this check-in is for, exactly as stored;
    /// <paramref name="nonce"/> is a new <see cref="NewNonce"/>.</summary>
    public static string CheckInRequest(string license, string nonce, string os)
    {
        ArgumentNullException.ThrowIfNull(license);
        if (license.Length is 0 or > MaxLicenseTextChars)
            throw new ArgumentException($"The license text of a check-in is 1–{MaxLicenseTextChars} characters.", nameof(license));
        if (!IsNonce(nonce)) throw new ArgumentException("A nonce is base64url of 16 bytes, without padding.", nameof(nonce));
        return Text(new JObject
        {
            ["fmt"] = LicenseFormats.CheckInRequest1,
            ["license"] = license,
            ["nonce"] = nonce,
            ["os"] = Os(os),
            ["kids"] = Kids(),
        });
    }

    /// <summary>FilmSense-Deactivation-1: fmt, activationId, key. The text of a .fsdeact file and of the deactivate POST
    /// body; building it again for the same activation and key gives the same text.</summary>
    public static string Deactivation(DeactivationProof proof) => Text(DeactivationObject(proof));

    /// <summary>FilmSense-LicenseRequest-1, a .fsreq file: fmt, machine {m1, h1}, os, label, dkh, kids, and retire only when
    /// there is one. It carries no license key.</summary>
    public static string LicenseRequest(ClientMachine machine, string os, string? label, string dkh, DeactivationProof? retire)
    {
        var doc = new JObject
        {
            ["fmt"] = LicenseFormats.LicenseRequest1,
            ["machine"] = Machine(machine),
            ["os"] = Os(os),
            ["label"] = CleanLabel(label),
            ["dkh"] = Dkh(dkh),
            ["kids"] = Kids(),
        };
        if (retire is not null) doc["retire"] = DeactivationObject(retire);
        return Text(doc);
    }

    // ---- members ----------------------------------------------------------------------------------------------------

    /// <summary>Whether this process can put text in Unicode NFC. It can't where .NET runs with invariant globalization
    /// (the filmsense CLI, or an app that turns it on): String.Normalize then changes nothing.</summary>
    internal static readonly bool CanNormalize = ProbeNormalize();

    private static bool ProbeNormalize()
    {
        try { return "e\u0301".Normalize(NormalizationForm.FormC) == "\u00E9"; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// A label as a client sends it (spec §3.5, §5.4 step 1; the website's clientLabel in lib/licensing/labels.ts):
    /// control characters (Unicode Cc), bidirectional controls (<see cref="IsBidiControl"/>) and unpaired surrogates
    /// removed; then
    /// <list type="bullet">
    /// <item>where this process can normalize (<see cref="CanNormalize"/>), the rest as the server does it: Unicode NFC,
    /// white space trimmed, cut to <see cref="MaxLabelChars"/> characters, counted as code points, without splitting a
    /// user-perceived character (a text element), and trimmed again. U+FFFE and U+FFFF are kept, as JavaScript keeps
    /// them (.NET's Normalize refuses U+FFFE, so the text is normalized around them);</item>
    /// <item>where it can't, only trimmed and capped at <see cref="MaxSentLabelUnits"/> UTF-16 units without splitting a
    /// surrogate pair, and never cut to 64: a cut of the text before NFC could be shorter than the server's, so the
    /// server's NFC and cut decide the label.</item>
    /// </list>
    /// Null gives "" (the server then uses its default name for a new computer). Both sides check the shared cases of the
    /// website's test-fixtures/licensing/client/labels.json (fslicense verify-fixtures, and client-docs.test.ts), the
    /// second way through the cases' sentWithoutNfc. One known difference: .NET's text elements don't keep an Indic
    /// conjunct together (Unicode 15.1, rule GB9c), the server's Intl.Segmenter does; when the cut falls inside one, the
    /// client keeps its first consonant and virama where the server would drop the whole conjunct, and the server stores
    /// the client's cut as it is.
    /// </summary>
    public static string CleanLabel(string? label) => CleanLabel(label, CanNormalize);

    /// <summary><see cref="CleanLabel(string?)"/> as a process that can (<paramref name="normalize"/>) or can't normalize
    /// makes it (the selftests check both ways).</summary>
    internal static string CleanLabel(string? label, bool normalize)
    {
        if (string.IsNullOrEmpty(label)) return "";
        var kept = new StringBuilder(label.Length);
        for (int i = 0; i < label.Length; i++)
        {
            char c = label[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < label.Length && char.IsLowSurrogate(label[i + 1])) kept.Append(c).Append(label[++i]);
            }
            else if (!char.IsLowSurrogate(c) && !char.IsControl(c) && !IsBidiControl(c)) kept.Append(c);
        }
        string? normalized = normalize ? Nfc(kept.ToString()) : null;
        if (normalized is null) return CapUnits(TrimLikeJavaScript(kept.ToString()));
        string text = TrimLikeJavaScript(normalized);
        if (CodePoints(text) <= MaxLabelChars) return text;

        var cut = new StringBuilder();
        int count = 0;
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            int n = CodePoints(element);
            if (count + n > MaxLabelChars) break;
            cut.Append(element);
            count += n;
        }
        // a first character longer than the limit on its own is cut by code points, so the label is empty only when the
        // text is
        if (cut.Length == 0) cut.Append(string.Concat(text.EnumerateRunes().Take(MaxLabelChars).Select(r => r.ToString())));
        return TrimLikeJavaScript(cut.ToString(), start: false);
    }

    /// <summary>
    /// A bidirectional control, Unicode's Bidi_Control set: U+061C ARABIC LETTER MARK, U+200E and U+200F (the
    /// left-to-right and right-to-left marks), U+202A–U+202E (the embeddings and overrides, with their pop) and
    /// U+2066–U+2069 (the isolates, with their pop). Kept in a computer name, they could show it reversed or spliced into
    /// the text around it (spec §5.4 step 1); the server drops the same set (labels.ts isBidiControl). All are in the Basic
    /// Multilingual Plane, so one UTF-16 unit is one of them.
    /// </summary>
    internal static bool IsBidiControl(char c) =>
        c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    // Unicode NFC as JavaScript's normalize("NFC") makes it, or null when this process can't make it. .NET refuses U+FFFE
    // (ArgumentException), which JavaScript keeps; U+FFFE and U+FFFF never combine with anything, and nothing reorders
    // across them, so the text is normalized piece by piece around them, which gives the same result
    private static string? Nfc(string text)
    {
        try
        {
            if (text.AsSpan().IndexOfAny('\uFFFE', '\uFFFF') < 0) return text.Normalize(NormalizationForm.FormC);
            var result = new StringBuilder(text.Length);
            int start = 0;
            for (int i = 0; i <= text.Length; i++)
            {
                if (i < text.Length && text[i] is not ('\uFFFE' or '\uFFFF')) continue;
                result.Append(text[start..i].Normalize(NormalizationForm.FormC));
                if (i < text.Length) result.Append(text[i]);
                start = i + 1;
            }
            return result.ToString();
        }
        catch (ArgumentException) { return null; }   // not expected (the unpaired surrogates are gone): leave the text to the server
    }

    // a label for the server to normalize and cut: at most MaxSentLabelUnits UTF-16 units, never ending in half of a
    // surrogate pair, and trimmed again at its end
    private static string CapUnits(string text)
    {
        if (text.Length <= MaxSentLabelUnits) return text;
        int length = char.IsHighSurrogate(text[MaxSentLabelUnits - 1]) ? MaxSentLabelUnits - 1 : MaxSentLabelUnits;
        return TrimLikeJavaScript(text[..length], start: false);
    }

    private static int CodePoints(string text) => text.EnumerateRunes().Count();

    // String.prototype.trim: white space (which in .NET's sense already covers JavaScript's line terminators) and U+FEFF
    private static string TrimLikeJavaScript(string text, bool start = true)
    {
        static bool Space(char c) => char.IsWhiteSpace(c) || c == '\uFEFF';
        int from = 0, to = text.Length;
        if (start) while (from < to && Space(text[from])) from++;
        while (to > from && Space(text[to - 1])) to--;
        return text[from..to];
    }

    /// <summary>Whether <paramref name="value"/> is a nonce: 22 characters of base64url, the canonical encoding of 16
    /// bytes (the website's isNonce).</summary>
    public static bool IsNonce(string? value)
    {
        if (value is not { Length: 22 } || !value.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
            return false;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=="); }
        catch (FormatException) { return false; }
        return bytes.Length == NonceBytes && Base64Url(bytes) == value;
    }

    /// <summary>Whether <paramref name="value"/> is a machine id, "FS-" + 20 uppercase hex digits (MACHINE_ID_RE).</summary>
    public static bool IsMachineId(string? value) =>
        value is { Length: 23 } && value.StartsWith("FS-", StringComparison.Ordinal) && value.AsSpan(3).IndexOfAnyExcept("0123456789ABCDEF") < 0;

    /// <summary>Whether <paramref name="value"/> is a key id (KID_RE: a lowercase letter or digit, then up to 31 of those
    /// or "-").</summary>
    public static bool IsKid(string? value) =>
        value is { Length: >= 1 and <= 32 } && value[0] != '-' && value.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789-") < 0;

    private static JObject DeactivationObject(DeactivationProof proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (proof.ActivationId is not { Length: >= 1 and <= MaxActivationIdChars })
            throw new ArgumentException($"An activation id is 1–{MaxActivationIdChars} characters.", nameof(proof));
        if (proof.Key is not { Length: DeactivationKeyBytes })
            throw new ArgumentException("A deactivation key is 32 bytes.", nameof(proof));
        return new JObject
        {
            ["fmt"] = LicenseFormats.Deactivation1,
            ["activationId"] = proof.ActivationId,
            ["key"] = Convert.ToBase64String(proof.Key),
        };
    }

    private static JObject Machine(ClientMachine machine)
    {
        if (!IsMachineId(machine.M1)) throw new ArgumentException("m1 is \"FS-\" and 20 uppercase hex digits.", nameof(machine));
        if (machine.H1 != null && !IsMachineId(machine.H1)) throw new ArgumentException("h1 is null, or \"FS-\" and 20 uppercase hex digits.", nameof(machine));
        return new JObject { ["m1"] = machine.M1, ["h1"] = machine.H1 is null ? JValue.CreateNull() : machine.H1 };
    }

    private static string Os(string os) =>
        OsNames.Contains(os) ? os : throw new ArgumentException("os is windows, macos or linux.", nameof(os));

    private static string Dkh(string dkh) =>
        StrictBase64.Decode(dkh ?? "") is { Length: 32 } ? dkh! : throw new ArgumentException("dkh is standard base64 of 32 bytes.", nameof(dkh));

    // always the kids this build trusts (spec §3.5, §3.9: the server signs with one of them)
    private static JArray Kids()
    {
        var kids = LicenseTrust.Kids;
        if (kids.Count > 8 || !kids.All(IsKid)) throw new InvalidOperationException("The trusted key ids don't fit a client document.");
        return new JArray(kids);
    }

    private static string Text(JObject doc)
    {
        string text = doc.ToString(Formatting.None);
        if (Utf8(text).Length > MaxBodyBytes) throw new ArgumentException("The document is larger than a licensing request may be.");
        return text;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
