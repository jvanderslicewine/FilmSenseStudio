using FilmSense.Licensing;
using FilmSense.Sdk;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SdkLicense = FilmSense.Sdk.Licensing.License;
using SdkLicenseException = FilmSense.Sdk.Licensing.LicenseException;

namespace FilmSense.Cli;

/// <summary>The console a CLI command talks to: the real one, or a test's (input then counts as redirected, so the
/// license key is never prompted for).</summary>
public sealed class CliConsole(TextWriter output, TextWriter error, TextReader input, bool inputRedirected, Func<ConsoleKeyInfo>? readKey = null)
{
    public TextWriter Out { get; } = output;
    public TextWriter Error { get; } = error;
    public TextReader In { get; } = input;
    public bool InputRedirected { get; } = inputRedirected;
    /// <summary>Reads one key without echoing it (the license key prompt); null when there is no keyboard.</summary>
    public Func<ConsoleKeyInfo>? ReadKey { get; } = readKey;

    /// <summary>The process's console.</summary>
    public static CliConsole System => new(Console.Out, Console.Error, Console.In, Console.IsInputRedirected, () => Console.ReadKey(intercept: true));
}

/// <summary>
/// <c>filmsense license …</c> (licensing spec §8.10). Every subcommand works without a license. Exit codes: 0 done (for
/// status: licensed here), 1 failed or not licensed, 2 wrong usage.
/// <code>
/// filmsense license [status] [--json]
/// filmsense license &lt;file|text&gt;
/// filmsense license activate [--key-file F] [--label L]
/// filmsense license checkin
/// filmsense license deactivate [&lt;number&gt;] [--out f.fsdeact]
/// filmsense license offline-request [--label L] --out r.fsreq
/// filmsense license import &lt;f.fslic&gt; [--machine-wide]
/// filmsense license offline-deactivate &lt;number&gt; --out f.fsdeact
/// filmsense license remove &lt;number&gt;
/// filmsense license trust
/// </code>
/// The license key comes from a no-echo prompt, --key-file, FILMSENSE_LICENSE_KEY or stdin ("-"); a key typed on the
/// command line still works, with a warning. The key is never echoed, and it is masked in errors. Public only so the
/// license tool's selftest can run the commands in-process against its stub; nothing else uses it.
/// </summary>
public static class LicenseCommand
{
    public const string Usage =
        "filmsense license [status] [--json] | <file|text> | activate [--key-file F] [--label L] | checkin | deactivate [<number>] [--out f.fsdeact]" +
        " | offline-request [--label L] --out r.fsreq | import <f.fslic> [--machine-wide] | offline-deactivate <number> --out f.fsdeact" +
        " | remove <number> | trust";

    /// <summary>The subcommands that start no background check-in: the ones that do their own sends, the ones that make
    /// no network call, and the build's trust (spec §8.9 step 8, §8.10).</summary>
    public static bool StartsBackground(IReadOnlyList<string> args) =>
        args.Count == 0 || args[0] is not ("activate" or "checkin" or "deactivate" or "offline-request" or "import" or "offline-deactivate" or "trust");

    private static string SdkVersion => FilmSenseSdk.ApiVersion.ToString(3);

    /// <summary>Runs <c>filmsense license</c> with <paramref name="args"/> (what follows "license", without --json) and
    /// returns the exit code.</summary>
    public static int Run(IReadOnlyList<string> args, bool json, CliConsole console)
    {
        var a = args.ToList();
        string? Option(string name)
        {
            int i = a.IndexOf(name);
            if (i < 0) return null;
            if (i + 1 >= a.Count) throw new UsageException($"{name} needs a value.");
            string v = a[i + 1];
            a.RemoveRange(i, 2);
            return v;
        }
        bool Flag(string name) => a.Remove(name);

        try
        {
            string sub = a.Count > 0 ? a[0] : "status";
            var process = LicensingProcess.Get(SdkVersion);
            // the outbox settled before any command reads the store (spec §8.9 step 7): a deactivation that stopped after
            // its document is finished first, so checkin sends it and deactivate sees it (trust reads no store)
            if (sub != "trust") process.SettleOutboxOnce();
            switch (sub)
            {
                case "status":
                    Expect(a, 1);
                    return Status(process, json, console);

                case "activate":
                {
                    string? keyFile = Option("--key-file");
                    string? label = Option("--label");
                    Expect(a, 2);
                    string key = Key(keyFile, a.Count > 1 ? a[1] : null, console);
                    try
                    {
                        var license = SdkLicense.ActivateAsync(key, label).GetAwaiter().GetResult();
                        return Done(console, json, $"FS SDK is activated on this computer (license {license.Id}).",
                                    new JObject { ["license"] = license.Id, ["file"] = FileOf(process, license.ActivationId) is { } f ? f : JValue.CreateNull() });
                    }
                    catch (SdkLicenseException ex) { return Failed(console, json, Mask(ex.Message, key)); }
                }

                case "checkin":
                    Expect(a, 1);
                    return CheckIn(process, json, console);

                case "deactivate":
                {
                    string? outPath = Option("--out");
                    Expect(a, 2);
                    return Deactivate(process, a.Count > 1 ? a[1] : null, outPath, json, console);
                }

                case "offline-request":
                {
                    string? label = Option("--label");
                    string outPath = Option("--out") ?? throw new UsageException("offline-request needs --out <file.fsreq>.");
                    Expect(a, 1);
                    var r = process.Files.WriteRequest(outPath, label);
                    if (!r.Ok) return Failed(console, json, r.Message);
                    int saved = Done(console, json,
                        $"Saved the request file {r.Path}; upload it in the customer portal under Computers without internet.",
                        new JObject { ["file"] = r.Path });
                    if (!json) console.Out.WriteLine("Then run: filmsense license import <the license file you downloaded>");
                    return saved;
                }

                case "import":
                {
                    bool machineWide = Flag("--machine-wide");
                    Expect(a, 2);
                    string file = a.Count > 1 ? a[1] : throw new UsageException("import needs the license file (.fslic).");
                    var r = process.Files.Import(file, machineWide);
                    if (!r.Ok) return Failed(console, json, r.Message);
                    if (!r.Installed) return Done(console, json, r.Message ?? "A newer license file for this computer is already installed.", null);
                    process.SearchAgainNow();
                    var extra = new JObject { ["file"] = r.Path, ["note"] = r.Note is { } n ? n : JValue.CreateNull() };
                    if (r.Validity is { } refusal)
                    {
                        if (!json) console.Out.WriteLine($"Installed {r.Path}.");
                        return Failed(console, json, refusal.Message, extra);
                    }
                    if (!json)
                    {
                        console.Out.WriteLine($"Installed {r.Path}.");
                        if (r.Note is { } note) console.Out.WriteLine(note);
                    }
                    return Done(console, json, "FS SDK is activated on this computer.", extra);
                }

                case "offline-deactivate":
                {
                    string outPath = Option("--out") ?? throw new UsageException("offline-deactivate needs --out <file.fsdeact>.");
                    Expect(a, 2);
                    string number = a.Count > 1 ? a[1] : throw new UsageException("offline-deactivate needs the license number.");
                    var r = process.Files.WriteDeactivationFile(number, outPath);
                    if (!r.Ok)
                    {
                        // not "deactivated" while this computer's own steps aren't finished, and no outbox file to upload
                        // before they are (spec §8.9 steps 2 and 5): the save error alone
                        if (r.Deactivated && !r.Unfinished && !json) console.Out.WriteLine(LicensingTexts.Deactivated);
                        return Failed(console, json, r.Message, new JObject { ["outbox"] = !r.Unfinished && r.OutboxPath is { } o ? o : JValue.CreateNull() });
                    }
                    if (!json) console.Out.WriteLine(LicensingTexts.Deactivated);
                    return Done(console, json, $"Upload {r.Path} in the customer portal to remove this computer from the license.",
                        new JObject { ["file"] = r.Path });
                }

                case "remove":
                {
                    Expect(a, 2);
                    string number = a.Count > 1 ? a[1] : throw new UsageException("remove needs the license number.");
                    var r = process.Store.Remove(number, out int removed);
                    if (!r.Ok) return Failed(console, json, r.Message);
                    if (removed == 0) return Failed(console, json, $"No license file of \"{number}\" is installed for this user on this computer.");
                    // one sentence; "deactivate frees it" is gone: with its file removed, this computer can't deactivate that license
                    return Done(console, json,
                        $"Removed {removed} license file{(removed == 1 ? "" : "s")} of \"{number}\"; Film Sense wasn't told, so this computer still counts as in use.",
                        new JObject { ["removed"] = removed });
                }

                case "trust":
                    Expect(a, 1);
                    if (json) Write(console, new JObject { ["marker"] = LicenseTrust.BuildMarker, ["keys"] = new JArray(LicenseTrust.Describe().Skip(1)) });
                    else foreach (string line in LicenseTrust.Describe()) console.Out.WriteLine(line);
                    return 0;

                default:
                {
                    // a license file or its text: checked with all of §8.3 and used for this run, not installed
                    Expect(a, 1);
                    try { SdkLicense.Use(sub); }
                    catch (SdkLicenseException ex) { return Failed(console, json, ex.Message); }
                    return Status(process, json, console);
                }
            }
        }
        catch (UsageException ex)
        {
            console.Error.WriteLine("error: " + ex.Message);
            console.Error.WriteLine(Usage);
            return 2;
        }
    }

    // ---- the subcommands -------------------------------------------------------------------------------------------

    private static int Status(LicensingProcess process, bool json, CliConsole console)
    {
        var facts = LicenseStatusReport.Read(process);
        if (json) Write(console, LicenseStatusReport.Json(facts, process.Store, TimeZoneInfo.Local));
        else foreach (string line in LicenseStatusReport.Text(facts, process.Store, TimeZoneInfo.Local)) console.Out.WriteLine(line);
        return facts.Licensed ? 0 : 1;
    }

    // every pending deactivation first, then one check per license file, each waiting up to 30 s
    private static int CheckIn(LicensingProcess process, bool json, CliConsole console)
    {
        var lines = new List<string>();
        bool ok;
        if (process.Client.Options.Endpoints.Off)
        {
            lines.Add(process.Client.Options.Endpoints.OffReason!);
            ok = false;
        }
        else
        {
            var (outcome, sent) = process.CheckInNowAsync().GetAwaiter().GetResult();
            if (sent.Done > 0) lines.Add(sent.Done == 1 ? "Film Sense has this computer's deactivation." : $"Film Sense has {sent.Done} deactivations of this computer.");
            if (sent.Final > 0) lines.Add(LicensingTexts.DeactivationRefused);
            if (sent.Pending > 0)
            {
                lines.Add(sent.Pending == 1 ? "A deactivation wasn't sent yet." : $"{sent.Pending} deactivations weren't sent yet.");
                lines.Add(sent.Failure?.Text ?? LicensingTexts.CouldntReachServer);
            }
            switch (outcome.Run)
            {
                case CheckInRun.NoUserFolder:
                case CheckInRun.Skipped:
                    if (outcome.Message is { } why) lines.Add(why);
                    break;
                case CheckInRun.NothingToCheck:
                    lines.Add(LicensingTexts.NothingToCheck);
                    break;
                case CheckInRun.Done:
                    foreach (var f in outcome.Files)
                    {
                        // a notice's own sentence follows the check-in line (below)
                        if (f.Applied is { } applied) lines.Add($"Checked in: {f.LicenseNumber}{Effect(applied.Effect)}.");
                        else if (f.Contact) lines.Add($"Checked in: {f.LicenseNumber}.");
                        else lines.Add($"{f.LicenseNumber}: {f.Failure!.Text}");
                    }
                    break;
            }
            ok = outcome.Contact || (outcome.Run == CheckInRun.NothingToCheck && sent.Done + sent.Final > 0 && sent.Pending == 0);
        }

        var facts = LicenseStatusReport.Read(process);
        if (json)
        {
            var o = LicenseStatusReport.Json(facts, process.Store, TimeZoneInfo.Local);
            o["checkin"] = new JObject { ["ok"] = ok, ["messages"] = new JArray(lines) };
            Write(console, o);
        }
        else
        {
            foreach (string line in lines) console.Out.WriteLine(line);
            console.Out.WriteLine(CheckInReport.Line(facts.State.Check, TimeZoneInfo.Local));
            if (facts.Status.Notice is { } n) console.Out.WriteLine(n.Message(LicenseStatusReport.App, TimeZoneInfo.Local));
        }
        return ok ? 0 : 1;
    }

    // what an applied answer did, in words, after "Checked in: <number>"; a notice says nothing here, because its sentence
    // is printed after the check-in line
    private static string Effect(AnswerEffect effect) => effect switch
    {
        AnswerEffect.AlreadyStopped or AnswerEffect.Marked or AnswerEffect.Tombstoned => "; this license stopped on this computer",
        AnswerEffect.Cleared => "; this license works again on this computer",
        _ => "",
    };

    // the deactivation, with --out also its file (saved first, so it exists even when the post fails); "Saved for sending"
    // and exit 0 when Film Sense couldn't be told yet; while this computer's own steps aren't finished (§8.9 step 2), exit 0
    // with the sentence that the next start finishes it, neither "deactivated" nor the outbox file, and why on its own line
    // on stderr (with --json too, as --out's save error)
    private static int Deactivate(LicensingProcess process, string? number, string? outPath, bool json, CliConsole console)
    {
        number ??= TheOneLicense(process);
        string? saved = null, reported = null;
        if (outPath != null)
        {
            var file = process.Files.WriteDeactivationFile(number, outPath);
            if (!file.Ok && !file.Deactivated) return Failed(console, json, file.Message);
            if (!file.Ok)
            {
                // "Couldn't save to <path>; a copy is kept in <outbox>.", or why this computer's own steps aren't finished
                reported = file.Message;
                console.Error.WriteLine(reported);
            }
            saved = file.Path;
        }
        var r = process.Client.DeactivateAsync(number).GetAwaiter().GetResult();
        var extra = new JObject
        {
            ["outcome"] = r.Outcome.ToString().ToLowerInvariant(),
            ["license"] = r.LicenseNumber is { } n ? n : JValue.CreateNull(),
            ["file"] = saved is { } s ? s : JValue.CreateNull(),
            // the outbox document stays only while Film Sense hasn't got it (done deletes it); it isn't named while this
            // computer's own steps aren't finished, as it mustn't be uploaded before they are
            ["outbox"] = r.Outcome is DeactivationOutcome.Pending or DeactivationOutcome.Final && !r.Unfinished && r.OutboxPath is { } o ? o : JValue.CreateNull(),
        };
        switch (r.Outcome)
        {
            case DeactivationOutcome.Refused:
                return Failed(console, json, r.Message, extra);
            case DeactivationOutcome.Done:
            {
                int done = Done(console, json, LicensingTexts.Deactivated, extra);
                if (saved != null && !json) console.Out.WriteLine($"Saved the deactivation file {saved}.");
                return done;
            }
            case DeactivationOutcome.Pending:
            {
                if (!json && !r.Unfinished) console.Out.WriteLine(LicensingTexts.Deactivated);
                int pending = Done(console, json, r.CliMessage ?? r.Message, extra);
                // why it isn't finished here, on its own line on stderr, once (--out may have printed it already)
                if (r.Unfinished && r.Why is { } why && why != reported) console.Error.WriteLine(why);
                // offline is when the --out file matters most: it is confirmed here too, as in the done case
                if (saved != null && !json) console.Out.WriteLine($"Saved the deactivation file {saved}.");
                return pending;
            }
            default:   // final: refused for good; the file stays to upload in the portal
                if (!json) console.Out.WriteLine(LicensingTexts.Deactivated);
                return Failed(console, json, $"{r.Message} ({saved ?? r.OutboxPath})", extra);
        }
    }

    // the license number when this computer holds exactly one license (deactivate may leave it out)
    private static string? TheOneLicense(LicensingProcess process)
    {
        var snapshot = process.Store.Snapshot();
        var numbers = process.Client.FilesToCheck(snapshot).Select(t => t.Id).Distinct(StringComparer.Ordinal).ToList();
        return numbers.Count == 1 ? numbers[0] : null;
    }

    // ---- the license key -------------------------------------------------------------------------------------------

    private static string Key(string? keyFile, string? positional, CliConsole console)
    {
        string? key;
        if (keyFile != null)
        {
            byte[]? bytes = AtomicFile.ReadCapped(keyFile, 4096, out string? error, out bool tooLarge);
            if (error != null) throw new UsageException(error);
            if (bytes is null || tooLarge) throw new UsageException($"{keyFile} doesn't hold a license key.");
            key = System.Text.Encoding.UTF8.GetString(bytes).Trim().TrimStart('\uFEFF');
        }
        else if (positional == "-") key = console.In.ReadLine()?.Trim();
        else if (positional != null)
        {
            console.Error.WriteLine("warning: a license key typed on the command line may be kept in your shell history; use --key-file, FILMSENSE_LICENSE_KEY or - (stdin) next time.");
            key = positional.Trim();
        }
        else if (Environment.GetEnvironmentVariable("FILMSENSE_LICENSE_KEY") is { Length: > 0 } fromEnvironment) key = fromEnvironment.Trim();
        else if (!console.InputRedirected && console.ReadKey != null) key = Prompt(console);
        else throw new UsageException("No license key: give it with --key-file F, FILMSENSE_LICENSE_KEY, or - to read it from stdin.");
        return string.IsNullOrEmpty(key) ? throw new UsageException("The license key is empty.") : key;
    }

    // a no-echo prompt: one '*' per character
    private static string Prompt(CliConsole console)
    {
        console.Out.Write("License key: ");
        var key = new System.Text.StringBuilder();
        while (true)
        {
            var k = console.ReadKey!();
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace)
            {
                if (key.Length > 0)
                {
                    key.Length--;
                    console.Out.Write("\b \b");
                }
                continue;
            }
            if (k.KeyChar is >= ' ' and not '\u007f')
            {
                key.Append(k.KeyChar);
                console.Out.Write('*');
            }
        }
        console.Out.WriteLine();
        return key.ToString().Trim();
    }

    /// <summary>The key, in any form it was typed (with or without dashes, any case), replaced by "FSK-*****".</summary>
    internal static string Mask(string? text, string key)
    {
        text ??= "";
        string compact = new(key.Where(char.IsLetterOrDigit).ToArray());
        foreach (string form in new[] { key, compact }.Where(f => f.Length >= 4).Distinct())
            text = text.Replace(form, "FSK-*****", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    // ---- output ------------------------------------------------------------------------------------------------------

    private static int Done(CliConsole console, bool json, string? message, JObject? extra)
    {
        if (json) Write(console, Result(true, message, extra));
        else if (message != null) console.Out.WriteLine(message);
        return 0;
    }

    private static int Failed(CliConsole console, bool json, string? message, JObject? extra = null)
    {
        message ??= FileLock.BusyMessage;
        if (json) Write(console, Result(false, message, extra));
        else console.Error.WriteLine(message);
        return 1;
    }

    private static JObject Result(bool ok, string? message, JObject? extra)
    {
        var o = new JObject { ["ok"] = ok, ["message"] = message is { } m ? m : JValue.CreateNull() };
        if (extra != null)
            foreach (var p in extra.Properties()) o[p.Name] = p.Value;
        return o;
    }

    // JSON as the CLI writes it, with the "Powered by Film Sense" stamp (as every file the SDK writes)
    private static void Write(CliConsole console, JObject o)
    {
        if (FilmSense.Sdk.Licensing.Attribution.FileStamp is { Length: > 0 } stamp) o["poweredBy"] = stamp;
        console.Out.WriteLine(o.ToString(Formatting.Indented));
    }

    // the installed file of an activation (the newest)
    private static string? FileOf(LicensingProcess process, string? activationId) =>
        activationId is null ? null : process.Entitlements.Status().Files
            .Where(f => f.Terms?.ActivationId == activationId && f.Candidate.Location is LicenseLocation.User or LicenseLocation.MachineWide)
            .OrderByDescending(f => f.Terms!.IssuedAt).Select(f => f.Candidate.Path).FirstOrDefault();

    private static void Expect(List<string> a, int max)
    {
        var unknown = a.FirstOrDefault(x => x.StartsWith("--", StringComparison.Ordinal));
        if (unknown != null) throw new UsageException($"Unknown option {unknown}.");
        if (a.Count > max) throw new UsageException($"Unexpected argument \"{a[max]}\".");
    }

    private sealed class UsageException(string message) : Exception(message);

    /// <summary>The not-activated sentence every other CLI command refuses with (spec §8.1).</summary>
    public static string NotActivated => Entitlements.SdkNotActivatedMessage;

    /// <summary>Whether this process may use the SDK (the decision the SDK's Guard makes, spec §8.12b–c).</summary>
    public static bool Licensed => LicensingProcess.Get(SdkVersion).Decide().Open;

    /// <summary>Starts the background check-in of this CLI process (spec §8.8, §8.9 step 8).</summary>
    public static void StartBackground() => LicensingProcess.Get(SdkVersion).StartBackground();
}
