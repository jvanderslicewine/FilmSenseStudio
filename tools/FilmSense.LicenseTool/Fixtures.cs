using System.Text;
using FilmSense.Licensing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.LicenseTool;

/// <summary>Runs a document through the engine's checks (SignedDocument, LicenseTerms, LicenseValidator) and names the
/// outcome with the fixtures' machine-readable codes (test-fixtures/licensing/README.md, "Result codes").</summary>
internal static class CaseRunner
{
    private static readonly UTF8Encoding Utf8Strict = new(false, true);

    /// <summary>The statuses a CheckIn-1 answer may have (licensing spec §3.6). Any other comes from a newer server, and
    /// the answer is ignored.</summary>
    public static readonly IReadOnlyList<string> CheckInStatuses = CheckInStatus.All;

    public static string Code(LicenseFailure reason) => reason switch
    {
        LicenseFailure.Damaged => "damaged",
        LicenseFailure.NotALicense => "not-a-license",
        LicenseFailure.UnknownKey => "update-needed",
        LicenseFailure.BadSignature => "signature",
        LicenseFailure.Deactivated => "deactivated",
        LicenseFailure.Removed => "removed",
        LicenseFailure.Revoked => "revoked",
        LicenseFailure.Suspended => "suspended",
        // an expired mark and a passed date are one fixture code; the clock-ahead text is the license store's, in place
        // of an expiry refusal, and the validator never raises it
        LicenseFailure.Ended or LicenseFailure.Expired or LicenseFailure.Clock => "expired",
        LicenseFailure.OtherComputer => "other-computer",
        LicenseFailure.HardwareChanged => "hardware-changed",
        LicenseFailure.MachineIdUnavailable => "machine-id-unavailable",
        _ => reason.ToString(),
    };

    /// <summary>A file's bytes as text: strict UTF-8 with a BOM kept (so it fails as JSON); null when not UTF-8.</summary>
    public static string? Text(byte[] bytes)
    {
        try { return Utf8Strict.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>A license file: "valid", or the code of the first check that fails (spec §8.3 steps 1–6; with
    /// <paramref name="feature"/>, Require(feature), which checks the same). <c>Terms</c> is set once the payload has been
    /// read.</summary>
    public static (string Code, string Message, LicenseTerms? Terms) License(string? text, LicenseContext context, string? feature = null)
    {
        LicenseTerms? terms = null;
        try
        {
            if (text == null) throw LicenseException.Damaged();
            terms = LicenseTerms.Parse(SignedDocument.Verify(text, LicenseFormats.LicenseFiles));
            if (feature != null) LicenseValidator.Require(terms, feature, context);
            else LicenseValidator.EnsureValid(terms, context);
            return ("valid", "", terms);
        }
        catch (LicenseException ex) { return (Code(ex.Reason), ex.Message, terms); }
    }

    /// <summary>A check-in response (spec §3.6: the client acts only on a signed answer to the request it is waiting for):
    /// "valid" for a verified FilmSense-CheckIn-1 whose payload has a string activationId and nonce, a valid serverTime and
    /// one of the five statuses, and whose nonce is <paramref name="requestNonce"/> and activationId
    /// <paramref name="requestActivationId"/>; anything else is "ignored". A null nonce or activation id never matches.
    /// (The fourth rule, a serverTime later than the last answer applied, needs the store's state.) The engine's own
    /// reading, CheckInAnswer.TryVerify, so the fixtures check the code clients run.</summary>
    public static (string Code, string Message) CheckIn(string? text, string? requestNonce, string? requestActivationId) =>
        CheckInAnswer.TryVerify(text, requestNonce, requestActivationId, out string why) != null ? ("valid", "") : ("ignored", why);

    /// <summary>Has(feature) with only this file installed, the reference rule for the fixtures' "entitlements" (spec §8.7):
    /// a valid file grants every feature, whatever its own list says; any other file grants none.</summary>
    public static bool Has(string feature, string code) => code == "valid";
}

/// <summary>
/// <c>fslicense verify-fixtures &lt;dir&gt; [--compiled-trust]</c>: the cross-language check (licensing spec §10 step 4)
/// against the website's fixtures (test-fixtures/licensing, made by scripts/licensing/make-fixtures.ts; its README is the
/// contract). Every case of &lt;dir&gt;/expected.json runs through the engine with its context and must give its
/// expected code (and its expected entitlements); every machine id must match; every label case of
/// &lt;dir&gt;/client/labels.json must clean to its expected label (<see cref="Labels"/>). Trusts the keys in
/// &lt;dir&gt;/trust.json, or with --compiled-trust only the keys compiled into this build (for the dev-key fixtures).
/// </summary>
internal static class VerifyFixtures
{
    private const string FixturesFormat = "FilmSense-LicenseFixtures-1", TrustFormat = "FilmSense-LicenseFixtureTrust-1";

    /// <summary>The keys of a case's context, all of them, in this order.</summary>
    internal static readonly IReadOnlyList<string> ContextKeys =
        ["utcNow", "m1", "h1", "legacyId", "tombstones", "marks", "checkinNonce", "checkinActivationId"];

    public static int Run(string dir, bool compiledTrust)
    {
        dir = Path.GetFullPath(dir);
        JObject expected;
        JObject? trustFile = null;
        IDisposable? trust = null;
        try
        {
            expected = ReadJson(Path.Combine(dir, "expected.json")) as JObject ?? throw new InvalidDataException("expected.json is not an object.");
            if (!compiledTrust)
            {
                trustFile = ReadJson(Path.Combine(dir, "trust.json")) as JObject ?? throw new InvalidDataException("trust.json is not an object.");
                trust = LicenseTrust.UseForTesting(ReadTrust(trustFile));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"verify-fixtures: {ex.Message}");
            return 1;
        }

        int pass = 0, fail = 0;
        void Report(bool ok, string line)
        {
            if (ok) pass++; else fail++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {line}");
        }
        try
        {
            Console.WriteLine($"verify-fixtures {dir}");
            Console.WriteLine($"trust: {(compiledTrust ? "compiled (" + LicenseTrust.BuildMarker + ")" : "trust.json")}: [{string.Join(", ", LicenseTrust.Keys.Select(k => k.Kid))}]" +
                              $"; untrusted: [{string.Join(", ", (expected["untrustedKeys"] as JArray ?? []).Select(k => (string?)k["kid"]))}]");

            // the file shapes, and the formats each kind of read accepts
            if ((string?)expected["format"] != FixturesFormat) Report(false, $"expected.json format is {(string?)expected["format"] ?? "missing"}, not {FixturesFormat}");
            if (trustFile != null && (string?)trustFile["format"] != TrustFormat) Report(false, $"trust.json format is {(string?)trustFile["format"] ?? "missing"}, not {TrustFormat}");
            if (expected["readFormats"] is JObject readFormats)
            {
                Report(Strings(readFormats["license"]).SequenceEqual(LicenseFormats.LicenseFiles) &&
                       Strings(readFormats["checkin"]).SequenceEqual(LicenseFormats.CheckInResponses),
                       $"readFormats: license [{string.Join(", ", LicenseFormats.LicenseFiles)}], checkin [{string.Join(", ", LicenseFormats.CheckInResponses)}]");
            }

            foreach (var entry in (expected["cases"] as JArray ?? []).OfType<JObject>())
            {
                var (name, want, got, message) = RunCase(dir, entry, out var entitlementFailures);
                bool ok = got == want && entitlementFailures.Count == 0;
                string detail = got != want && message.Length > 0 ? $"  ({message})" : "";
                Report(ok, $"{name}  expect={want} got={got}{detail}{string.Concat(entitlementFailures.Select(f => "  " + f))}");
            }
            foreach (var m in (expected["machineIds"] as JArray ?? []).OfType<JObject>())
            {
                string raw = (string?)m["raw"] ?? "", want = (string?)m["expect"] ?? "", got = MachineIdentity.FromRaw(raw);
                Report(got == want, $"machine id of {JsonConvert.ToString(raw)}  expect={want} got={got}");
            }
            foreach (var (ok, line) in Labels(dir)) Report(ok, line);
            Console.WriteLine($"{pass} passed, {fail} failed");
            return fail == 0 && pass > 0 ? 0 : 1;
        }
        finally { trust?.Dispose(); }
    }

    private static (string Name, string Want, string Got, string Message) RunCase(string dir, JObject entry, out List<string> entitlementFailures)
    {
        entitlementFailures = [];
        string file = (string?)entry["file"] ?? "";
        string name = (string?)entry["id"] ?? file;
        string want = (string?)entry["expect"] ?? "?";
        try
        {
            var context = entry["context"] as JObject ?? throw new InvalidDataException("no context");
            var ctx = Context(context);
            string? text = CaseRunner.Text(File.ReadAllBytes(Path.Combine(dir, file)));
            if ((string?)entry["read"] == "checkin")
            {
                var (code, message) = CaseRunner.CheckIn(text, Str(context, "checkinNonce"), Str(context, "checkinActivationId"));
                return (name, want, code, message);
            }
            var (got, msg, _) = CaseRunner.License(text, ctx);
            foreach (var p in (entry["entitlements"] as JObject)?.Properties() ?? [])
            {
                bool has = CaseRunner.Has(p.Name, got);
                if (has != (bool)p.Value) entitlementFailures.Add($"Has({p.Name}) expect={(bool)p.Value} got={has}");
            }
            return (name, want, got, msg);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException)
        {
            return (name, want, "error", ex.Message);
        }
    }

    /// <summary>The case context: exactly <see cref="ContextKeys"/>, in that order. utcNow; m1 (null when this computer's id
    /// can't be read); h1; legacyId; tombstones [{ id, activationId, reason }] and marks [{ id, activationId, status }], both
    /// matched by activation id (id is for people; each activation id at most once); checkinNonce and checkinActivationId
    /// (the request a check-in case answers).</summary>
    internal static LicenseContext Context(JObject c)
    {
        var keys = c.Properties().Select(p => p.Name).ToList();
        if (!keys.SequenceEqual(ContextKeys))
            throw new InvalidDataException($"context keys are [{string.Join(", ", keys)}], not [{string.Join(", ", ContextKeys)}]");

        var tombstones = new Dictionary<string, TombstoneReason>(StringComparer.Ordinal);
        foreach (var t in c["tombstones"] as JArray ?? throw new InvalidDataException("context.tombstones is not a list"))
        {
            string activationId = Str(t as JObject, "activationId") ?? throw new InvalidDataException("a tombstone without activationId");
            var reason = Str(t as JObject, "reason") switch
            {
                "deactivated" => TombstoneReason.Deactivated,
                "removed" => TombstoneReason.Removed,
                "revoked" => TombstoneReason.Revoked,
                var other => throw new InvalidDataException($"unknown tombstone reason \"{other}\""),
            };
            if (!tombstones.TryAdd(activationId, reason)) throw new InvalidDataException($"two tombstones for {activationId}");
        }
        var marks = new Dictionary<string, LicenseMark>(StringComparer.Ordinal);
        foreach (var m in c["marks"] as JArray ?? throw new InvalidDataException("context.marks is not a list"))
        {
            string activationId = Str(m as JObject, "activationId") ?? throw new InvalidDataException("a mark without activationId");
            var status = Str(m as JObject, "status") switch
            {
                "suspended" => LicenseMark.Suspended,
                "expired" => LicenseMark.Expired,
                var other => throw new InvalidDataException($"unknown mark status \"{other}\""),
            };
            if (!marks.TryAdd(activationId, status)) throw new InvalidDataException($"two marks for {activationId}");
        }
        return new LicenseContext
        {
            Clock = new FixedClock(Time(Str(c, "utcNow")) ?? throw new InvalidDataException("context.utcNow is missing")),
            M1 = Str(c, "m1"),
            H1 = Str(c, "h1"),
            LegacyId = Str(c, "legacyId"),
            Tombstones = tombstones,
            Marks = marks,
        };
    }

    private const string LabelsFormat = "FilmSense-LabelFixtures-1";

    /// <summary>
    /// client/labels.json, the label cases FS Studio and the server share (spec §3.5, §5.4 step 1): each case's input must
    /// clean to its expect with <see cref="ClientDocuments.CleanLabel(string?)"/>, as the server's clientLabel makes it (the
    /// website's client-docs.test.ts checks that side). A case with sentWithoutNfc gives the label a client that can't
    /// normalize (invariant globalization, like the filmsense CLI) sends for the input: the C# side must make it, and the
    /// website's test checks that the server's clientLabel makes expect from it. A case holding a lone surrogate gives its
    /// input as inputUnits, its UTF-16 code units, because Newtonsoft reads a lone surrogate escape as U+FFFD. The main
    /// fixtures folder has a client folder, so the file must be there; a dev-key fixtures folder has none, and the label
    /// cases are skipped.
    /// </summary>
    internal static List<(bool Ok, string Line)> Labels(string dir)
    {
        string clientDir = Path.Combine(dir, "client");
        if (!Directory.Exists(clientDir)) return [];
        static string Shown(string s) => JsonConvert.ToString(s, '"', StringEscapeHandling.EscapeNonAscii);
        var lines = new List<(bool, string)>();
        try
        {
            var labels = ReadJson(Path.Combine(clientDir, "labels.json")) as JObject ?? throw new InvalidDataException("client/labels.json is not an object.");
            if ((string?)labels["format"] != LabelsFormat) lines.Add((false, $"client/labels.json format is {(string?)labels["format"] ?? "missing"}, not {LabelsFormat}"));
            var cases = (labels["cases"] as JArray ?? []).OfType<JObject>().ToList();
            if (cases.Count == 0) lines.Add((false, "client/labels.json has no cases"));
            foreach (var c in cases)
            {
                string id = Str(c, "id") ?? "?";
                string? input = c["inputUnits"] is JArray units ? new string(units.Select(u => (char)(int)u).ToArray()) : Str(c, "input");
                string? want = Str(c, "expect");
                if (input is null || want is null)
                {
                    lines.Add((false, $"label {id}: no input or expect"));
                    continue;
                }
                string got = ClientDocuments.CleanLabel(input);
                lines.Add((got == want, $"label {id}: {Shown(input)}  expect={Shown(want)}{(got == want ? "" : $" got={Shown(got)}")}"));
                if (c["sentWithoutNfc"] is { } sentToken)
                {
                    string? sent = Str(c, "sentWithoutNfc");
                    string gotSent = ClientDocuments.CleanLabel(input, normalize: false);
                    lines.Add((sent != null && gotSent == sent,
                               $"label {id} without NFC: sends {(sent is null ? $"(not a string: {sentToken.Type})" : Shown(sent))}{(gotSent == sent ? "" : $" got={Shown(gotSent)}")}"));
                }
            }
            if (cases.Count > 0 && !cases.Any(c => c["sentWithoutNfc"] != null))
                lines.Add((false, "client/labels.json has no sentWithoutNfc case"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            lines.Add((false, $"client/labels.json: {ex.Message}"));
        }
        return lines;
    }

    /// <summary>trust.json: { format, keys: [{ kid, publicKey (SPKI base64), formats, kidlessFormats }] }.</summary>
    internal static List<TrustedKey> ReadTrust(JObject trust) =>
        (trust["keys"] as JArray ?? throw new InvalidDataException("trust.json has no keys."))
        .OfType<JObject>()
        .Select(k => new TrustedKey(
            Str(k, "kid") ?? throw new InvalidDataException("trust.json: a key without a kid."),
            Str(k, "publicKey") ?? throw new InvalidDataException("trust.json: a key without a publicKey."),
            Strings(k["formats"]),
            Strings(k["kidlessFormats"])))
        .ToList();

    // dates stay text (Newtonsoft's default would turn "utcNow" into a local DateTime)
    private static JToken ReadJson(string path)
    {
        using var reader = new JsonTextReader(new StringReader(File.ReadAllText(path))) { DateParseHandling = DateParseHandling.None };
        return JToken.ReadFrom(reader);
    }

    private static List<string> Strings(JToken? t) => t is JArray a ? a.Select(x => (string?)x).OfType<string>().ToList() : [];

    private static string? Str(JObject? o, string name) => o?[name] is JValue { Type: JTokenType.String, Value: string s } ? s : null;

    private static DateTimeOffset? Time(string? text) =>
        text == null ? null : LicenseTerms.TryParseTime(text, out var t) ? t : throw new FormatException($"not a licensing time: {text}");
}
