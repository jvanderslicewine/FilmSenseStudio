using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FilmSense.Sdk.Licensing;
using Newtonsoft.Json;

// fslicense: checks the engine's license verifier and makes dev-key License-1 files (licensing spec §10 step 4). It
// makes no keys: only the website's scripts/licensing/make-signing-key.mjs does.
//
// fslicense verify-fixtures <dir> [--compiled-trust]
//     runs the website's cross-language fixtures (test-fixtures/licensing) through the engine's verifier, and the label
//     cases of its client/labels.json through the engine's label cleaning; trusts the fixtures' trust.json keys, or with
//     --compiled-trust only the keys compiled into this build. Exit 1 on any FAIL.
// fslicense selfcheck
//     the verifier's rules and the client documents, checked with throwaway in-memory keys. Exit 1 on any FAIL.
// fslicense selftest --root <dir> [--fail-at write|flush|tombstone|move|state]
//     the license store, state, tombstones, notices, entitlements and h1 (spec §10 step 7), in a new folder under <dir>
//     (never the real store; FILMSENSE_HOME and FILMSENSE_LICENSE_OFFLINE=1 are set for it), with throwaway keys and no
//     network. --fail-at runs only the interrupted-write checks for that point ("state": the state file's saves). Exit 1
//     on any FAIL.
// fslicense selftest-net [--root <dir>]
//     the licensing client, the check-in scheduler and the request files (spec §10 step 11), against an in-process stub
//     server (a localhost HttpListener on a free port) that signs with throwaway keys; fake clocks for the schedule and
//     the timeouts, plus two real-time checks. Runs in a new folder under <dir> (default: the temp folder; never the real
//     store), with FILMSENSE_HOME and FILMSENSE_LICENSE_SERVER pointing at that folder and the stub; nothing reaches the
//     real license servers. Exit 1 on any FAIL. (--child … is its own child process.)
// fslicense selftest-sdk [--root <dir>]
//     the SDK's License façade and Guard, the `filmsense license` commands (run in-process, and as filmsense processes) and
//     the native library's license exports' code (spec §10 steps 6 and 13), against an in-process stub server that signs
//     with throwaway keys; FILMSENSE_HOME and FILMSENSE_LICENSE_SERVER point at a new folder under <dir> (default: the temp
//     folder; never the real store) and at the stub. Nothing reaches the real license servers. Exit 1 on any FAIL.
// fslicense selftest-studio [--root <dir>]
//     FS Studio's licensing service and the texts of its License page and activation screen (spec §10 step 16; the app's
//     UI-free LicensingService.cs and LicensingViews.cs are compiled into this tool), against the same kind of stub and a
//     fake clock; FILMSENSE_HOME and FILMSENSE_LICENSE_SERVER point at a new folder under <dir> (default: the temp folder;
//     never the real store) and at the stub. Nothing reaches the real license servers. Exit 1 on any FAIL.
// fslicense make-client-fixtures <dir>
//     one sample of each plain-JSON client document (spec §3.5, §10 step 5), made by the engine's ClientDocuments, for the
//     website's test-fixtures/licensing/client and its client-docs test.
// fslicense trust
//     the build's FS-LICENSE-KEYS marker and the license keys compiled into it, each followed by the SHA-256
//     fingerprint of its SubjectPublicKeyInfo, worded as the website's make-signing-key.mjs prints it, so a key's
//     fingerprint can be compared with what a release trusts (the fingerprint drill, spec §9.2 L1)
// fslicense issue --key <dev-1 private key.pem> --licensee "Name" [--product sdk] [--features sdk,ai] [--days 365]
//                 [--machine FS-...] [--white-label] [--id ID] --out license.fslic
//     DEV-KEY LICENSE-1 FILES ONLY, for testing: a kid-less FilmSense-License-1 file signed with the development key
//     "dev-1", which only dev-key builds (and the v1 SDK) accept. It runs only in a dev-key build (Debug, or
//     -p:FilmSenseLicenseKeys=dev) and refuses any other key. Licenses for customers come only from the license server.
// fslicense machine-id      this computer's ID, as the v1 SDK reads it
// fslicense show <license.fslic>
//     a license file's terms as the engine reads them (§8.3 steps 1-2), and whether it is valid on this computer (steps
//     3-6 without the local tombstones and marks); it reads no license store and makes no network call
var a = args.ToList();
string? Opt(string n) { int i = a.IndexOf(n); if (i < 0 || i + 1 >= a.Count) return null; var v = a[i + 1]; a.RemoveRange(i, 2); return v; }
bool Flag(string n) => a.Remove(n);

switch (a.FirstOrDefault())
{
    case "issue":   // dev-key License-1 files only
    {
        string keyPath = Opt("--key") ?? throw new ArgumentException("--key?");
        string licensee = Opt("--licensee") ?? throw new ArgumentException("--licensee?");
        string product = Opt("--product") ?? "sdk";
        string[] features = (Opt("--features") ?? product).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int days = int.Parse(Opt("--days") ?? "365", CultureInfo.InvariantCulture);
        string? machine = Opt("--machine");
        string id = Opt("--id") ?? "FS-" + DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
        string outPath = Opt("--out") ?? throw new ArgumentException("--out?");
        bool whiteLabel = Flag("--white-label");

        // only the development key "dev-1" signs License-1 (spec §3.3), and only a dev-key build knows it: checked before
        // the key file is read, then the key itself
        var dev1 = FilmSense.Licensing.LicenseTrust.CompiledKeys.FirstOrDefault(k => k.Kid == "dev-1")
                   ?? throw new InvalidOperationException("issue makes dev-key License-1 files only; run it from a dev-key build (Debug, or -p:FilmSenseLicenseKeys=dev).");
        using var ec = ECDsa.Create();
        ec.ImportFromPem(File.ReadAllText(keyPath));
        if (Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()) != dev1.PublicKey)
            throw new ArgumentException("issue makes dev-key License-1 files only, and --key is not the development key \"dev-1\".");

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var terms = new
        {
            id, licensee, product, features, whiteLabel,
            issued = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            expires = days != 0 ? today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,   // 0 = no end date
            machines = machine == null ? Array.Empty<string>() : new[] { machine },
        };
        byte[] payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(terms));
        byte[] sig = ec.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        File.WriteAllText(outPath, JsonConvert.SerializeObject(new
        {
            format = License.Format,
            payload = Convert.ToBase64String(payload),
            signature = Convert.ToBase64String(sig),
        }, Formatting.Indented));
        Console.WriteLine($"issued {id} to {licensee}: {outPath} (a dev-key License-1 file, for testing)");
        return 0;
    }
    case "machine-id":
        Console.WriteLine(MachineIdentity.Current);
        return 0;
    case "show":
    {
        // the engine directly: the SDK's License API would also start its background check-in
        string file = a.ElementAtOrDefault(1) ?? throw new ArgumentException("license file?");
        FilmSense.Licensing.LicenseTerms terms;
        try { terms = FilmSense.Licensing.LicenseTerms.Read(File.ReadAllText(file)); }
        catch (FilmSense.Licensing.LicenseException ex)
        {
            Console.WriteLine("NOT a license this build reads: " + ex.Message);
            return 1;
        }
        Console.WriteLine(JsonConvert.SerializeObject(new
        {
            terms.Format, terms.Kid, terms.Id, terms.Licensee, terms.Product, terms.Features, terms.WhiteLabel, terms.Trial,
            Issued = terms.Issued.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Expires = terms.Expires is { } day && day != DateOnly.MaxValue ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            terms.Machines, terms.HardwareId, terms.ActivationId,
        }, Formatting.Indented));
        var context = FilmSense.Licensing.LicenseContext.ForThisComputer();
        var here = new FilmSense.Licensing.LicenseContext { M1 = context.M1, LegacyId = context.LegacyId, H1 = FilmSense.Licensing.HardwareIdentity.Current };
        Console.WriteLine(FilmSense.Licensing.LicenseValidator.Check(terms, here) is { } refusal ? "NOT valid here: " + refusal.Message : "valid on this computer");
        return 0;
    }
    case "verify-fixtures":
    {
        bool compiledTrust = Flag("--compiled-trust");
        return FilmSense.LicenseTool.VerifyFixtures.Run(a.ElementAtOrDefault(1) ?? throw new ArgumentException("fixtures folder?"), compiledTrust);
    }
    case "selfcheck":
        return FilmSense.LicenseTool.SelfCheck.Run();
    case "selftest":
    {
        bool writer = Flag("--writer");
        string? root = Opt("--root");
        if (writer)   // one of the selftest's own writer processes
            return FilmSense.LicenseTool.SelfTest.Writer(root ?? throw new ArgumentException("--root?"),
                int.Parse(Opt("--index") ?? "0", CultureInfo.InvariantCulture), int.Parse(Opt("--count") ?? "20", CultureInfo.InvariantCulture));
        string? failAt = Opt("--fail-at");
        if (root == null)
        {
            Console.Error.WriteLine("fslicense selftest --root <dir> [--fail-at write|flush|tombstone|move|state]");
            return 2;
        }
        return FilmSense.LicenseTool.SelfTest.Run(root, failAt);
    }
    case "selftest-net":
    {
        if (a.Contains("--child")) return FilmSense.LicenseTool.SelfTestNet.Child(a);   // one of the selftest's own child processes
        return FilmSense.LicenseTool.SelfTestNet.Run(Opt("--root"));
    }
    case "selftest-sdk":
        return FilmSense.LicenseTool.SelfTestSdk.Run(Opt("--root"));
    case "selftest-studio":
        return FilmSense.LicenseTool.SelfTestStudio.Run(Opt("--root"));
    case "make-client-fixtures":
        return FilmSense.LicenseTool.ClientFixtures.Run(a.ElementAtOrDefault(1) ?? throw new ArgumentException("fixtures folder?"));
    case "trust":
        // the same lines and values as make-signing-key.mjs (lowercase hex SHA-256 of the SubjectPublicKeyInfo bytes), and
        // as `filmsense license trust`
        foreach (string line in FilmSense.Licensing.LicenseTrust.Describe()) Console.WriteLine(line);
        return 0;
    default:
        Console.WriteLine("fslicense verify-fixtures <dir> [--compiled-trust] | selfcheck | trust" +
                          " | selftest --root <dir> [--fail-at write|flush|tombstone|move|state] | selftest-net [--root <dir>] | selftest-sdk [--root <dir>]" +
                          " | selftest-studio [--root <dir>]" +
                          " | make-client-fixtures <dir>" +
                          " | issue --key <dev-1 key.pem> --licensee NAME [...] --out f.fslic (dev-key License-1 files only)" +
                          " | machine-id | show <f.fslic>");
        return 2;
}
