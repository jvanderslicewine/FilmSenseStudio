using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FilmSense.Licensing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SdkMachineIdentity = FilmSense.Sdk.Licensing.MachineIdentity;

namespace FilmSense.LicenseTool;

/// <summary>
/// <c>fslicense selfcheck</c>: signs documents with throwaway in-memory P-256 keys (never written anywhere) and checks
/// every rule of the verifier and the validator (licensing spec §3.2–3.4, §3.6, §3.10, §8.3), in several cultures, plus
/// the terms a file gives, the refusal texts, the machine id and how the engine and the SDK read it, strict base64, the
/// SDK's License façade (on a temporary folder, network calls off) and the compiled trust. Exit code 1 on any failure.
/// </summary>
internal static class SelfCheck
{
    private const string L1 = LicenseFormats.License1, L2 = LicenseFormats.License2, C1 = LicenseFormats.CheckIn1;
    private static readonly DateTimeOffset Now = new(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly string M1 = MachineIdentity.FromRaw("SELFCHECK-PC-1");
    private static readonly string OtherM1 = MachineIdentity.FromRaw("SELFCHECK-PC-2");
    private static readonly string LegacyId = MachineIdentity.FromRaw("selfcheck-host");
    private const string H1 = "FS-0123456789ABCDEF0123", OtherH1 = "FS-FFEEDDCCBBAA99887766";
    private const string LicenseNumber = "FSL-20261115-AB12CD", NoEnd = "9999-12-31";
    private const string ActivationId = "cmselfcheck0000000000001", OtherActivationId = "cmselfcheck0000000000002";
    private static int _pass, _fail;

    private sealed class Key(string kid) : IDisposable
    {
        public string Kid { get; } = kid;
        private readonly ECDsa _ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public string PublicKey => Convert.ToBase64String(_ec.ExportSubjectPublicKeyInfo());
        public byte[] Sign(byte[] data) => _ec.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        public byte[] SignDer(byte[] data) => _ec.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        public void Dispose() => _ec.Dispose();
    }

    /// <summary>A case: a license file, or with <paramref name="Request"/> a check-in response to that request.</summary>
    private sealed record Case(string Name, string? Text, LicenseContext Context, string Expect, string? Feature = null,
                               string? MessageHas = null, CheckInRequest? Request = null);

    /// <summary>The check-in request a response answers: its nonce and activation id (null never matches).</summary>
    private sealed record CheckInRequest(string? Nonce, string? ActivationId);

    /// <summary>A clock that throws when it is read: shows which files never read the clock.</summary>
    private sealed class ThrowingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("The clock was read.");
    }

    private static JObject Also(this JObject o, Action<JObject> edit)
    {
        edit(o);
        return o;
    }

    /// <summary>A clock the checks move by hand: wall time and timestamps advance together.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private TimeSpan _elapsed;
        public void Advance(TimeSpan by) => _elapsed += by;
        public override DateTimeOffset GetUtcNow() => start + _elapsed;
        public override long GetTimestamp() => _elapsed.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    public static int Run()
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(Now);
        Console.WriteLine($"selfcheck: {LicenseTrust.BuildMarker}, local time zone {TimeZoneInfo.Local.Id} " +
                          $"(UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset:hh\\:mm}), throwaway keys only");
        Units();
        ClientDocs();
        Messages();
        MachineIdReads();
        SdkMachineIdForwards();
        CompiledTrust();

        using var prod = new Key("t-prod");
        using var next = new Key("t-next");
        using var dev = new Key("t-dev");
        using var rogue = new Key("t-rogue");
        var cases = Cases(prod, next, dev, rogue);
        using (LicenseTrust.UseForTesting(
        [
            TrustedKey.Production(prod.Kid, prod.PublicKey),
            TrustedKey.Production(next.Kid, next.PublicKey),
            new TrustedKey(dev.Kid, dev.PublicKey, [L1, L2, C1], kidlessFormats: [L1]),
        ]))
        {
            TermsRead(prod, dev);
            MachineDetails(prod);
            EndedAndExpired(prod);
            SdkFacade(prod, dev);
            var original = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
            try
            {
                foreach (var culture in new[] { "", "th-TH", "ar-SA", "fa-IR", "de-DE" })
                {
                    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                    int before = _fail;
                    foreach (var c in cases) RunCase(c, verbose: culture == "");
                    Console.WriteLine($"cases in culture \"{(culture == "" ? "invariant" : culture)}\": {cases.Count}, failed {_fail - before}");
                }
            }
            finally { (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = original; }
        }
        Check("UseForTesting scope restores the compiled keys", LicenseTrust.Keys.SequenceEqual(LicenseTrust.CompiledKeys));

        Console.WriteLine($"selfcheck: {_pass} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    private static void RunCase(Case c, bool verbose)
    {
        string code, message;
        try
        {
            (code, message) = c.Request is { } request
                ? CaseRunner.CheckIn(c.Text, request.Nonce, request.ActivationId)
                : Drop(CaseRunner.License(c.Text, c.Context, c.Feature));
        }
        catch (Exception ex) { (code, message) = ("exception", $"{ex.GetType().Name}: {ex.Message}"); }   // e.g. date math past 9999-12-31, or a clock read
        bool ok = code == c.Expect && (c.MessageHas == null || message.Contains(c.MessageHas, StringComparison.Ordinal));
        if (ok) _pass++; else _fail++;
        if (verbose || !ok)
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {c.Name}  expect={c.Expect} got={code}" +
                              (!ok || c.MessageHas != null ? $"  \"{message}\"" : "") + (ok ? "" : $" [{CultureInfo.CurrentCulture.Name}]"));
    }

    private static (string, string) Drop((string Code, string Message, LicenseTerms? Terms) r) => (r.Code, r.Message);

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) _pass++; else _fail++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(ok || detail.Length == 0 ? "" : "  " + detail)}");
    }

    // ---- unit checks ------------------------------------------------------------------------------------------------

    private static void Units()
    {
        Check("machine id: TEST-GUID-1234 -> FS-7AED32C17F636AF012DA", MachineIdentity.FromRaw("TEST-GUID-1234") == "FS-7AED32C17F636AF012DA");
        Check("machine id: trimmed and uppercased first", MachineIdentity.FromRaw("  test-guid-1234\t") == "FS-7AED32C17F636AF012DA");
        var ids = MachineIdentity.Snapshot;
        Check($"machine id: this computer has the FS-<20 hex> shape ({ids.Source})",
              ids.Id is { Length: 23 } id && id.StartsWith("FS-", StringComparison.Ordinal) && id[3..].All(Uri.IsHexDigit), ids.Id ?? "null");
        // the SDK's id forwards to the engine's (spec §8.1): m1, or the host-name id when the OS id can't be read; on Windows
        // and macOS that is also the v1 SDK's id (the legacy id), so v1 files bound to it keep matching
        string sdkId = FilmSense.Sdk.Licensing.MachineIdentity.Current;
        Check($"machine id: the SDK's id ({sdkId}) is the engine's id here", ids.Id == sdkId, ids.Id ?? "null");
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            Check("machine id: on Windows and macOS the SDK's id is the legacy (v1) id", ids.LegacyId == sdkId, ids.LegacyId ?? "null");

        foreach (var (text, ok) in new[]
                 {
                     ("QUJD", true), ("QUI=", true), ("QQ==", true), ("", false), ("QUJ", false), ("QUI", false), ("QQ=", false),
                     ("QR==", false), ("QUJ=", false), ("QU I=", false), ("QUI=\n", false), ("QUJD\n", false), ("QU-_", false),
                     ("Q===", false), ("====", false), ("QUJD====", false), ("=QUJ", false),
                 })
            Check($"strict base64: \"{text.Replace("\n", "\\n")}\" {(ok ? "accepted" : "refused")}", (StrictBase64.Decode(text) != null) == ok);

        Check("strict JSON: plain object", StrictJson.TryParseObject("{\"a\":1}") != null);
        foreach (var bad in new[] { "[1]", "\"x\"", "{\"a\":1,}", "{'a':1}", "{a:1}", "{\"a\":NaN}", "{\"a\":0x1}", "{\"a\":01}",
                                    "{/*c*/\"a\":1}", "{\"a\":1}{}", "{\"a\":1,\"a\":2}", "\uFEFF{\"a\":1}", "{\u00A0\"a\":1}", "" })
            Check($"strict JSON refuses {bad.Replace("\uFEFF", "<BOM>").Replace("\u00A0", "<NBSP>")}", StrictJson.TryParseObject(bad) == null);
        Check("strict JSON keeps ISO dates as text",
              StrictJson.TryParseObject("{\"t\":\"2026-11-15T12:00:00Z\"}")?["t"]?.Type == JTokenType.String);
    }

    // the client documents (spec §3.5): exactly the listed members, in order, compact UTF-8 without a BOM, kids from the
    // compiled trust; values the server's schema would refuse are refused here, and the label is cleaned as the server
    // cleans it. The website's client-docs test checks samples of them against the zod schemas (make-client-fixtures)
    private static void ClientDocs()
    {
        byte[] dk = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        string dkh = ClientDocuments.DeactivationKeyHash(dk);
        Check("client documents: the dkh of the bytes 0x00..0x1f is §3.7's vector", dkh == "Yw3NKWbEM2aRElRIu7JbT/QSpJxzLbLIq8G4WBvXEN0=");
        var machine = new ClientMachine(M1, H1);
        var proof = new DeactivationProof(ActivationId, dk);
        string nonce = ClientDocuments.NewNonce();
        string license = "{\n  \"format\": \"FilmSense-License-2\"\n}\n";
        var docs = new (string Name, string Text, string[] Members)[]
        {
            ("Activate-1", ClientDocuments.Activate(" FSK-K7Q4M-XH2PZ-9WJ3R-TV8CD\n", machine, "windows", "Lab PC 7", dkh, null),
             ["fmt", "licenseKey", "machine", "os", "label", "dkh", "kids", "retire"]),
            ("Activate-1 with retire", ClientDocuments.Activate("FSK-K7Q4M-XH2PZ-9WJ3R-TV8CD", machine, "windows", "", dkh, proof),
             ["fmt", "licenseKey", "machine", "os", "label", "dkh", "kids", "retire"]),
            ("CheckIn-Request-1", ClientDocuments.CheckInRequest(license, nonce, "macos"), ["fmt", "license", "nonce", "os", "kids"]),
            ("Deactivation-1", ClientDocuments.Deactivation(proof), ["fmt", "activationId", "key"]),
            ("LicenseRequest-1", ClientDocuments.LicenseRequest(new ClientMachine(M1, null), "linux", "Cleanroom", dkh, null),
             ["fmt", "machine", "os", "label", "dkh", "kids"]),
            ("LicenseRequest-1 with retire", ClientDocuments.LicenseRequest(machine, "windows", "Cleanroom", dkh, proof),
             ["fmt", "machine", "os", "label", "dkh", "kids", "retire"]),
        };
        foreach (var (name, text, members) in docs)
        {
            var o = StrictJson.TryParseObject(text);
            byte[] bytes = ClientDocuments.Utf8(text);
            Check($"client documents: {name} has exactly {string.Join(", ", members)}, in order",
                  o != null && o.Properties().Select(p => p.Name).SequenceEqual(members), text);
            Check($"client documents: {name} is compact UTF-8 without a BOM, kids = the compiled trust's",
                  bytes[0] == (byte)'{' && text == o!.ToString(Formatting.None) && !text.EndsWith('\n') &&
                  (o["kids"] is not JArray kids || kids.Select(k => (string?)k).SequenceEqual(LicenseTrust.Kids)));
        }
        var activate = JObject.Parse(docs[0].Text);
        Check("client documents: Activate-1 writes \"retire\": null, the key as typed (trimmed), machine {m1, h1}",
              activate["retire"]?.Type == JTokenType.Null && (string?)activate["licenseKey"] == "FSK-K7Q4M-XH2PZ-9WJ3R-TV8CD" &&
              activate["machine"] is JObject m && m.Properties().Select(p => p.Name).SequenceEqual(["m1", "h1"]) && (string?)m["h1"] == H1);
        Check("client documents: retire is a whole Deactivation-1 object, the same as the standalone document",
              JToken.DeepEquals(JObject.Parse(docs[1].Text)["retire"], JObject.Parse(docs[3].Text)) &&
              JToken.DeepEquals(JObject.Parse(docs[5].Text)["retire"], JObject.Parse(docs[3].Text)));
        Check("client documents: a Deactivation-1 built again is the same text", ClientDocuments.Deactivation(proof) == docs[3].Text);
        Check("client documents: a new nonce is base64url of 16 random bytes; a new deactivation key is 32 random bytes",
              nonce.Length == 22 && ClientDocuments.IsNonce(nonce) && ClientDocuments.NewNonce() != nonce &&
              ClientDocuments.NewDeactivationKey() is { Length: 32 } k1 && !k1.SequenceEqual(ClientDocuments.NewDeactivationKey()));
        Check("client documents: IsNonce refuses padding, standard base64 and other lengths",
              !ClientDocuments.IsNonce(nonce + "==") && !ClientDocuments.IsNonce(Convert.ToBase64String(new byte[16])) && !ClientDocuments.IsNonce(nonce[..21]) &&
              ClientDocuments.IsNonce("AAECAwQFBgcICQoLDA0ODw") && !ClientDocuments.IsNonce("AAECAwQFBgcICQoLDA0ODx"));

        foreach (var (what, build) in new (string, Action)[]
                 {
                     ("a lowercase m1", () => ClientDocuments.Activate("k", new ClientMachine(M1.ToLowerInvariant(), null), "windows", "", dkh, null)),
                     ("an h1 of the wrong shape", () => ClientDocuments.LicenseRequest(new ClientMachine(M1, "FS-123"), "windows", "", dkh, null)),
                     ("an unknown os", () => ClientDocuments.Activate("k", machine, "Windows", "", dkh, null)),
                     ("a dkh of 31 bytes", () => ClientDocuments.Activate("k", machine, "windows", "", B64(31, 1), null)),
                     ("an empty license key", () => ClientDocuments.Activate("   ", machine, "windows", "", dkh, null)),
                     ("a license key of 65 characters", () => ClientDocuments.Activate(new string('K', 65), machine, "windows", "", dkh, null)),
                     ("a license text of 8,193 characters", () => ClientDocuments.CheckInRequest(new string('x', 8193), nonce, "windows")),
                     ("a padded nonce", () => ClientDocuments.CheckInRequest(license, nonce + "==", "windows")),
                     ("a retire key of 31 bytes", () => ClientDocuments.Deactivation(new DeactivationProof(ActivationId, new byte[31]))),
                     ("an activation id of 65 characters", () => ClientDocuments.Deactivation(new DeactivationProof(new string('a', 65), dk))),
                 })
        {
            string error = "";
            try { build(); }
            catch (ArgumentException ex) { error = ex.Message; }
            Check($"client documents: refuses {what}", error.Length > 0);
        }
        Check("client documents: a license text of exactly 8,192 characters is accepted", ClientDocuments.CheckInRequest(new string('x', 8192), nonce, "windows").Length > 8192);

        string sixtyThree = new('x', 63), sixty = new('x', 60), family = "\U0001F468\u200D\U0001F469\u200D\U0001F467", longMark = "q" + new string('\u0301', 70);
        Check("client labels: control characters and unpaired surrogates removed, NFC, trimmed (U+FEFF too, as JavaScript does); null is \"\"",
              ClientDocuments.CleanLabel(" Lab\u0007 PC\n7\uD800 ") == "Lab PC7" && ClientDocuments.CleanLabel("Cafe\u0301") == "Café" &&
              ClientDocuments.CleanLabel("\uFEFF Lab \uFEFF") == "Lab" && ClientDocuments.CleanLabel(null) == "" && ClientDocuments.CleanLabel("\t") == "");
        Check("client labels: cut to 64 characters counted as code points, without splitting a character (the server's rule)",
              ClientDocuments.CleanLabel(new string('y', 100)) == new string('y', 64) &&
              ClientDocuments.CleanLabel(sixtyThree + "\U0001F600z") == sixtyThree + "\U0001F600" &&
              ClientDocuments.CleanLabel(sixty + family + "z") == sixty &&
              ClientDocuments.CleanLabel(longMark).EnumerateRunes().Count() == 64);
        Check("client labels: Activate-1 and LicenseRequest-1 carry the cleaned label",
              (string?)JObject.Parse(ClientDocuments.Activate("k", machine, "windows", new string('z', 300), dkh, null))["label"] == new string('z', 64));

        // bidirectional controls (Unicode Bidi_Control), as the server's labels.ts drops them (its labels.test.ts cases)
        char[] bidi = ['\u061C', '\u200E', '\u200F', '\u202A', '\u202B', '\u202C', '\u202D', '\u202E', '\u2066', '\u2067', '\u2068', '\u2069'];
        Check("client labels: each bidirectional control (U+061C, U+200E, U+200F, U+202A–U+202E, U+2066–U+2069) is removed wherever it stands; alone it leaves nothing",
              bidi.All(c => ClientDocuments.CleanLabel($"Lab{c} PC 7") == "Lab PC 7" && ClientDocuments.CleanLabel($"{c}Lab PC 7{c}") == "Lab PC 7" &&
                            ClientDocuments.CleanLabel(c.ToString()) == ""),
              string.Join(", ", bidi.Where(c => ClientDocuments.CleanLabel($"Lab{c} PC 7") != "Lab PC 7").Select(c => $"U+{(int)c:X4}")));
        const string hebrew = "שלום", coder = "\U0001F469\u200D\U0001F4BB";
        string mixed = $"\u202ALab\u0000 \u2066PC\u2069 {hebrew}\u200F 7\uD800\u202C";
        Check("client labels: a mixed string keeps its letters (Hebrew too) and the joiners, and loses only the controls; cleaning twice changes nothing",
              ClientDocuments.CleanLabel("Lab PC \u202E7 CP baL") == "Lab PC 7 CP baL" && ClientDocuments.CleanLabel(mixed) == $"Lab PC {hebrew} 7" &&
              ClientDocuments.CleanLabel($"\u200E{coder} Dev box\u200C1") == $"{coder} Dev box\u200C1" &&
              ClientDocuments.CleanLabel(ClientDocuments.CleanLabel(mixed)) == ClientDocuments.CleanLabel(mixed),
              JsonConvert.ToString(ClientDocuments.CleanLabel(mixed)));
        Check("client labels: bidirectional controls go before the 64-character cut, so they never count",
              ClientDocuments.CleanLabel($"\u202E{new string('a', 64)}\u202C") == new string('a', 64));
        var removedWrongly = new List<string>();
        for (int code = 0; code <= 0xFFFF; code++)
        {
            if (code is >= 0xD800 and <= 0xDFFF) continue;   // lone surrogates: removed, checked above
            char c = (char)code;
            bool removed = char.IsControl(c) || bidi.Contains(c);
            if ((ClientDocuments.CleanLabel($"a{c}b") == "ab") != removed || (ClientDocuments.CleanLabel($"a{c}b", normalize: false) == "ab") != removed)
                removedWrongly.Add($"U+{code:X4}");
        }
        Check("client labels: nothing else goes: in the Basic Multilingual Plane only control characters and the bidirectional controls are removed, with NFC and without",
              removedWrongly.Count == 0, string.Join(", ", removedWrongly.Take(20)));

        // U+FFFE and U+FFFF stay, as the server's JavaScript keeps them; .NET's Normalize refuses U+FFFE, so the text
        // around them is normalized on its own
        Check("client labels: U+FFFE and U+FFFF are kept, and the text around them is still normalized (.NET's Normalize alone refuses U+FFFE)",
              ClientDocuments.CleanLabel("Cafe\u0301\uFFFE") == "Caf\u00E9\uFFFE" && ClientDocuments.CleanLabel("Cafe\u0301\uFFFF") == "Caf\u00E9\uFFFF" &&
              ClientDocuments.CleanLabel("\uFFFEe\u0301x") == "\uFFFE\u00E9x" && ClientDocuments.CleanLabel("e\uFFFE\u0301") == "e\uFFFE\u0301",
              JsonConvert.ToString(ClientDocuments.CleanLabel("Cafe\u0301\uFFFE"), '"', StringEscapeHandling.EscapeNonAscii));
        Check("client labels: this process can normalize (fslicense doesn't run with invariant globalization), so CleanLabel cuts as the server does",
              ClientDocuments.CanNormalize);
        // where .NET can't normalize (invariant globalization: the filmsense CLI), the label isn't cut: the server's NFC and
        // cut decide it
        string decomposed = string.Concat(Enumerable.Repeat("e\u0301", 40));
        Check("client labels without NFC (invariant globalization, like the filmsense CLI): cleaned and trimmed, never normalized or cut to 64",
              ClientDocuments.CleanLabel(" Lab\u0007 PC\n7\uD800\u202E ", normalize: false) == "Lab PC7" &&
              ClientDocuments.CleanLabel("Cafe\u0301", normalize: false) == "Cafe\u0301" &&
              ClientDocuments.CleanLabel(decomposed, normalize: false) == decomposed && ClientDocuments.CleanLabel(decomposed) == new string('\u00E9', 40) &&
              ClientDocuments.CleanLabel(new string('y', 100), normalize: false) == new string('y', 100) &&
              ClientDocuments.CleanLabel("Cafe\u0301\uFFFE", normalize: false) == "Cafe\u0301\uFFFE");
        Check("client labels without NFC: capped at 256 UTF-16 units, never splitting a surrogate pair, and trimmed again",
              ClientDocuments.CleanLabel(new string('y', 300), normalize: false) == new string('y', 256) &&
              ClientDocuments.CleanLabel(new string('y', 255) + "\U0001F600z", normalize: false) == new string('y', 255) &&
              ClientDocuments.CleanLabel(new string('y', 254) + "\U0001F600z", normalize: false) == new string('y', 254) + "\U0001F600" &&
              ClientDocuments.CleanLabel(new string('y', 255) + " z", normalize: false) == new string('y', 255));
        // .NET's text elements don't keep an Indic conjunct together (Unicode 15.1, rule GB9c), the server's Intl.Segmenter
        // does: a cut inside one may keep its first consonant and virama, which the server then stores as sent (it fits)
        string conjunct = new string('x', 62) + "\u0915\u094D\u0937";   // KA, VIRAMA, SSA
        string conjunctCut = ClientDocuments.CleanLabel(conjunct);
        Check("client labels: a cut inside an Indic conjunct keeps at most 64 characters of whole code points (with GB9c or without), and cleaning it again changes nothing",
              (conjunctCut == new string('x', 62) || conjunctCut == new string('x', 62) + "\u0915\u094D") && ClientDocuments.CleanLabel(conjunctCut) == conjunctCut,
              JsonConvert.ToString(conjunctCut, '"', StringEscapeHandling.EscapeNonAscii));
        Check("client documents: os is windows, macos or linux, and ThisOs is one of them",
              ClientDocuments.OsNames.SequenceEqual(["windows", "macos", "linux"]) && ClientDocuments.OsNames.Contains(ClientDocuments.ThisOs));
    }

    // the refusal texts (spec §8.3): one sentence each, dates in the invariant culture; each reason has a fixture code
    private static void Messages()
    {
        Check("unknown key: one sentence",
              LicenseException.UnknownKey().Message == "This license was signed with a key this version doesn't know; update the software.");
        Check("tombstone removed: its own reason and text",
              LicenseException.Removed("FSL-1") is { Reason: LicenseFailure.Removed, Message: "This computer is no longer on the license \"FSL-1\"; activate it again." });
        Check("expired mark: reason Ended, the ended text",
              LicenseException.Ended("FSL-1") is { Reason: LicenseFailure.Ended, Message: "The license \"FSL-1\" has ended." });
        Check("expires passed: reason Expired, with the last valid day",
              LicenseException.Expired("FSL-1", new DateOnly(2026, 12, 15)) is { Reason: LicenseFailure.Expired, Message: "The license \"FSL-1\" expired on 2026-12-15." });
        Check("clock ahead, raised by the store: reason Clock, the clock-ahead text",
              LicenseException.Clock() is { Reason: LicenseFailure.Clock, Message: "This computer's clock is ahead; correct the date and time." });
        LicenseException[] all =
        [
            LicenseException.Damaged(), LicenseException.NotALicense(), LicenseException.UnknownKey(), LicenseException.BadSignature(),
            LicenseException.Deactivated("FSL-1"), LicenseException.Removed("FSL-1"), LicenseException.Revoked("FSL-1"),
            LicenseException.Suspended("FSL-1"), LicenseException.Ended("FSL-1"), LicenseException.Clock(),
            LicenseException.Expired("FSL-1", new DateOnly(2026, 12, 15)), LicenseException.OtherComputerV1("FSL-1", M1, ""),
            LicenseException.OtherComputer("FSL-1", false, ""), LicenseException.OtherComputer("FSL-1", true, ""),
            LicenseException.HardwareChanged("FSL-1", ""), LicenseException.MachineIdUnavailable(""),
        ];
        var notOneSentence = all.Where(e => !e.Message.EndsWith('.') || e.Message[..^1].Contains(". ", StringComparison.Ordinal)).ToList();
        Check("every refusal is one sentence", notOneSentence.Count == 0, string.Join(" | ", notOneSentence.Select(e => e.Message)));
        string[] codes = ["not-a-license", "update-needed", "signature", "damaged", "deactivated", "removed", "revoked", "suspended",
                          "expired", "other-computer", "hardware-changed", "machine-id-unavailable"];
        var unmapped = Enum.GetValues<LicenseFailure>().Where(r => !codes.Contains(CaseRunner.Code(r))).ToList();
        Check("every refusal reason has a fixture result code (an expired mark and the clock-ahead text count as expired)",
              unmapped.Count == 0 && CaseRunner.Code(LicenseFailure.Clock) == "expired" && CaseRunner.Code(LicenseFailure.Ended) == "expired",
              string.Join(", ", unmapped));
        // spec §8.12a picks the start-up screen from the reason: one reason per screen, so no message is parsed
        var reasons = all.Where(e => e.Reason != LicenseFailure.OtherComputer).GroupBy(e => e.Reason).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Check("one message per reason, except the other-computer texts (v1, a Mac, another computer)",
              reasons.Count == 0, string.Join(", ", reasons));
    }

    // licensing spec §8.4: a failed read of the operating system's id is tried again after a minute (one slow ioreg
    // mustn't last the session), a read that hangs is abandoned at its timeout, and an unreadable host name throws nothing
    private static void MachineIdReads()
    {
        var real = MachineIdentity.Snapshot;
        string osM1 = MachineIdentity.FromRaw("SELFCHECK-OS-ID"), hostM1 = MachineIdentity.FromRaw("SELFCHECK-HOST");
        bool legacyIsId = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

        var clock = new ManualClock(Now);
        int reads = 0;
        using (MachineIdentity.UseForTesting(() => ++reads == 1 ? null : "SELFCHECK-OS-ID", () => "SELFCHECK-HOST", clock))
        {
            var first = MachineIdentity.Snapshot;
            Check("machine id: a failed read gives the host-name id, \"fallback\"",
                  first.Id == hostM1 && first.Source == "fallback" && first.OperatingSystemId == null, $"{first.Id} {first.Source}");
            clock.Advance(TimeSpan.FromSeconds(59));
            var early = MachineIdentity.Snapshot;
            Check("machine id: no new read within 60 s of a failure", early.Source == "fallback" && reads == 1, $"{early.Source}, {reads} reads");
            clock.Advance(TimeSpan.FromSeconds(1));
            var later = MachineIdentity.Snapshot;
            Check("machine id: read again after 60 s, the OS id, \"os\"",
                  later.Id == osM1 && later.Source == "os" && reads == 2, $"{later.Id} {later.Source}, {reads} reads");
            clock.Advance(TimeSpan.FromHours(1));
            var context = LicenseContext.ForThisComputer();
            Check("machine id: a successful read is kept, and ForThisComputer uses it",
                  reads == 2 && context.M1 == osM1 && context.LegacyId == (legacyIsId ? osM1 : hostM1), $"{reads} reads, {context.M1}, {context.LegacyId}");
        }

        var timeout = TimeSpan.FromMilliseconds(300);
        var release = new ManualResetEventSlim();
        try
        {
            using (MachineIdentity.UseForTesting(() => { release.Wait(); return "SELFCHECK-OS-ID"; }, () => "SELFCHECK-HOST", timeout: timeout))
            {
                var watch = Stopwatch.StartNew();
                var second = Task.Run(() => MachineIdentity.OperatingSystemId);   // another caller during the hang
                string? id = MachineIdentity.OperatingSystemId;
                bool secondDone = second.Wait(TimeSpan.FromSeconds(10));
                watch.Stop();
                Check("machine id: a hanging read gives null within its timeout, for every caller",
                      id == null && secondDone && second.Result == null && watch.Elapsed < timeout + TimeSpan.FromSeconds(2),
                      $"{watch.ElapsedMilliseconds} ms");
                Check("machine id: after a hanging read, the host-name fallback",
                      MachineIdentity.Snapshot is { Id: var fallbackId, Source: "fallback" } && fallbackId == hostM1);
            }
        }
        finally { release.Set(); }

        // a reader that never returns costs one thread, not one per retry: no second read starts while it hangs, and an
        // id it finds late is used without reading again
        var stuckClock = new ManualClock(Now);
        var unstick = new ManualResetEventSlim();
        int stuckReads = 0;
        try
        {
            using (MachineIdentity.UseForTesting(() => { Interlocked.Increment(ref stuckReads); unstick.Wait(); return "SELFCHECK-OS-ID"; },
                                                 () => "SELFCHECK-HOST", stuckClock, timeout))
            {
                string? first = MachineIdentity.OperatingSystemId;
                stuckClock.Advance(MachineIdentity.RetryAfterFailure);
                string? retry = MachineIdentity.OperatingSystemId;
                Check("machine id: a retry while a read still hangs starts no second read",
                      first == null && retry == null && Volatile.Read(ref stuckReads) == 1, $"{Volatile.Read(ref stuckReads)} reads");
                unstick.Set();
                string? late = null;
                for (int i = 0; i < 200 && late == null; i++)
                {
                    stuckClock.Advance(MachineIdentity.RetryAfterFailure);
                    late = MachineIdentity.OperatingSystemId;
                    if (late == null) Thread.Sleep(10);   // the released read is still finishing
                }
                Check("machine id: the id a hung read finds late is used without reading again",
                      late == osM1 && Volatile.Read(ref stuckReads) == 1, $"{late ?? "null"}, {Volatile.Read(ref stuckReads)} reads");
            }
        }
        finally { unstick.Set(); }

        using (MachineIdentity.UseForTesting(() => null, () => throw new InvalidOperationException("The name of this computer cannot be obtained.")))
        {
            LicenseContext? context = null;
            string error = "";
            try { context = LicenseContext.ForThisComputer(); }
            catch (Exception ex) { error = ex.Message; }
            Check("machine id: an unreadable host name doesn't make ForThisComputer throw", context is { M1: null, LegacyId: null }, error);
            Check("machine id: no OS id and no host name gives no id, \"fallback\"", MachineIdentity.Snapshot is { Id: null, Source: "fallback" });
        }
        Check("machine id: the test readers' scopes restore the real reads", MachineIdentity.Snapshot == real, $"{MachineIdentity.Snapshot}");
    }

    // the SDK's MachineIdentity forwards to the engine's reader (spec §8.1): the OS id when it reads, else the host-name
    // id, and never an exception (the reader's own rules are MachineIdReads above)
    private static void SdkMachineIdForwards()
    {
        string real = SdkMachineIdentity.Current;
        Check($"SDK machine id: the engine's id here ({real})", real == (MachineIdentity.Current ?? MachineIdentity.FromRaw("")), MachineIdentity.Current ?? "null");
        using (MachineIdentity.UseForTesting(() => " selfcheck-os-id\t", () => "SELFCHECK-HOST"))
            Check("SDK machine id: forwards to the engine's reader (the OS id, trimmed and uppercased)",
                  SdkMachineIdentity.Current == MachineIdentity.FromRaw("SELFCHECK-OS-ID"), SdkMachineIdentity.Current);
        using (MachineIdentity.UseForTesting(() => null, () => "SELFCHECK-HOST"))
            Check("SDK machine id: a failed OS read gives the host-name id",
                  SdkMachineIdentity.Current == MachineIdentity.FromRaw("SELFCHECK-HOST"), SdkMachineIdentity.Current);
        using (MachineIdentity.UseForTesting(() => null, () => throw new InvalidOperationException("The name of this computer cannot be obtained.")))
        {
            string id = "", error = "";
            try { id = SdkMachineIdentity.Current; }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}"; }
            Check("SDK machine id: nothing readable throws nothing and gives the empty-name id", id == MachineIdentity.FromRaw(""), error.Length > 0 ? error : id);
        }
        Check("SDK machine id: the test readers' scopes restore the real reads", SdkMachineIdentity.Current == real, SdkMachineIdentity.Current);
    }

    /// <summary>A process of the SDK on a temporary folder (never the real store): this computer is M1/H1 (or what
    /// <paramref name="os"/> reads), the clock is a <see cref="ManualClock"/>, network calls are off, and
    /// LicensingProcess.UseForTesting puts it in place of this computer's until disposed (the folder is deleted then).</summary>
    private sealed class SdkRig : IDisposable
    {
        private readonly IDisposable _scope;

        private SdkRig(string root, ManualClock clock, LicensingProcess process)
        {
            Root = root;
            Clock = clock;
            Process = process;
            _scope = LicensingProcess.UseForTesting(process);
        }

        public string Root { get; }
        public ManualClock Clock { get; }
        public LicensingProcess Process { get; }
        public string Licenses => Path.Combine(Root, "licenses");

        public static SdkRig Create(Func<string?>? os = null)
        {
            string root = Path.Combine(Path.GetTempPath(), $"fslic-selfcheck-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}");
            Directory.CreateDirectory(root);
            var clock = new ManualClock(Now);
            var store = new LicenseStore(new LicenseStoreOptions
            {
                UserRoot = root,
                UserLicensesDir = Path.Combine(root, "licenses"),
                UserStateDir = Path.Combine(root, "state"),
                MachineLicensesDir = Path.Combine(root, "machine", "licenses"),
                MachineStateDir = Path.Combine(root, "machine", "state"),
                Clock = clock,
                ReadOsMachineId = os ?? (() => M1),
                ReadHardwareId = () => H1,
                ReadHostName = () => "SELFCHECK-HOST",
                ReadLegacyId = () => M1,
                IsMacOS = false,
                IsElevated = () => false,
            });
            var options = new LicensingClientOptions { Endpoints = LicensingEndpoints.OffForTesting("selfcheck: network calls are off"), Clock = clock };
            return new SdkRig(root, clock, new LicensingProcess(store, options, new LocalChecks { IsLinux = () => false }));
        }

        /// <summary>A license file put in this user's folder from outside the process (another process, a copy).</summary>
        public string Drop(string text, string name = "dropped.fslic")
        {
            Directory.CreateDirectory(Licenses);
            string path = Path.Combine(Licenses, name);
            File.WriteAllText(path, text);
            return path;
        }

        public void Dispose()
        {
            _scope.Dispose();
            Process.Dispose();
            try { Directory.Delete(Root, recursive: true); }
            catch (Exception) { /* a temporary folder */ }
        }
    }

    private static string SdkRefusal(Action call)
    {
        try
        {
            call();
            return "(no refusal)";
        }
        catch (FilmSense.Sdk.Licensing.LicenseException ex) { return ex.Message; }
        catch (Exception ex) { return $"{ex.GetType().Name}: {ex.Message}"; }
    }

    /// <summary>
    /// The SDK's License façade (spec §8.1, §8.12b; build step 6), on the product's code with a test process: the members
    /// of License-2 files; HasFeature reports the file's list while Require needs only a valid license; without a license
    /// every SDK call outside the License API refuses with the not-activated sentence; the process decides once (a license
    /// found stays in use; while none is found it looks again at most once a minute, and at once after Install); Use, Load
    /// and EnsureValidHere run §8.3; the v1 dates read the same in every culture.
    /// </summary>
    private static void SdkFacade(Key prod, Key dev)
    {
        const string NotActivated = "FS SDK is not activated on this computer; run filmsense license activate.";
        var before = LicensingProcess.Existing;
        Check("SDK: License.Format keeps \"FilmSense-License-1\"", FilmSense.Sdk.Licensing.License.Format == "FilmSense-License-1");
        string[] formats = LicenseTrust.KeySet == "dev" ? [L2, L1] : [L2];
        Check($"SDK: SupportedFormats is {string.Join(", ", formats)} in a {LicenseTrust.KeySet}-key build",
              FilmSense.Sdk.Licensing.License.SupportedFormats.SequenceEqual(formats));

        string perpetual = Signed(prod, L2, V2());
        using (var rig = SdkRig.Create())
        {
            // no license: every SDK call refuses, the License API works
            Check("SDK without a license: License.Current is null", FilmSense.Sdk.Licensing.License.Current == null);
            foreach (var (what, call) in new (string, Action)[]
                     {
                         ("Material.Cauchy()", () => FilmSense.Sdk.Material.Cauchy()),
                         ("Material.Void", () => _ = FilmSense.Sdk.Material.Void),
                         ("Oscillator.Drude(9, 0.1)", () => FilmSense.Sdk.Oscillator.Drude(9, 0.1)),
                         ("FilmModel.PrebuiltNames", () => _ = FilmSense.Sdk.FilmModel.PrebuiltNames),
                         ("FilmModel.Create(\"Si\")", () => FilmSense.Sdk.FilmModel.Create("Si")),
                         ("Material.Search(\"sio2\")", () => FilmSense.Sdk.Material.Search("sio2")),
                         ("AiFitting.AvailableSubstrates", () => _ = FilmSense.Sdk.AiFitting.AvailableSubstrates),
                         ("Measurement.Open(…)", () => FilmSense.Sdk.Measurement.Open(Path.Combine(rig.Root, "none.fs"))),
                         ("License.Require()", () => FilmSense.Sdk.Licensing.License.Require()),
                     })
            {
                string refusal = SdkRefusal(call);
                Check($"SDK without a license: {what} refuses with the not-activated sentence", refusal == NotActivated, refusal);
            }
            string works = SdkRefusal(() =>
            {
                _ = FilmSense.Sdk.FilmSenseSdk.ApiVersion;
                _ = FilmSense.Sdk.FilmSenseSdk.EngineVersion;
                _ = FilmSense.Sdk.FilmSenseSdk.ResourceFolder;
                _ = FilmSense.Sdk.FilmSenseSdk.License;
                _ = SdkMachineIdentity.Current;
                _ = FilmSense.Sdk.Licensing.Attribution.FileStamp;
                if (FilmSense.Sdk.Licensing.License.All.Count != 0) throw new InvalidOperationException("All isn't empty");
                if (FilmSense.Sdk.Licensing.License.Notice != null) throw new InvalidOperationException("a notice");
                if (FilmSense.Sdk.Licensing.License.LastCheckIn is not { SuccessUtc: null, AttemptUtc: null, Error: null })
                    throw new InvalidOperationException("a check record");
                if (FilmSense.Sdk.Licensing.License.SearchLocations.FirstOrDefault() != rig.Licenses) throw new InvalidOperationException("the search locations");
            });
            Check("SDK without a license: the License API, ApiVersion, EngineVersion, ResourceFolder, MachineIdentity and Attribution work",
                  works == "(no refusal)", works);

            // a license file added by another process: found at the next search, at most a minute later
            rig.Drop(perpetual);
            rig.Clock.Advance(TimeSpan.FromSeconds(59));
            Check("SDK: a license added while none is found isn't searched for again within a minute",
                  FilmSense.Sdk.Licensing.License.Current == null && SdkRefusal(() => FilmSense.Sdk.Material.Cauchy()) == NotActivated);
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            var found = FilmSense.Sdk.Licensing.License.Current;
            Check("SDK: a minute later the search finds it, and SDK calls work",
                  found?.Id == LicenseNumber && SdkRefusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)", found?.Id ?? "none");

            // decided for the life of the process: the license stays in use after its file is gone
            foreach (string f in Directory.GetFiles(rig.Licenses)) File.Delete(f);
            rig.Clock.Advance(TimeSpan.FromHours(1));
            Check("SDK: a license found stays in use for the process after its file is gone (Current, Guard)",
                  ReferenceEquals(FilmSense.Sdk.Licensing.License.Current, found) && SdkRefusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)" &&
                  SdkRefusal(() => FilmSense.Sdk.Licensing.License.Require("ai")) == "(no refusal)");
            Check("SDK: the file gone, License.All is empty while the process keeps its license", FilmSense.Sdk.Licensing.License.All.Count == 0);
        }

        using (var rig = SdkRig.Create())
        {
            // Install searches again at once (no minute's wait), and raises Changed
            Check("SDK: a fresh process finds no license", FilmSense.Sdk.Licensing.License.Current == null);
            int changed = 0;
            EventHandler onChanged = (_, _) => Interlocked.Increment(ref changed);
            FilmSense.Sdk.Licensing.License.Changed += onChanged;
            FilmSense.Sdk.Licensing.License installed;
            try { installed = FilmSense.Sdk.Licensing.License.Install(perpetual); }
            finally { FilmSense.Sdk.Licensing.License.Changed -= onChanged; }
            var current = FilmSense.Sdk.Licensing.License.Current;
            Check("SDK: right after Install the license is in use, without waiting a minute, and Changed was raised",
                  current?.Id == LicenseNumber && installed.Id == LicenseNumber && changed >= 1 && SdkRefusal(() => FilmSense.Sdk.Material.Cauchy()) == "(no refusal)",
                  $"{current?.Id ?? "none"}, Changed {changed}x");

            // the members of a License-2 file (spec §8.1)
            Check("SDK License-2: Product \"\", Expires null for 9999-12-31, Machines [m1], ActivationId the file's",
                  current is { Product: "", Expires: null, ActivationId: ActivationId } && current.Machines.SequenceEqual([M1]),
                  $"\"{current?.Product}\", {current?.Expires}, {current?.ActivationId}");
            Check("SDK License-2: Issued is the UTC day of issuedAt", current?.Issued == DateOnly.FromDateTime(Now.AddHours(-1).UtcDateTime), $"{current?.Issued}");
            var late = FilmSense.Sdk.Licensing.License.Load(Signed(prod, L2, V2(issuedAt: new DateTimeOffset(2026, 11, 14, 23, 30, 0, TimeSpan.Zero))));
            Check("SDK License-2: issued at 2026-11-14T23:30:00Z is Issued 2026-11-14 in any time zone", late.Issued == new DateOnly(2026, 11, 14), $"{late.Issued}");
            var timed = FilmSense.Sdk.Licensing.License.Load(Signed(prod, L2, Timed("2026-12-15")));
            Check("SDK License-2: a timed file with expires 2026-12-15 reports Expires 2026-12-15", timed.Expires == new DateOnly(2026, 12, 15), $"{timed.Expires}");
            Check("SDK: HasFeature reports the file's list (ai yes, AI and xyz no: v2 names are exact)",
                  current!.HasFeature("ai") && current.HasFeature("studio") && !current.HasFeature("AI") && !current.HasFeature("xyz"));
            Check("SDK: Require(feature) needs only a valid license (Require(\"xyz\") passes)",
                  SdkRefusal(() => FilmSense.Sdk.Licensing.License.Require("xyz")) == "(no refusal)");
            Check("SDK: License.All lists the installed file", FilmSense.Sdk.Licensing.License.All.Select(l => l.Id).SequenceEqual([LicenseNumber]));

            // Load is §8.3 steps 1–2, EnsureValidHere steps 3–6, Use all of §8.3 (tombstones and marks included)
            var other = FilmSense.Sdk.Licensing.License.Load(Signed(prod, L2, V2(o => o["machines"] = new JArray(OtherM1))));
            Check("SDK: Load reads a file for another computer; EnsureValidHere refuses it with the other-computer sentence",
                  SdkRefusal(other.EnsureValidHere).Contains("was activated on another computer or before the operating system was reinstalled", StringComparison.Ordinal));
            rig.Process.Store.WriteTombstone(OtherActivationId, "FSL-20261115-ZZ99ZZ", TombstoneReason.Deactivated, deleteFiles: false, recordLastStop: false);
            string tombstoned = Signed(prod, L2, V2(o => { o["id"] = "FSL-20261115-ZZ99ZZ"; o["activationId"] = OtherActivationId; }));
            Check("SDK: Use refuses a tombstoned activation with its sentence",
                  SdkRefusal(() => FilmSense.Sdk.Licensing.License.Use(tombstoned)) == "The license \"FSL-20261115-ZZ99ZZ\" was deactivated on this computer.",
                  SdkRefusal(() => FilmSense.Sdk.Licensing.License.Use(tombstoned)));
            Check("SDK: Load of text that isn't a license file says it is damaged", SdkRefusal(() => FilmSense.Sdk.Licensing.License.Load("{\"format\":")) == "The license file is damaged.");
            string missing = Path.Combine(rig.Root, "missing.fslic");
            Check("SDK: Load of a missing file names it", SdkRefusal(() => FilmSense.Sdk.Licensing.License.Load(missing)) == "License file not found: " + missing);

            // the v1 dates print the same in every culture (a License-1 file from the throwaway stand-in for dev-1)
            var expired = FilmSense.Sdk.Licensing.License.Load(Signed(dev, L1, V1(o => o["expires"] = "2000-01-31"), withKid: false));
            var original = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
            try
            {
                foreach (var culture in new[] { "th-TH", "ar-SA", "fa-IR" })
                {
                    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                    string message = SdkRefusal(expired.EnsureValidHere);
                    Check($"SDK v1 expired message in {culture}: \"expired on 2000-01-31.\"", message.EndsWith("expired on 2000-01-31.", StringComparison.Ordinal), message);
                }
            }
            finally { (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = original; }
        }

        // the machine id reads only later (a busy Mac): the search that failed is repeated after a minute and finds it. The
        // reader fails for the first minute, as the product's does (MachineIdentity tries a failed read again only after
        // RetryAfterFailure, 60 s), however often it is asked meanwhile (the start-up outbox settle reads it too)
        int osReads = 0;
        ManualClock? readClock = null;
        using (var rig = SdkRig.Create(() =>
        {
            Interlocked.Increment(ref osReads);
            return readClock is null || readClock.GetUtcNow() < Now + TimeSpan.FromSeconds(60) ? null : M1;
        }))
        {
            readClock = rig.Clock;
            rig.Drop(perpetual);
            var first = FilmSense.Sdk.Licensing.License.Current;
            rig.Clock.Advance(TimeSpan.FromSeconds(60));
            var later = FilmSense.Sdk.Licensing.License.Current;
            Check("SDK: a search while the machine id can't be read finds no license; a minute later it does",
                  first == null && later?.Id == LicenseNumber, $"{first?.Id ?? "none"}, then {later?.Id ?? "none"}, {osReads} reads");
        }
        Check("SDK: the test processes' scopes restore the process in use", ReferenceEquals(LicensingProcess.Existing, before));
    }

    // the terms a v3 file gives (spec §3.4): the 12 keys by name; for License-2, Product is "" and Issued is the UTC day of
    // issuedAt, and a perpetual file expires on DateOnly.MaxValue
    private static void TermsRead(Key prod, Key dev)
    {
        var issuedAt = new DateTimeOffset(2026, 11, 14, 23, 30, 0, TimeSpan.Zero);
        var t = LicenseTerms.Read(Signed(prod, L2, V2(issuedAt: issuedAt)));
        Check("v2 terms: format, kid, id, licensee, features, whiteLabel and trial as written",
              t is { Format: L2, IsV1: false, Id: LicenseNumber, Licensee: "Self Check Lab", WhiteLabel: false, Trial: false } &&
              t.Kid == prod.Kid && t.Features.SequenceEqual(["ai", "sdk", "studio"]));
        Check("v2 terms: Product \"\", Issued the UTC day of issuedAt",
              t.Product == "" && t.IssuedAt == issuedAt && t.Issued == new DateOnly(2026, 11, 14), $"\"{t.Product}\", {t.IssuedAt:O}, {t.Issued:O}");
        Check("v2 terms: a perpetual file expires on 9999-12-31 (DateOnly.MaxValue)", t.Expires == DateOnly.MaxValue);
        Check("v2 terms: machines, hardwareId, activationId and dkh as written",
              t.Machines.SequenceEqual([M1]) && t.HardwareId == H1 && t.ActivationId == ActivationId &&
              t.DeactivationKeyHash is { Length: 32 } dkh && dkh.All(b => b == 9));
        Check("v2 terms: HasFeature reports the file's own list, exactly",
              t.HasFeature("studio") && !t.HasFeature("Studio") && !t.HasFeature("analysis"));
        var timed = LicenseTerms.Read(Signed(prod, L2, Timed("2026-12-15", p => p["trial"] = true)));
        Check("v2 terms: a timed trial's last day and trial flag", timed.Expires == new DateOnly(2026, 12, 15) && timed.Trial);
        var dropped = LicenseTerms.Read(Signed(prod, L2, V2(WithDroppedV2Keys, issuedAt: issuedAt)));
        Check("v2 terms: the v2 keys v3 dropped change nothing (product, issued, termEnds, ...)",
              dropped.Product == "" && dropped.Issued == new DateOnly(2026, 11, 14) && dropped.Expires == DateOnly.MaxValue &&
              dropped.ActivationId == ActivationId);
        var v1 = LicenseTerms.Read(Signed(dev, L1, V1(), withKid: false));
        Check("v1 terms: product and issued as written; no activation, dkh or issuedAt",
              v1 is { IsV1: true, Kid: null, Product: "sdk", ActivationId: null, DeactivationKeyHash: null, IssuedAt: null, Trial: false } &&
              v1.Issued == new DateOnly(2026, 11, 1) && v1.Expires == new DateOnly(2027, 11, 1));
        Check("v1 terms: HasFeature ignores case", v1.HasFeature("SDK") && !v1.HasFeature("studio"));
    }

    // the machine refusals name no ids; support finds both computers' ids in Details
    private static void MachineDetails(Key prod)
    {
        var terms = LicenseTerms.Read(Signed(prod, L2, V2()));
        var hardware = LicenseValidator.Check(terms, Ctx(h1: OtherH1));
        Check("hardware changed: Details names both hardware ids and the m1",
              hardware is { Reason: LicenseFailure.HardwareChanged, Details: { } d1 } && d1.Contains(OtherH1) && d1.Contains(H1) && d1.Contains(M1),
              hardware?.Details ?? "none");
        var other = LicenseValidator.Check(terms, Ctx(m1: OtherM1, h1: H1));
        Check("other computer: Details names this computer's m1 and the file's",
              other is { Reason: LicenseFailure.OtherComputer, Details: { } d2 } && d2.Contains(OtherM1) && d2.Contains(M1), other?.Details ?? "none");
        var unknown = LicenseValidator.Check(terms, Ctx(m1: null, legacy: LegacyId));
        Check("machine id unavailable: Details says so, with the host-name id and the file's m1",
              unknown is { Reason: LicenseFailure.MachineIdUnavailable, Details: { } d3 } && d3.Contains("no machine ID") && d3.Contains(LegacyId) && d3.Contains(M1),
              unknown?.Details ?? "none");
        Check("machine refusals name no ids in their messages",
              new[] { hardware, other, unknown }.All(e => e != null && !e.Message.Contains("FS-", StringComparison.Ordinal)));
        Check("other refusals carry no Details",
              LicenseValidator.Check(terms, Ctx(h1: H1, tombstones: Tomb(ActivationId, TombstoneReason.Deactivated))) is { Details: null });
    }

    // spec §8.12a: "Marked ended" ("This license has ended.") and "Date passed" ("Your license ended on ...") are different
    // start-up screens, so the validator gives them different reasons; both are the fixtures' "expired"
    private static void EndedAndExpired(Key prod)
    {
        var perpetual = LicenseTerms.Read(Signed(prod, L2, V2()));
        var lapsed = LicenseTerms.Read(Signed(prod, L2, Timed("2026-11-01")));
        var marked = LicenseValidator.Check(perpetual, Ctx(h1: H1, marks: Mark(ActivationId, LicenseMark.Expired)));
        Check("an expired mark: reason Ended", marked is { Reason: LicenseFailure.Ended }, marked?.Reason.ToString() ?? "valid");
        var passed = LicenseValidator.Check(lapsed, Ctx(h1: H1));
        Check("a passed date: reason Expired", passed is { Reason: LicenseFailure.Expired }, passed?.Reason.ToString() ?? "valid");
        var both = LicenseValidator.Check(lapsed, Ctx(h1: H1, marks: Mark(ActivationId, LicenseMark.Expired)));
        Check("an expired mark on a file past its date: the mark's reason, Ended (the mark is checked first)",
              both is { Reason: LicenseFailure.Ended }, both?.Reason.ToString() ?? "valid");
    }

    private static void CompiledTrust()
    {
        var compiled = LicenseTrust.CompiledKeys;
        var dev1 = compiled.FirstOrDefault(k => k.Kid == "dev-1");
        Check($"compiled trust: {LicenseTrust.BuildMarker}, kids [{string.Join(", ", compiled.Select(k => k.Kid))}]",
              (LicenseTrust.KeySet == "dev") == (dev1 != null) && LicenseTrust.BuildMarker == "FS-LICENSE-KEYS=" + LicenseTrust.KeySet);
        if (dev1 != null)
            Check("dev-1: kid-less License-1, plus License-2 and CheckIn-1 with its kid",
                  dev1.KidlessFormats.SetEquals([L1]) && dev1.Formats.SetEquals([L1, L2, C1]));
        Check("production keys: License-2 and CheckIn-1, kid required",
              compiled.Where(k => k.Kid != "dev-1").All(k => k.KidlessFormats.Count == 0 && k.Formats.SetEquals([L2, C1])));

        // throwaway keys mean nothing to the compiled trust
        using var stranger = new Key("t-prod");
        byte[] v1 = Bytes(V1());
        Check("compiled trust: kid-less License-1 from a throwaway key -> signature",
              CaseRunner.License(Envelope(L1, null, v1, stranger.Sign(v1)), Ctx()).Code == "signature");
        byte[] v2 = Bytes(V2());
        Check("compiled trust: License-2 with an unknown kid -> update-needed",
              CaseRunner.License(Envelope(L2, "t-prod", v2, stranger.Sign(v2)), Ctx()).Code == "update-needed");
    }

    // ---- documents ----------------------------------------------------------------------------------------------------

    // payload bytes as the server makes them: compact JSON, keys in table order
    private static byte[] Bytes(JToken payload) => Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));

    // envelope text as the server makes it: JSON.stringify(env, null, 2) + "\n"
    private static string Envelope(string format, string? kid, byte[] payload, byte[] signature,
                                   string? payloadText = null, string? signatureText = null)
    {
        var env = new JObject { ["format"] = format };
        if (kid != null) env["kid"] = kid;
        env["payload"] = payloadText ?? Convert.ToBase64String(payload);
        env["signature"] = signatureText ?? Convert.ToBase64String(signature);
        return env.ToString(Formatting.Indented).ReplaceLineEndings("\n") + "\n";
    }

    private static string Signed(Key key, string format, JToken payload, bool withKid = true) => SignedBytes(key, format, Bytes(payload), withKid);

    private static string SignedBytes(Key key, string format, byte[] payload, bool withKid = true) =>
        Envelope(format, withKid ? key.Kid : null, payload, key.Sign(payload));

    private static string Time(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static string B64(int n, byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, n).ToArray());
    private static string Url(string b64) => b64.TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static JObject V1(Action<JObject>? edit = null)
    {
        var p = new JObject
        {
            ["id"] = "FS-DEV-0001",
            ["licensee"] = "Self Check",
            ["product"] = "sdk",
            ["features"] = new JArray("sdk", "ai"),
            ["whiteLabel"] = false,
            ["issued"] = "2026-11-01",
            ["expires"] = "2027-11-01",
            ["machines"] = new JArray(),
        };
        edit?.Invoke(p);
        return p;
    }

    /// <summary>A License-2 payload as the server writes it (spec §3.4: the 12 keys, in order): perpetual (expires
    /// 9999-12-31) unless <paramref name="expires"/> names its last day, issued an hour before the checks' clock unless
    /// <paramref name="issuedAt"/> says otherwise, bound to M1 and H1.</summary>
    private static JObject V2(Action<JObject>? edit = null, string expires = NoEnd, DateTimeOffset? issuedAt = null)
    {
        var p = new JObject
        {
            ["fmt"] = L2,
            ["id"] = LicenseNumber,
            ["licensee"] = "Self Check Lab",
            ["features"] = new JArray("ai", "sdk", "studio"),
            ["whiteLabel"] = false,
            ["trial"] = false,
            ["expires"] = expires,
            ["issuedAt"] = Time(issuedAt ?? Now.AddHours(-1)),
            ["machines"] = new JArray(M1),
            ["hardwareId"] = H1,
            ["activationId"] = ActivationId,
            ["dkh"] = B64(32, 9),
        };
        edit?.Invoke(p);
        return p;
    }

    /// <summary>A timed License-2 payload: <paramref name="lastDay"/> is its last valid day.</summary>
    private static JObject Timed(string lastDay, Action<JObject>? edit = null) => V2(edit, expires: lastDay);

    /// <summary>The v2 keys v3 dropped (spec §3.4), added to a payload. A v3 client ignores them, so a lapsed lease, an
    /// instrument, an old term end or a product change nothing.</summary>
    private static void WithDroppedV2Keys(JObject p)
    {
        p["product"] = "sdk";
        p["issued"] = "2020-01-01";
        p["instruments"] = new JArray("123456");
        p["termEnds"] = "2020-12-31";
        p["leaseUntil"] = "2020-01-08T00:00:00Z";
        p["activation"] = new JObject
        {
            ["id"] = "act_old", ["mode"] = "online", ["secret"] = B64(32, 7), ["sv"] = 1, ["epoch"] = 0, ["dkh"] = B64(32, 9),
            ["requestNonce"] = JValue.CreateNull(),
        };
        p["replaces"] = new JArray(OtherActivationId);
        p["checkin"] = new JObject { ["url"] = "https://licensing.example.invalid/api/licensing/", ["everyMinutes"] = 60 };
        p["nonce"] = "q83vEjRWeJA0VniQEjRWeA";
    }

    /// <summary>The same members in reverse order: clients read members by name.</summary>
    private static JObject Reversed(JObject p)
    {
        var reversed = new JObject();
        foreach (var member in p.Properties().Reverse().ToList()) reversed.Add(member.Name, member.Value.DeepClone());
        return reversed;
    }

    /// <summary>A CheckIn-1 payload (spec §3.6: the 5 keys, in order) answering a request for
    /// <paramref name="activationId"/>.</summary>
    private static JObject CheckInPayload(string nonce, string status = "active", string activationId = ActivationId) => new()
    {
        ["fmt"] = C1, ["activationId"] = activationId, ["nonce"] = nonce, ["serverTime"] = Time(Now), ["status"] = status,
    };

    // a fixed operating system for the messages: the Windows and Linux text unless macOS
    private static LicenseContext Ctx(DateTimeOffset? now = null, string? m1 = "", string? h1 = null, string? legacy = null,
                                      Dictionary<string, TombstoneReason>? tombstones = null,
                                      Dictionary<string, LicenseMark>? marks = null, bool macOS = false,
                                      TimeProvider? clock = null) => new()
    {
        Clock = clock ?? new FixedClock(now ?? Now),
        M1 = m1 == "" ? M1 : m1,
        H1 = h1,
        LegacyId = legacy,
        IsMacOS = macOS,
        Tombstones = tombstones ?? new Dictionary<string, TombstoneReason>(StringComparer.Ordinal),
        Marks = marks ?? new Dictionary<string, LicenseMark>(StringComparer.Ordinal),
    };

    private static Dictionary<string, TombstoneReason> Tomb(string activationId, TombstoneReason reason) =>
        new(StringComparer.Ordinal) { [activationId] = reason };

    private static Dictionary<string, LicenseMark> Mark(string activationId, LicenseMark mark) =>
        new(StringComparer.Ordinal) { [activationId] = mark };

    private static string Sha(JToken payload) => Convert.ToHexStringLower(SHA256.HashData(Bytes(payload)));

    // ---- cases --------------------------------------------------------------------------------------------------------

    private static List<Case> Cases(Key prod, Key next, Key dev, Key rogue)
    {
        var list = new List<Case>();
        void Add(string name, string? text, LicenseContext context, string expect, string? feature = null, string? messageHas = null) =>
            list.Add(new Case(name, text, context, expect, feature, MessageHas: messageHas));
        string V1Doc(Action<JObject>? edit = null) => Signed(dev, L1, V1(edit), withKid: false);

        // v1: today's meaning, damaged when malformed (§3.10)
        Add("v1 canonical", V1Doc(), Ctx(), "valid");
        Add("v1 expired", V1Doc(p => p["expires"] = "2026-11-14"), Ctx(), "expired", messageHas: "expired on 2026-11-14.");
        Add("v1 on its last day", V1Doc(p => p["expires"] = "2026-11-15"), Ctx(), "valid");
        Add("v1 other computer", V1Doc(p => p["machines"] = new JArray(OtherM1)), Ctx(), "other-computer", messageHas: $"(this one is {M1})");
        Add("v1 bound to this computer", V1Doc(p => p["machines"] = new JArray(OtherM1, M1)), Ctx(), "valid");
        Add("v1 machine id in lowercase", V1Doc(p => p["machines"] = new JArray(M1.ToLowerInvariant())), Ctx(), "valid");
        Add("v1 empty machines = any computer", V1Doc(), Ctx(m1: OtherM1), "valid");
        Add("v1 ISO expires", V1Doc(p => p["expires"] = "2027-11-01T00:00:00Z"), Ctx(), "damaged");
        Add("v1 string features", V1Doc(p => p["features"] = "sdk"), Ctx(), "damaged");
        Add("v1 features with a number", V1Doc(p => p["features"] = new JArray("sdk", 1)), Ctx(), "damaged");
        Add("v1 BOM in the payload", SignedBytes(dev, L1, [0xEF, 0xBB, 0xBF, .. Bytes(V1())], withKid: false), Ctx(), "damaged");
        Add("v1 payload an array", Signed(dev, L1, new JArray(1, 2), withKid: false), Ctx(), "damaged");
        Add("v1 payload a string", Signed(dev, L1, new JValue("x"), withKid: false), Ctx(), "damaged");
        Add("v1 with fmt", V1Doc(p => p.AddFirst(new JProperty("fmt", L1))), Ctx(), "damaged");
        foreach (var field in LicenseFormats.V2OnlyFields)
            Add($"v1 with v2-only \"{field}\" (null)", V1Doc(p => p[field] = JValue.CreateNull()), Ctx(), "damaged");
        Add("v1 expires null = no end", V1Doc(p => p["expires"] = JValue.CreateNull()), Ctx(), "valid");
        Add("v1 expires \"\" = no end", V1Doc(p => p["expires"] = ""), Ctx(), "valid");
        Add("v1 expires absent = no end", V1Doc(p => p.Remove("expires")), Ctx(), "valid");
        Add("v1 expires a number", V1Doc(p => p["expires"] = 20271101), Ctx(), "damaged");
        Add("v1 expires 2027-02-30", V1Doc(p => p["expires"] = "2027-02-30"), Ctx(), "damaged");
        Add("v1 ISO issued", V1Doc(p => p["issued"] = "2026-11-01T00:00:00Z"), Ctx(), "damaged");
        Add("v1 whiteLabel a string", V1Doc(p => p["whiteLabel"] = "true"), Ctx(), "damaged");
        Add("v1 id a number", V1Doc(p => p["id"] = 7), Ctx(), "damaged");
        Add("v1 unknown member ignored", V1Doc(p => p["comment"] = "kept"), Ctx(), "valid");
        Add("v1 issued in the future", V1Doc(p => p["issued"] = "2027-01-01"), Ctx(), "valid");
        // any valid file grants every feature (§2, §8.7): Require(feature) checks validity only
        Add("v1 Require a feature it lists, in other case", V1Doc(), Ctx(), "valid", feature: "SDK");
        Add("v1 Require a feature it doesn't list", V1Doc(), Ctx(), "valid", feature: "analysis");
        Add("v1 Require on an expired file", V1Doc(p => p["expires"] = "2026-11-14"), Ctx(), "expired", feature: "sdk");
        Add("v1 file: tombstones and marks never match (no activation id)", V1Doc(),
            Ctx(tombstones: new(StringComparer.Ordinal) { ["FS-DEV-0001"] = TombstoneReason.Deactivated, [Sha(V1())] = TombstoneReason.Revoked },
                marks: Mark("FS-DEV-0001", LicenseMark.Suspended)), "valid");

        // relabeling (§0.1 B1, §3.3)
        var perpetual = V2();
        string perpetualDoc = Signed(prod, L2, perpetual);
        Add("v2 payload in a kid-less v1 envelope", Signed(dev, L1, perpetual, withKid: false), Ctx(h1: H1), "damaged");
        Add("v2 payload in a v1 envelope with the t-prod kid", Signed(prod, L1, perpetual), Ctx(h1: H1), "signature");
        Add("v2 with the kid removed", Signed(prod, L2, perpetual, withKid: false), Ctx(h1: H1), "signature");
        Add("CheckIn-1 payload in a License-2 envelope", Signed(prod, L2, CheckInPayload("n-1")), Ctx(), "damaged");
        Add("v1 payload in a License-2 envelope", Signed(prod, L2, V1()), Ctx(), "damaged");
        Add("v2 fmt License-1 in a License-2 envelope", Signed(prod, L2, V2(p => p["fmt"] = L1)), Ctx(), "damaged");
        Add("v2 without fmt", Signed(prod, L2, V2(p => p.Remove("fmt"))), Ctx(), "damaged");
        Add("v1 payload carrying activationId", V1Doc(p => p["activationId"] = ActivationId), Ctx(), "damaged");
        Add("v1 payload carrying dkh", V1Doc(p => p["dkh"] = B64(32, 9)), Ctx(), "damaged");
        Add("CheckIn-1 envelope offered as a license", Signed(prod, C1, CheckInPayload("n-1")), Ctx(), "not-a-license");
        Add("valid: t-prod", perpetualDoc, Ctx(h1: H1), "valid");
        Add("valid: t-next (the pre-loaded spare)", Signed(next, L2, perpetual), Ctx(h1: H1), "valid");
        Add("valid: dev key, License-2 with its kid", Signed(dev, L2, perpetual), Ctx(h1: H1), "valid");
        Add("valid: dev key, License-1 with its kid", Signed(dev, L1, V1()), Ctx(), "valid");

        // encoding and envelope (§3.2–3.3)
        byte[] ob = Bytes(perpetual);
        byte[] sig = prod.Sign(ob);
        Add("unknown kid", Signed(rogue, L2, perpetual), Ctx(h1: H1), "update-needed",
            messageHas: "This license was signed with a key this version doesn't know; update the software.");
        Add("rogue signature under the t-prod kid", Envelope(L2, prod.Kid, ob, rogue.Sign(ob)), Ctx(h1: H1), "signature");
        Add("DER signature", Envelope(L2, prod.Kid, ob, prod.SignDer(ob)), Ctx(h1: H1), "signature");
        Add("63-byte signature", Envelope(L2, prod.Kid, ob, sig[..63]), Ctx(h1: H1), "signature");
        Add("65-byte signature", Envelope(L2, prod.Kid, ob, [.. sig, 0]), Ctx(h1: H1), "signature");
        Add("one payload byte changed after signing", Envelope(L2, prod.Kid, [.. ob[..40], (byte)(ob[40] ^ 1), .. ob[41..]], sig), Ctx(h1: H1), "signature");
        Add("signature over other bytes", Envelope(L2, prod.Kid, ob, prod.Sign([.. ob, 0x20])), Ctx(h1: H1), "signature");
        string payloadB64 = Convert.ToBase64String(ob), sigB64 = Convert.ToBase64String(sig);
        Add("base64url payload", Envelope(L2, prod.Kid, ob, sig, payloadText: Url(payloadB64)), Ctx(h1: H1), "damaged");
        Add("base64url signature", Envelope(L2, prod.Kid, ob, sig, signatureText: Url(sigB64)), Ctx(h1: H1), "damaged");
        Add("payload base64 with a line break", Envelope(L2, prod.Kid, ob, sig, payloadText: payloadB64.Insert(16, "\n")), Ctx(h1: H1), "damaged");
        Add("payload base64 with a space", Envelope(L2, prod.Kid, ob, sig, payloadText: payloadB64.Insert(16, " ")), Ctx(h1: H1), "damaged");
        Add("signature base64 without padding", Envelope(L2, prod.Kid, ob, sig, signatureText: sigB64.TrimEnd('=')), Ctx(h1: H1), "damaged");
        Add("signature base64 with stray bits", Envelope(L2, prod.Kid, ob, sig, signatureText: sigB64[..^2] + "B="), Ctx(h1: H1), "damaged");
        Add("empty payload", Envelope(L2, prod.Kid, ob, sig, payloadText: ""), Ctx(h1: H1), "damaged");
        // the kid is checked before the base64 (as the website's verifyEnvelope does)
        Add("unknown kid, bad base64", Envelope(L2, rogue.Kid, ob, sig, payloadText: Url(payloadB64)), Ctx(h1: H1), "update-needed");
        Add("kid-less License-2, bad base64", Envelope(L2, null, ob, sig, payloadText: Url(payloadB64)), Ctx(h1: H1), "signature");
        Add("License-1 under the t-prod kid, bad base64", Envelope(L1, prod.Kid, ob, sig, payloadText: Url(payloadB64)), Ctx(h1: H1), "signature");
        string good = Envelope(L2, prod.Kid, ob, sig);                  // one fixed signature: ECDSA signatures are randomized
        Add("format in other case", good.Replace(L2, "filmsense-license-2"), Ctx(h1: H1), "not-a-license");
        Add("format missing", good.Replace($"\"format\": \"{L2}\",\n", ""), Ctx(h1: H1), "not-a-license");
        Add("format a number", good.Replace($"\"format\": \"{L2}\"", "\"format\": 2"), Ctx(h1: H1), "not-a-license");
        Add("unknown format", good.Replace(L2, "FilmSense-License-3"), Ctx(h1: H1), "not-a-license");
        Add("not JSON", "This is not a license.", Ctx(), "damaged");
        Add("empty text", "", Ctx(), "damaged");
        Add("JSON array", "[]", Ctx(), "damaged");
        Add("not UTF-8", null, Ctx(), "damaged");
        Add("duplicate format member", good.Replace("{\n", $"{{\n  \"format\": \"{L1}\",\n"), Ctx(h1: H1), "damaged");
        Add("comment in the envelope", good.Replace("{\n", "{\n  // comment\n"), Ctx(h1: H1), "damaged");
        Add("trailing comma in the envelope", good.Replace("\"\n}", "\",\n}"), Ctx(h1: H1), "damaged");
        Add("single quotes in the envelope", good.Replace("\"format\"", "'format'"), Ctx(h1: H1), "damaged");
        Add("BOM before the envelope", "\uFEFF" + good, Ctx(h1: H1), "damaged");
        Add("text after the envelope", good + "{}", Ctx(h1: H1), "damaged");
        Add("kid a number", good.Replace($"\"kid\": \"{prod.Kid}\"", "\"kid\": 1"), Ctx(h1: H1), "damaged");
        Add("kid empty", good.Replace($"\"kid\": \"{prod.Kid}\"", "\"kid\": \"\""), Ctx(h1: H1), "damaged");
        Add("kid in other case", good.Replace($"\"kid\": \"{prod.Kid}\"", "\"kid\": \"T-PROD\""), Ctx(h1: H1), "update-needed");
        Add("kid null = kid-less (v1)", V1Doc().Replace("{\n", "{\n  \"kid\": null,\n"), Ctx(), "valid");
        Add("payload missing", good.Replace($"\"payload\": \"{payloadB64}\",\n", ""), Ctx(h1: H1), "damaged");
        Add("signature a number", good.Replace($"\"signature\": \"{sigB64}\"", "\"signature\": 1"), Ctx(h1: H1), "damaged");
        Add("extra envelope member ignored", good.Replace("{\n", "{\n  \"note\": \"x\",\n"), Ctx(h1: H1), "valid");
        string v1Text = V1().ToString(Formatting.None);
        Add("payload with a duplicate member", SignedBytes(dev, L1, Encoding.UTF8.GetBytes(v1Text.Replace("{\"id\"", "{\"id\":\"X\",\"id\"")), false), Ctx(), "damaged");
        Add("payload with a comment", SignedBytes(dev, L1, Encoding.UTF8.GetBytes(v1Text.Replace("{\"id\"", "{/*c*/\"id\"")), false), Ctx(), "damaged");
        Add("payload with a trailing comma", SignedBytes(dev, L1, Encoding.UTF8.GetBytes(v1Text[..^1] + ",}"), false), Ctx(), "damaged");
        Add("payload not UTF-8", SignedBytes(dev, L1, [.. Encoding.UTF8.GetBytes(v1Text[..^1] + ",\"x\":\""), 0xFF, .. "\"}"u8], false), Ctx(), "damaged");
        Add("payload 16 levels deep", SignedBytes(dev, L1, Encoding.UTF8.GetBytes(v1Text[..^1] + ",\"x\":" + new string('[', 15) + new string(']', 15) + "}"), false), Ctx(), "valid");
        Add("payload 17 levels deep", SignedBytes(dev, L1, Encoding.UTF8.GetBytes(v1Text[..^1] + ",\"x\":" + new string('[', 16) + new string(']', 16) + "}"), false), Ctx(), "damaged");
        // §8.5: at most 64 KiB is read; longer text is damaged before parsing (padded here with an ignored member)
        string Padded(int length) => good.Insert(2, $"  \"note\": \"{new string('x', length - good.Length - 14)}\",\n");
        Add("envelope of exactly 64 KiB", Padded(SignedDocument.MaxTextLength), Ctx(h1: H1), "valid");
        Add("envelope of 64 KiB + 1 character", Padded(SignedDocument.MaxTextLength + 1), Ctx(h1: H1), "damaged");
        Add("65 KiB envelope", Padded(65 * 1024), Ctx(h1: H1), "damaged");

        // no clock rules (§8.3): nothing compares the clock with issuedAt, there is no high-water, and a perpetual file
        // never reads the clock
        Add("issuedAt 400 days after the clock", Signed(prod, L2, V2(issuedAt: Now.AddDays(400))), Ctx(h1: H1), "valid");
        Add("timed file issued 400 days after the clock", Signed(prod, L2, V2(expires: "2028-12-31", issuedAt: Now.AddDays(400))), Ctx(h1: H1), "valid");
        Add("timed file with the clock at 0001-01-01T00:00:00Z", Signed(prod, L2, Timed("2027-11-14")),
            Ctx(new DateTimeOffset(1, 1, 1, 0, 0, 0, TimeSpan.Zero), h1: H1), "valid");
        Add("perpetual file at 9999-12-31T23:59:59Z", perpetualDoc, Ctx(new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero), h1: H1), "valid");
        Add("perpetual file at 9999-12-31T23:59:59Z, issued 400 days earlier", Signed(prod, L2, V2(issuedAt: new DateTimeOffset(9998, 11, 26, 0, 0, 0, TimeSpan.Zero))),
            Ctx(new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero), h1: H1), "valid");
        Add("perpetual file never reads the clock", perpetualDoc, Ctx(h1: H1, clock: new ThrowingClock()), "valid");
        Add("v1 file without an end never reads the clock", V1Doc(p => p.Remove("expires")), Ctx(clock: new ThrowingClock()), "valid");

        // expires (§8.3 step 5), UTC days: this computer's own time zone must not matter
        var timed = Signed(prod, L2, Timed("2026-12-15"));
        Add("timed file on its last day", timed, Ctx(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero), h1: H1), "valid");
        Add("timed file at the last second of its last day", timed, Ctx(new DateTimeOffset(2026, 12, 15, 23, 59, 59, TimeSpan.Zero), h1: H1), "valid");
        Add("timed file the next day, 00:00:00 UTC", timed, Ctx(new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero), h1: H1), "expired",
            messageHas: $"The license \"{LicenseNumber}\" expired on 2026-12-15.");
        Add("timed file the next day, given in UTC-6", timed, Ctx(new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.FromHours(-6)), h1: H1), "expired");
        Add("timed file on its last day in UTC, given in UTC+14", timed, Ctx(new DateTimeOffset(2026, 12, 16, 13, 59, 59, TimeSpan.FromHours(14)), h1: H1), "valid");
        Add("timed file a year past its last day", Signed(prod, L2, Timed("2025-11-15")), Ctx(h1: H1), "expired", messageHas: "expired on 2025-11-15.");
        Add("timed trial past its last day", Signed(prod, L2, Timed("2026-11-14", p => p["trial"] = true)), Ctx(h1: H1), "expired");
        Add("perpetual file (expires 9999-12-31)", perpetualDoc, Ctx(h1: H1), "valid");
        Add("v2 null expires", Signed(prod, L2, V2(p => p["expires"] = JValue.CreateNull())), Ctx(h1: H1), "damaged");
        Add("v2 expires absent", Signed(prod, L2, V2(p => p.Remove("expires"))), Ctx(h1: H1), "damaged");
        Add("v2 expires \"\"", Signed(prod, L2, V2(p => p["expires"] = "")), Ctx(h1: H1), "damaged");
        Add("v2 ISO expires", Signed(prod, L2, V2(p => p["expires"] = "2027-02-01T00:00:00Z")), Ctx(h1: H1), "damaged");
        Add("v2 expires 2027-02-30", Signed(prod, L2, V2(p => p["expires"] = "2027-02-30")), Ctx(h1: H1), "damaged");
        Add("v2 expires 10000-01-01", Signed(prod, L2, V2(p => p["expires"] = "10000-01-01")), Ctx(h1: H1), "damaged");

        // v2 payload (§3.4, §8.3 step 2): the client reads the 12 keys by name, each with its exact JSON type
        void Bad(string name, Action<JObject> edit) => Add("v2 " + name, Signed(prod, L2, V2(edit)), Ctx(h1: H1), "damaged");
        Bad("id empty", p => p["id"] = "");
        Bad("id missing", p => p.Remove("id"));
        Bad("id a number", p => p["id"] = 7);
        Bad("licensee missing", p => p.Remove("licensee"));
        Bad("licensee null", p => p["licensee"] = JValue.CreateNull());
        Bad("features empty", p => p["features"] = new JArray());
        Bad("features a string", p => p["features"] = "studio");
        Bad("features with a number", p => p["features"] = new JArray("studio", 1));
        Bad("whiteLabel a string", p => p["whiteLabel"] = "false");
        Bad("whiteLabel missing", p => p.Remove("whiteLabel"));
        Bad("trial missing", p => p.Remove("trial"));
        Bad("trial null", p => p["trial"] = JValue.CreateNull());
        Bad("issuedAt missing", p => p.Remove("issuedAt"));
        Bad("issuedAt null", p => p["issuedAt"] = JValue.CreateNull());
        Bad("issuedAt a day", p => p["issuedAt"] = "2026-11-14");
        Bad("issuedAt with an offset", p => p["issuedAt"] = "2026-11-14T12:00:00+00:00");
        Bad("issuedAt with fractions", p => p["issuedAt"] = "2026-11-14T12:00:00.000Z");
        Bad("issuedAt with Arabic-Indic digits", p => p["issuedAt"] = "٢٠٢٦-11-14T12:00:00Z");
        Bad("machines empty", p => p["machines"] = new JArray());
        Bad("machines with two computers", p => p["machines"] = new JArray(M1, OtherM1));
        Bad("machines null", p => p["machines"] = JValue.CreateNull());
        Bad("machines a string", p => p["machines"] = M1);
        Bad("machines with a number", p => p["machines"] = new JArray(1));
        Bad("hardwareId a number", p => p["hardwareId"] = 1);
        Bad("activationId missing", p => p.Remove("activationId"));
        Bad("activationId empty", p => p["activationId"] = "");
        Bad("activationId null", p => p["activationId"] = JValue.CreateNull());
        Bad("activationId a number", p => p["activationId"] = 12);
        Bad("dkh missing", p => p.Remove("dkh"));
        Bad("dkh null", p => p["dkh"] = JValue.CreateNull());
        Bad("dkh of 31 bytes", p => p["dkh"] = B64(31, 9));
        Bad("dkh of 33 bytes", p => p["dkh"] = B64(33, 9));
        Bad("dkh base64url", p => p["dkh"] = Url(B64(32, 0xFB)));
        Bad("dkh hex", p => p["dkh"] = Convert.ToHexString(Enumerable.Repeat((byte)9, 32).ToArray()));
        Add("v2 hardwareId null", Signed(prod, L2, V2(p => p["hardwareId"] = JValue.CreateNull())), Ctx(h1: H1), "valid");
        Add("v2 hardwareId absent (counts as null)", Signed(prod, L2, V2(p => p.Remove("hardwareId"))), Ctx(h1: OtherH1), "valid");
        Add("v2 unknown member ignored", Signed(prod, L2, V2(p => p["future"] = new JObject())), Ctx(h1: H1), "valid");
        Add("v2 members in another order", Signed(prod, L2, Reversed(V2())), Ctx(h1: H1), "valid");
        Add("v2 with the keys v3 dropped (a lapsed lease, an instrument, an old term end): ignored", Signed(prod, L2, V2(WithDroppedV2Keys)), Ctx(h1: H1), "valid");
        Add("v2 features it doesn't know (clients check only the shape)", Signed(prod, L2, V2(p => p["features"] = new JArray("future-feature"))), Ctx(h1: H1), "valid");
        Add("v2 trial with no end date (the server checks trial, not the client)", Signed(prod, L2, V2(p => p["trial"] = true)), Ctx(h1: H1), "valid");
        Add("v2 Require a feature it doesn't list", perpetualDoc, Ctx(h1: H1), "valid", feature: "analysis");
        Add("v2 Require a feature it lists, in other case", perpetualDoc, Ctx(h1: H1), "valid", feature: "Studio");
        Add("v2 Require on another computer", perpetualDoc, Ctx(m1: OtherM1, h1: H1), "other-computer", feature: "studio");

        // computer (§8.3 step 6)
        Add("m1 + h1 match", perpetualDoc, Ctx(h1: H1), "valid");
        Add("m1 match, local h1 unknown", perpetualDoc, Ctx(h1: null), "valid");
        Add("m1 match, other h1", perpetualDoc, Ctx(h1: OtherH1), "hardware-changed",
            messageHas: "was activated before this computer's hardware changed; activate this computer again.");
        Add("h1-only match", perpetualDoc, Ctx(m1: OtherM1, h1: H1), "other-computer",
            messageHas: "was activated on another computer or before the operating system was reinstalled; activate this computer again.");
        Add("h1-only match on a Mac", perpetualDoc, Ctx(m1: OtherM1, h1: H1, macOS: true), "other-computer",
            messageHas: "was activated on another computer; activate this Mac.");
        Add("file without hardwareId, local h1 known", Signed(prod, L2, V2(p => p["hardwareId"] = JValue.CreateNull())), Ctx(h1: OtherH1), "valid");
        Add("v2 machine id in lowercase (v2 ids are exact)", Signed(prod, L2, V2(p => p["machines"] = new JArray(M1.ToLowerInvariant()))), Ctx(h1: H1), "other-computer");
        Add("v2 hardwareId in lowercase (exact)", Signed(prod, L2, V2(p => p["hardwareId"] = H1.ToLowerInvariant())), Ctx(h1: H1), "hardware-changed");
        Add("no m1 here (fallback id)", perpetualDoc, Ctx(m1: null, h1: H1, legacy: M1), "machine-id-unavailable",
            messageHas: "This computer's ID couldn't be read; restart the program, and contact Film Sense support if it happens again.");
        Add("no m1 here, v1 file (v1 unchanged)", V1Doc(p => p["machines"] = new JArray(M1)), Ctx(m1: null, legacy: LegacyId), "other-computer",
            messageHas: $"(this one is {LegacyId})");
        Add("Linux legacy id: v1", V1Doc(p => p["machines"] = new JArray(LegacyId)), Ctx(legacy: LegacyId), "valid");
        Add("Linux legacy id: v2", Signed(prod, L2, V2(p => { p["machines"] = new JArray(LegacyId); p["hardwareId"] = JValue.CreateNull(); })),
            Ctx(legacy: LegacyId), "other-computer");

        // tombstones and marks, by activation id (§8.3 steps 3–4, §8.6)
        Add("tombstone: deactivated", perpetualDoc, Ctx(h1: H1, tombstones: Tomb(ActivationId, TombstoneReason.Deactivated)), "deactivated",
            messageHas: $"The license \"{LicenseNumber}\" was deactivated on this computer.");
        Add("tombstone: removed", perpetualDoc, Ctx(h1: H1, tombstones: Tomb(ActivationId, TombstoneReason.Removed)), "removed",
            messageHas: $"This computer is no longer on the license \"{LicenseNumber}\"; activate it again.");
        Add("tombstone: revoked", perpetualDoc, Ctx(h1: H1, tombstones: Tomb(ActivationId, TombstoneReason.Revoked)), "revoked",
            messageHas: $"The license \"{LicenseNumber}\" has been revoked.");
        Add("mark: suspended", perpetualDoc, Ctx(h1: H1, marks: Mark(ActivationId, LicenseMark.Suspended)), "suspended",
            messageHas: $"The license \"{LicenseNumber}\" is turned off.");
        Add("mark: expired, on a perpetual file", perpetualDoc, Ctx(h1: H1, marks: Mark(ActivationId, LicenseMark.Expired)), "expired",
            messageHas: $"The license \"{LicenseNumber}\" has ended.");
        Add("mark: None is no mark", perpetualDoc, Ctx(h1: H1, marks: Mark(ActivationId, LicenseMark.None)), "valid");
        Add("tombstone of another activation", perpetualDoc, Ctx(h1: H1, tombstones: Tomb(OtherActivationId, TombstoneReason.Removed)), "valid");
        Add("mark of another activation", perpetualDoc, Ctx(h1: H1, marks: Mark(OtherActivationId, LicenseMark.Suspended)), "valid");
        Add("tombstone ids are exact (other case)", perpetualDoc, Ctx(h1: H1, tombstones: Tomb(ActivationId.ToUpperInvariant(), TombstoneReason.Revoked)), "valid");
        Add("mark ids are exact (other case)", perpetualDoc, Ctx(h1: H1, marks: Mark(ActivationId.ToUpperInvariant(), LicenseMark.Suspended)), "valid");
        Add("a tombstone under the license number doesn't match", perpetualDoc, Ctx(h1: H1, tombstones: Tomb(LicenseNumber, TombstoneReason.Deactivated)), "valid");
        Add("tombstones and marks under the payload SHA-256 don't match", perpetualDoc,
            Ctx(h1: H1, tombstones: Tomb(Sha(perpetual), TombstoneReason.Deactivated), marks: Mark(Sha(perpetual), LicenseMark.Suspended)), "valid");
        Add("tombstone before a mark", perpetualDoc,
            Ctx(h1: H1, tombstones: Tomb(ActivationId, TombstoneReason.Removed), marks: Mark(ActivationId, LicenseMark.Suspended)), "removed");
        var lapsed = Signed(prod, L2, Timed("2026-11-01"));
        Add("tombstone before expires", lapsed, Ctx(h1: H1, tombstones: Tomb(ActivationId, TombstoneReason.Revoked)), "revoked");
        Add("mark before expires", lapsed, Ctx(h1: H1, marks: Mark(ActivationId, LicenseMark.Suspended)), "suspended");
        Add("expired mark on a file past its date: the mark's text", lapsed, Ctx(h1: H1, marks: Mark(ActivationId, LicenseMark.Expired)), "expired",
            messageHas: "has ended.");
        Add("expires before the computer", Signed(prod, L2, Timed("2026-11-01", p => p["machines"] = new JArray(OtherM1))), Ctx(h1: H1), "expired");
        Add("mark before the computer", Signed(prod, L2, V2(p => p["machines"] = new JArray(OtherM1))), Ctx(h1: H1, marks: Mark(ActivationId, LicenseMark.Suspended)), "suspended");
        Add("tombstone before an unreadable machine id", perpetualDoc, Ctx(m1: null, tombstones: Tomb(ActivationId, TombstoneReason.Deactivated)), "deactivated");
        Add("Require on a tombstoned file", perpetualDoc, Ctx(h1: H1, tombstones: Tomb(ActivationId, TombstoneReason.Removed)), "removed", feature: "studio");

        // check-in responses (§3.6): acted on only when signed, echoing the request's nonce and naming its activation
        void CheckIn(string name, string? text, string expect, string? nonce = "nonce-1", string? activationId = ActivationId) =>
            list.Add(new Case(name, text, Ctx(), expect, Request: new CheckInRequest(nonce, activationId)));
        foreach (var status in CaseRunner.CheckInStatuses)
            CheckIn($"CheckIn-1 \"{status}\" echoing the nonce and naming the activation", Signed(prod, C1, CheckInPayload("nonce-1", status)), "valid");
        CheckIn("CheckIn-1 from the spare key", Signed(next, C1, CheckInPayload("nonce-1")), "valid");
        CheckIn("CheckIn-1 from the dev key with its kid", Signed(dev, C1, CheckInPayload("nonce-1")), "valid");
        CheckIn("CheckIn-1 with an unknown member", Signed(prod, C1, CheckInPayload("nonce-1").Also(p => p["message"] = "hello")), "valid");
        CheckIn("CheckIn-1 with v2's extra members", Signed(prod, C1, CheckInPayload("nonce-1").Also(p =>
        {
            p["licenseNumber"] = LicenseNumber;
            p["leaseUntil"] = Time(Now.AddDays(7));
            p["held"] = new JArray();
            p["nextCheckinSeconds"] = 3600;
        })), "valid");
        CheckIn("CheckIn-1 with a wrong nonce", Signed(prod, C1, CheckInPayload("nonce-2")), "ignored");
        CheckIn("CheckIn-1 naming another activation", Signed(prod, C1, CheckInPayload("nonce-1", activationId: OtherActivationId)), "ignored");
        CheckIn("CheckIn-1 with v2's status \"deactivated\" (unknown)", Signed(prod, C1, CheckInPayload("nonce-1", "deactivated")), "ignored");
        CheckIn("CheckIn-1 with a status in other case", Signed(prod, C1, CheckInPayload("nonce-1", "Active")), "ignored");
        CheckIn("CheckIn-1 with a numeric status", Signed(prod, C1, CheckInPayload("nonce-1").Also(p => p["status"] = 1)), "ignored");
        CheckIn("CheckIn-1 without a status", Signed(prod, C1, CheckInPayload("nonce-1").Also(p => p.Remove("status"))), "ignored");
        CheckIn("CheckIn-1 with a numeric nonce", Signed(prod, C1, CheckInPayload("x").Also(p => p["nonce"] = 1)), "ignored");
        CheckIn("CheckIn-1 without activationId", Signed(prod, C1, CheckInPayload("nonce-1").Also(p => p.Remove("activationId"))), "ignored");
        CheckIn("CheckIn-1 without serverTime", Signed(prod, C1, CheckInPayload("nonce-1").Also(p => p.Remove("serverTime"))), "ignored");
        CheckIn("CheckIn-1 with serverTime in milliseconds", Signed(prod, C1, CheckInPayload("nonce-1").Also(p => p["serverTime"] = "2026-11-15T12:00:00.000Z")), "ignored");
        CheckIn("CheckIn-1 without fmt", Signed(prod, C1, CheckInPayload("nonce-1").Also(p => p.Remove("fmt"))), "ignored");
        CheckIn("CheckIn-1 kid-less from the dev key", Signed(dev, C1, CheckInPayload("nonce-1"), withKid: false), "ignored");
        CheckIn("CheckIn-1 signed by a rogue key under t-prod", Envelope(C1, prod.Kid, Bytes(CheckInPayload("nonce-1")), rogue.Sign(Bytes(CheckInPayload("nonce-1")))), "ignored");
        CheckIn("CheckIn-1 from an unknown kid", Signed(rogue, C1, CheckInPayload("nonce-1")), "ignored");
        CheckIn("License-2 payload in a CheckIn-1 envelope", Signed(prod, C1, perpetual), "ignored");
        CheckIn("License-2 envelope offered as a check-in", perpetualDoc, "ignored");
        CheckIn("check-in response not JSON", "<html>502 Bad Gateway</html>", "ignored");
        CheckIn("no request nonce: nothing matches", Signed(prod, C1, CheckInPayload("nonce-1")), "ignored", nonce: null);
        CheckIn("no request activation: nothing matches", Signed(prod, C1, CheckInPayload("nonce-1")), "ignored", activationId: null);
        return list;
    }
}
