using System.Security.Cryptography;
using System.Text;
using FilmSense.Licensing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.LicenseTool;

/// <summary>
/// <c>fslicense make-client-fixtures &lt;dir&gt;</c> (licensing spec §10 step 5): one sample of each plain-JSON client
/// document (§3.5), made by the engine's <see cref="ClientDocuments"/>, for the website's
/// lib/licensing/__tests__/client-docs.test.ts, which checks each against its zod schema. Written to
/// C:\CODE\FilmSenseWebsite\test-fixtures\licensing\client.
/// <list type="bullet">
/// <item>activate.json and activate-retire.json: Activate-1 without and with retire;</item>
/// <item>checkin-request.json: CheckIn-Request-1 embedding a License-2;</item>
/// <item>deactivation.fsdeact: Deactivation-1 with the fixed test deactivation key;</item>
/// <item>request.fsreq and request-retire.fsreq: LicenseRequest-1 without and with retire.</item>
/// </list>
/// Every value is fixed (the spec's test vectors), so every file but checkin-request.json is the same at each run: the
/// License-2 it embeds is §3.4's example payload, signed with a throwaway key made for the run and never written. kids are
/// the throwaway test kids "t-prod" and "t-next" (as in the cross-language fixtures), so the files don't depend on the
/// build's compiled keys. Only the six files and a README are written; nothing in the folder is deleted, so the
/// hand-written labels.json (the label cases fslicense verify-fixtures and client-docs.test.ts check) stays as it is.
/// </summary>
internal static class ClientFixtures
{
    // the spec's test vectors (§3.4, §3.5, §3.7)
    private const string LicenseKey = "FSK-K7Q4M-XH2PZ-9WJ3R-TV8CD";
    private const string M1 = "FS-7AED32C17F636AF012DA";            // MachineIdentity.FromRaw("TEST-GUID-1234")
    private const string H1 = "FS-A8CA63AAFB4C78CE0557";
    private const string ActivationId = "cm4x7k2qv0003l108abcdwxyz";
    private const string Dkh = "Yw3NKWbEM2aRElRIu7JbT/QSpJxzLbLIq8G4WBvXEN0=";   // SHA-256 of the bytes 0x00..0x1f
    private const string Nonce = "AAECAwQFBgcICQoLDA0ODw";                       // the bytes 0x00..0x0f
    private const string ExamplePayloadSha256 = "21506412566218f8a26e92918ac5e322af1adaa011b24f8d93be3017c604322d";
    private static readonly byte[] DeactivationKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    /// <summary>The samples: file name, document, and what it shows.</summary>
    internal static readonly IReadOnlyList<(string File, string Format, string About)> Files =
    [
        ("activate.json", LicenseFormats.Activate1, "Activate-1 with `retire` null"),
        ("activate-retire.json", LicenseFormats.Activate1, "Activate-1 with `retire`: the Deactivation-1 of `deactivation.fsdeact`"),
        ("checkin-request.json", LicenseFormats.CheckInRequest1, "CheckIn-Request-1 embedding §3.4's example License-2"),
        ("deactivation.fsdeact", LicenseFormats.Deactivation1, "Deactivation-1 with the fixed test deactivation key"),
        ("request.fsreq", LicenseFormats.LicenseRequest1, "LicenseRequest-1 from a Mac (`h1` null), no `retire` member"),
        ("request-retire.fsreq", LicenseFormats.LicenseRequest1, "LicenseRequest-1 with `retire`"),
    ];

    public static int Run(string dir)
    {
        dir = Path.GetFullPath(dir);
        using var prod = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var trust = LicenseTrust.UseForTesting(
        [
            TrustedKey.Production("t-prod", Convert.ToBase64String(prod.ExportSubjectPublicKeyInfo())),
            TrustedKey.Production("t-next", Convert.ToBase64String(next.ExportSubjectPublicKeyInfo())),
        ]);

        // the vectors, checked before anything is written: the engine's dkh of the test key, and §3.4's payload bytes
        string dkh = ClientDocuments.DeactivationKeyHash(DeactivationKey);
        if (dkh != Dkh) return Fail($"the dkh of the test key is {dkh}, not {Dkh}");
        byte[] payload = Encoding.UTF8.GetBytes(ExamplePayload().ToString(Formatting.None));
        string sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        if (sha != ExamplePayloadSha256) return Fail($"the example payload's SHA-256 is {sha}, not {ExamplePayloadSha256}");

        // §3.4's example License-2, signed with the throwaway t-prod key; the engine must read it as this computer's file
        var envelope = new JObject
        {
            ["format"] = LicenseFormats.License2,
            ["kid"] = "t-prod",
            ["payload"] = Convert.ToBase64String(payload),
            ["signature"] = Convert.ToBase64String(prod.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        };
        string license = envelope.ToString(Formatting.Indented).ReplaceLineEndings("\n") + "\n";
        var terms = LicenseTerms.Read(license);
        if (terms.ActivationId != ActivationId || !terms.Machines.SequenceEqual([M1]) || terms.HardwareId != H1 ||
            Convert.ToBase64String(terms.DeactivationKeyHash!) != Dkh || terms.Expires != DateOnly.MaxValue)
            return Fail("the embedded License-2 doesn't read back as written");

        var proof = new DeactivationProof(ActivationId, DeactivationKey);
        var windows = new ClientMachine(M1, H1);
        var documents = new Dictionary<string, string>
        {
            ["activate.json"] = ClientDocuments.Activate(LicenseKey, windows, "windows", "Lab PC 7", dkh, retire: null),
            ["activate-retire.json"] = ClientDocuments.Activate(LicenseKey, windows, "windows", "Lab PC 7", dkh, proof),
            ["checkin-request.json"] = ClientDocuments.CheckInRequest(license, Nonce, "windows"),
            ["deactivation.fsdeact"] = ClientDocuments.Deactivation(proof),
            ["request.fsreq"] = ClientDocuments.LicenseRequest(new ClientMachine(M1, null), "macos", "Cleanroom Mac", dkh, retire: null),
            ["request-retire.fsreq"] = ClientDocuments.LicenseRequest(windows, "windows", "Cleanroom PC", dkh, proof),
        };

        Directory.CreateDirectory(dir);
        foreach (var (file, format, _) in Files)
        {
            string text = documents[file];
            if (JObject.Parse(text)["fmt"]?.ToString() != format) return Fail($"{file} is not a {format}");
            File.WriteAllBytes(Path.Combine(dir, file), ClientDocuments.Utf8(text));
            Console.WriteLine($"wrote {file} ({format}, {ClientDocuments.Utf8(text).Length} bytes)");
        }
        File.WriteAllText(Path.Combine(dir, "README.md"), Readme(), new UTF8Encoding(false));
        Console.WriteLine($"wrote README.md; client fixtures in {dir}");
        return 0;
    }

    // §3.4's example: a perpetual Windows file, the 12 keys in order (386 bytes)
    private static JObject ExamplePayload() => new()
    {
        ["fmt"] = LicenseFormats.License2,
        ["id"] = "FSL-20261201-K7Q4MX",
        ["licensee"] = "Example Optics Inc.",
        ["features"] = new JArray("ai", "sdk", "studio"),
        ["whiteLabel"] = false,
        ["trial"] = false,
        ["expires"] = "9999-12-31",
        ["issuedAt"] = "2026-12-01T09:30:00Z",
        ["machines"] = new JArray(M1),
        ["hardwareId"] = H1,
        ["activationId"] = ActivationId,
        ["dkh"] = Dkh,
    };

    private static int Fail(string why)
    {
        Console.Error.WriteLine($"make-client-fixtures: {why}; nothing written.");
        return 1;
    }

    private static string Readme()
    {
        var sb = new StringBuilder();
        sb.Append("""
            # Client documents (fslicense make-client-fixtures)

            One sample of each plain-JSON document FS Studio, the FS SDK and the CLI send to the license server (licensing
            spec v3 §3.5), made by the engine's `ClientDocuments` (FilmSenseStudio `FilmSense.Core/Licensing/ClientDocuments.cs`).
            `lib/licensing/__tests__/client-docs.test.ts` checks each against its zod schema in `lib/licensing/schemas.ts`,
            also with an extra member (which the schema strips).

            - Generated; never edit by hand (except `labels.json`, below). Regenerate from `C:\CODE\FilmSenseStudio` with
              `dotnet run --project tools\FilmSense.LicenseTool -- make-client-fixtures C:\CODE\FilmSenseWebsite\test-fixtures\licensing\client`,
              then run `npm test` here.
            - `labels.json` is the one file here written by hand, and the tool leaves it as it is: label inputs, and the label
              the server's `clientLabel` (`lib/licensing/labels.ts`) and the engine's `ClientDocuments.CleanLabel` must both
              make from each (§3.5, §5.4 step 1). `client-docs.test.ts` checks the server against it, and
              `fslicense verify-fixtures C:\CODE\FilmSenseWebsite\test-fixtures\licensing` the engine. A case with
              `sentWithoutNfc` also gives the label a client that can't normalize (invariant globalization, like the
              `filmsense` CLI) sends for its input: `ClientDocuments.CleanLabel` without NFC must make it, and `clientLabel`
              must make `expect` from it. A case holding a lone surrogate gives its input as `inputUnits`, its UTF-16 code
              units.
            - Each file is the document's exact text: compact JSON, UTF-8 without a BOM, no trailing newline, the members of
              §3.5 in its order. A POST body and a saved `.fsreq` or `.fsdeact` file are the same bytes.
            - The values are the spec's test vectors: the license key `FSK-K7Q4M-XH2PZ-9WJ3R-TV8CD` and the deactivation key
              made of the bytes 0x00 to 0x1f (§3.7), whose hash is every sample's `dkh`; the machine ids, activation id and
              License-2 payload of §3.4; the nonce made of the bytes 0x00 to 0x0f (§3.5). `kids` are the throwaway test kids
              `t-prod` and `t-next`.
            - `checkin-request.json` embeds §3.4's example payload signed with a throwaway key made for each run and never
              written, so only its signature changes when the files are regenerated. Nothing here can sign anything.

            | File | Document |
            |---|---|

            """);
        foreach (var (file, _, about) in Files) sb.Append($"| `{file}` | {about} |\n");
        return sb.ToString().ReplaceLineEndings("\n");
    }
}
