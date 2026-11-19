using System.Globalization;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>
/// The terms of a verified license file, FilmSense-License-1 or FilmSense-License-2 (licensing spec §3.4, §3.10, §8.3
/// step 2). Any payload that doesn't fit its format is damaged:
/// <list type="bullet">
/// <item>v1 keeps today's meaning (empty machines = any computer; null, absent or "" expires = no end; features compared
/// case-insensitively; product not enforced) and refuses "fmt" and every v2-only field;</item>
/// <item>v2 is read leniently, by name (the server writes the 12 keys of §3.4 in order; nothing here depends on the order),
/// and unknown members are ignored, the v2 keys v3 dropped among them. It is damaged only for a missing member or a wrong
/// JSON type (hardwareId may also be null or absent), a null expires, an empty id, features or activationId, a dkh that
/// isn't 32 bytes, machines without exactly one entry, or an fmt that differs from the envelope's format.</item>
/// </list>
/// Dates are exact "yyyy-MM-dd" and times exact "yyyy-MM-ddTHH:mm:ssZ", read in the invariant culture as UTC.
/// </summary>
internal sealed class LicenseTerms
{
    private LicenseTerms(SignedDocument document) => Document = document;

    /// <summary>The verified document these terms come from.</summary>
    public SignedDocument Document { get; }
    /// <summary>The envelope's format: <see cref="LicenseFormats.License1"/> or <see cref="LicenseFormats.License2"/>.</summary>
    public string Format => Document.Format;
    /// <summary>The envelope's key id (null for v1).</summary>
    public string? Kid => Document.Kid;
    /// <summary>Lowercase hex SHA-256 of the payload bytes.</summary>
    public string PayloadSha256 => Document.PayloadSha256;
    public bool IsV1 => Format == LicenseFormats.License1;

    /// <summary>The license number ("FSL-YYYYMMDD-XXXXXX"; v1: the internal tool's id).</summary>
    public string Id { get; private init; } = "";
    public string Licensee { get; private init; } = "";
    /// <summary>v1: "studio" or "sdk", informational. v2: "" (one license covers every product).</summary>
    public string Product { get; private init; } = "";
    /// <summary>The features the file lists. Informational: any valid file grants every feature (spec §2, §8.7).</summary>
    public IReadOnlyList<string> Features { get; private init; } = [];
    public bool WhiteLabel { get; private init; }
    /// <summary>v1: its "issued" day (default when absent). v2: the UTC day of <see cref="IssuedAt"/>.</summary>
    public DateOnly Issued { get; private init; }
    /// <summary>The last valid day (UTC); 9999-12-31 (<see cref="DateOnly.MaxValue"/>) for a perpetual v2 file, so nothing
    /// may add days to it. Null only for a v1 file without an end.</summary>
    public DateOnly? Expires { get; private init; }
    /// <summary>The computers (m1) it is bound to: exactly one for v2; for v1, empty = any computer.</summary>
    public IReadOnlyList<string> Machines { get; private init; } = [];
    /// <summary>The bound computer's h1 (v2, Windows only), else null.</summary>
    public string? HardwareId { get; private init; }
    /// <summary>A trial license (v2); always false for v1.</summary>
    public bool Trial { get; private init; }
    /// <summary>When the server signed it (v2): orders the files of one activation, the newer winning. Null for v1.</summary>
    public DateTimeOffset? IssuedAt { get; private init; }
    /// <summary>The activation the file belongs to (v2): tombstones, marks and check-ins name it by this id. Null for v1,
    /// which has no activation.</summary>
    public string? ActivationId { get; private init; }
    /// <summary>SHA-256 of the deactivation key of the client that requested the file (v2 "dkh", 32 bytes): how an
    /// imported file is matched to its request. Null for v1.</summary>
    public byte[]? DeactivationKeyHash { get; private init; }

    /// <summary>Whether the file lists <paramref name="feature"/> (v1: case-insensitive; v2: exact). It doesn't decide
    /// anything: a valid license grants every feature.</summary>
    public bool HasFeature(string feature) =>
        Features.Contains(feature, IsV1 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Verifies and reads a license file's text.</summary>
    public static LicenseTerms Read(string text) => Parse(SignedDocument.Verify(text, LicenseFormats.LicenseFiles));

    /// <summary>Reads the terms of a verified license document; throws <see cref="LicenseException"/> (damaged) when the
    /// payload doesn't fit its format.</summary>
    public static LicenseTerms Parse(SignedDocument document) => document.Format switch
    {
        LicenseFormats.License1 => ParseV1(document),
        LicenseFormats.License2 => ParseV2(document),
        _ => throw LicenseException.NotALicense(),
    };

    private static LicenseTerms ParseV1(SignedDocument document)
    {
        var p = document.Payload;
        if (p.ContainsKey("fmt") || LicenseFormats.V2OnlyFields.Any(p.ContainsKey)) throw LicenseException.Damaged();
        return new LicenseTerms(document)
        {
            Id = OptionalString(p, "id") ?? "",
            Licensee = OptionalString(p, "licensee") ?? "",
            Product = OptionalString(p, "product") ?? "",
            Features = OptionalStrings(p, "features") ?? [],
            WhiteLabel = OptionalBool(p, "whiteLabel") ?? false,
            Issued = OptionalString(p, "issued") is { Length: > 0 } issued ? Date(issued) : default,
            Expires = OptionalString(p, "expires") is { Length: > 0 } expires ? Date(expires) : null,
            Machines = OptionalStrings(p, "machines") ?? [],
        };
    }

    // §3.4, the client's lenient rules: the 12 keys by name, each with its exact JSON type; hardwareId may be null or
    // absent; every other member is ignored
    private static LicenseTerms ParseV2(SignedDocument document)
    {
        var p = document.Payload;
        if (RequiredString(p, "fmt") != document.Format) throw LicenseException.Damaged();
        var issuedAt = Time(RequiredString(p, "issuedAt"));
        var terms = new LicenseTerms(document)
        {
            Id = RequiredString(p, "id", nonEmpty: true),
            Licensee = RequiredString(p, "licensee"),
            Features = RequiredStrings(p, "features"),
            WhiteLabel = RequiredBool(p, "whiteLabel"),
            Trial = RequiredBool(p, "trial"),
            Expires = Date(RequiredString(p, "expires")),
            IssuedAt = issuedAt,
            Issued = DateOnly.FromDateTime(issuedAt.UtcDateTime),
            Machines = RequiredStrings(p, "machines"),
            HardwareId = OptionalString(p, "hardwareId"),
            ActivationId = RequiredString(p, "activationId", nonEmpty: true),
            DeactivationKeyHash = RequiredBase64(p, "dkh", 32),
        };
        // features is non-empty, and the file is bound to exactly one computer
        if (terms.Features.Count == 0 || terms.Machines.Count != 1) throw LicenseException.Damaged();
        return terms;
    }

    // ---- JSON members: "required" = present with the right type; "optional" = also absent or null --------------------

    private static bool IsNull(JToken? token) => token is null || token.Type == JTokenType.Null;

    private static string RequiredString(JObject o, string name, bool nonEmpty = false) =>
        o[name] is JValue { Type: JTokenType.String, Value: string s } && (!nonEmpty || s.Length > 0) ? s : throw LicenseException.Damaged();

    private static string? OptionalString(JObject o, string name) =>
        IsNull(o[name]) ? null : RequiredString(o, name);

    private static IReadOnlyList<string> RequiredStrings(JObject o, string name)
    {
        if (o[name] is not JArray array) throw LicenseException.Damaged();
        var list = new List<string>(array.Count);
        foreach (var item in array)
            list.Add(item is JValue { Type: JTokenType.String, Value: string s } ? s : throw LicenseException.Damaged());
        return list.AsReadOnly();
    }

    private static IReadOnlyList<string>? OptionalStrings(JObject o, string name) =>
        IsNull(o[name]) ? null : RequiredStrings(o, name);

    private static bool RequiredBool(JObject o, string name) =>
        o[name] is JValue { Type: JTokenType.Boolean, Value: bool b } ? b : throw LicenseException.Damaged();

    private static bool? OptionalBool(JObject o, string name) =>
        IsNull(o[name]) ? null : RequiredBool(o, name);

    private static byte[] RequiredBase64(JObject o, string name, int length) =>
        StrictBase64.Decode(o[name]) is { } bytes && bytes.Length == length ? bytes : throw LicenseException.Damaged();

    private static DateOnly Date(string text) => TryParseDate(text, out var day) ? day : throw LicenseException.Damaged();

    private static DateTimeOffset Time(string text) => TryParseTime(text, out var time) ? time : throw LicenseException.Damaged();

    /// <summary>A licensing day: exactly "yyyy-MM-dd", ASCII digits, a real calendar day.</summary>
    internal static bool TryParseDate(string? text, out DateOnly day)
    {
        day = default;
        return text != null && Shape(text, "dddd-dd-dd") &&
               DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    /// <summary>A licensing time: exactly "yyyy-MM-ddTHH:mm:ssZ", UTC.</summary>
    internal static bool TryParseTime(string? text, out DateTimeOffset time)
    {
        time = default;
        return text != null && Shape(text, "dddd-dd-ddTdd:dd:ddZ") &&
               DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }

    // 'd' = an ASCII digit, anything else = itself
    private static bool Shape(string text, string pattern)
    {
        if (text.Length != pattern.Length) return false;
        for (int i = 0; i < text.Length; i++)
            if (pattern[i] == 'd' ? text[i] is < '0' or > '9' : text[i] != pattern[i]) return false;
        return true;
    }
}
