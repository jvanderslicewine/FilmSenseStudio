using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>The program a licensing request names in its User-Agent (licensing spec §3.5, §8.8): "studio" for FS Studio,
/// "sdk" for the SDK, the CLI and the native library.</summary>
internal enum LicensingApp { Studio, Sdk }

/// <summary>The sentences licensing shows (licensing spec §8.8, §8.9, §8.12), each one sentence, in one place.</summary>
internal static class LicensingTexts
{
    public static string CantReach(string host) => $"Can't reach {host}; check this computer's internet connection.";
    public static string Blocked(string host) => $"Something on this network blocked the connection to {host}; ask IT to allow HTTPS to {host}.";
    public const string Busy = "Film Sense's license server is busy; try again in a few minutes.";
    public const string CheckInRefused = "Film Sense couldn't accept this computer's check-in; update the software or contact Film Sense support.";
    public static string ProxySignIn(string host) => $"This network's proxy needs a sign-in; ask IT to allow HTTPS to {host}.";
    public const string DateWrong = "This computer's date is wrong; correct the date and time.";
    public const string NoAnswer = "The license server didn't answer; activating again won't use another computer.";
    public const string CouldntReachServer = "Couldn't reach the license server.";
    public const string ChecksOff = "Checks with Film Sense are turned off on this computer.";
    /// <summary>FILMSENSE_LICENSE_SERVER set to a server this build may not use (step 11: the spec says only that it is
    /// honored for the two compiled hosts; dialing the compiled hosts instead would surprise a test setup, so nothing is
    /// dialed).</summary>
    public const string ServerNotAllowed = "FILMSENSE_LICENSE_SERVER names a server this version doesn't use; checks with Film Sense are turned off.";
    /// <summary>Activation with a key while FILMSENSE_LICENSE_OFFLINE=1 (the spec gives only the License page's text), as the
    /// SDK and the CLI word it (their way in is a request file); FS Studio words it after its Use a license file button.</summary>
    public const string ActivationOff = "Checks with Film Sense are turned off on this computer; use a request file to activate it.";
    /// <summary>Check in now (FS Studio, `filmsense license checkin`, fs_license_checkin) with no license file of this computer
    /// that checks in: not activated, or only a License-1 file.</summary>
    public const string NothingToCheck = "This computer has no license to check in.";
    public const string Container = "This computer can't be activated inside a container; contact Film Sense.";
    public const string VolatileMachineId = "This computer's ID changes at every start; contact Film Sense.";
    public const string IdChanged = "FS Studio was activated here before this computer's ID changed; enter the license key to activate it again.";
    public const string Deactivated = "This computer is deactivated.";
    public static string NotToldYet(string app) =>
        $"Film Sense hasn't been told yet; {app} keeps trying, or save the deactivation file and upload it in the customer portal.";
    public static string SavedForSending(string path) =>
        $"Saved for sending: {path} (sent the next time FilmSense runs online, or upload it in the customer portal).";
    /// <summary>A deactivation queued here whose own steps on this computer couldn't be finished (spec §8.9 step 2: its
    /// license file stays valid until they are), as the CLI and fs_license_deactivate say it: that it is finished at the next
    /// start; never its outbox file, which mustn't be uploaded before then. Why is kept apart
    /// (<see cref="DeactivationResult.Why"/>): the CLI prints it on its own line on stderr; fs_last_message holds this
    /// sentence alone.</summary>
    public const string NotFinished = "This computer's deactivation isn't finished; FilmSense finishes it at its next start.";
    public const string DeactivationKeyInvalid = "Film Sense couldn't verify this deactivation; ask your license manager to remove this computer in the customer portal.";
    public const string DeactivationRefused = "Upload this file in the customer portal, or contact Film Sense support.";
    public static string CouldntSave(string path, string outbox) => $"Couldn't save to {path}; a copy is kept in {outbox}.";
    public const string RemoveInPortal = "Remove this computer in the customer portal.";
    public const string MachineWideNoKey = "This license file was installed for all users; ask an administrator to remove this computer in the customer portal.";
    public const string SharedComputer = "This turns FS Studio off for every user of this computer.";

    /// <summary>A host as the texts name it: its name, with the port when it isn't the scheme's default.</summary>
    public static string HostName(Uri host) => host.IsDefaultPort ? host.Host : $"{host.Host}:{host.Port.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>The error codes of the license server (licensing spec §6.5), with a copy of each message for an answer that
/// carries a code but no message. FS Studio and the CLI show the server's message as it comes.</summary>
internal static class LicensingCodes
{
    public static readonly IReadOnlyDictionary<string, string> Messages = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["BAD_REQUEST"] = "The request is not valid.",
        ["PAYLOAD_TOO_LARGE"] = "The request is too large.",
        ["UNSUPPORTED_MEDIA_TYPE"] = "The request must be JSON.",
        ["LICENSE_KEY_INVALID"] = "That license key isn't valid; ask your license manager for a new one.",
        ["DEACTIVATION_KEY_INVALID"] = "This deactivation file doesn't match a computer on this license.",
        ["FORBIDDEN"] = "You can't manage this license.",
        ["REAUTH_REQUIRED"] = "Enter your password to confirm.",
        ["ACCOUNT_INACTIVE"] = "This license's account is not active; contact Film Sense.",
        ["LICENSE_SUSPENDED"] = "This license is turned off.",
        ["LICENSE_REVOKED"] = "This license has been revoked.",
        ["LICENSE_EXPIRED"] = "This license has ended.",
        ["ACTIVATION_NOT_FOUND"] = "This computer is no longer on this license.",
        ["NOT_FOUND"] = "Not found.",
        ["SEATS_EXHAUSTED"] = "All computers on this license are in use; remove one in the customer portal, then try again.",
        ["TRANSFER_LIMIT"] = "This license has no computer moves left this year; contact Film Sense.",
        ["LOST_LIMIT"] = "This license already has 3 removed computers that haven't checked in since; deactivate this one on the computer itself, or contact Film Sense.",
        ["RATE_LIMITED"] = "Too many attempts; try again later.",
        ["NOT_CONFIGURED"] = "Licensing isn't available right now; try again later.",
        ["SERVER_ERROR"] = "Something went wrong; try again later.",
    };

    public static bool IsKnown(string? code) => code != null && Messages.ContainsKey(code);
}

/// <summary>
/// Where licensing requests go (licensing spec §8.8 "Hosts"): the compiled main host, then the emergency backup, tried
/// only after a connection-level failure on the main host. Release builds honor FILMSENSE_LICENSE_SERVER only for those
/// two hosts (https); dev-key builds default to http://localhost:3000/api/licensing/ and also accept any http://localhost
/// or http://127.0.0.1 URL. A FILMSENSE_LICENSE_SERVER naming one host pins that host alone (the daily synthetic check-in
/// through the backup uses it). FILMSENSE_LICENSE_OFFLINE=1 turns off every network call; so does a
/// FILMSENSE_LICENSE_SERVER this build may not use (nothing else is dialed instead).
/// </summary>
internal sealed record LicensingEndpoints
{
    public const string MainUrl = "https://licensing.filmsense.com/api/licensing/";
    public const string BackupUrl = "https://licensing.film-sense.com/api/licensing/";
    public const string DevUrl = "http://localhost:3000/api/licensing/";
    public static readonly Uri Main = new(MainUrl), Backup = new(BackupUrl);

    private LicensingEndpoints(IReadOnlyList<Uri> hosts, string? offReason)
    {
        Hosts = hosts;
        OffReason = offReason;
    }

    /// <summary>The base URLs, in the order they are tried; empty when network calls are off.</summary>
    public IReadOnlyList<Uri> Hosts { get; }
    /// <summary>Why network calls are off (FILMSENSE_LICENSE_OFFLINE=1, or a server this build may not use); null when on.</summary>
    public string? OffReason { get; }
    public bool Off => OffReason != null;
    /// <summary>The base URL in use (`status --json` "server"); null when off.</summary>
    public string? Server => Hosts.Count > 0 ? Hosts[0].AbsoluteUri : null;

    /// <summary>The compiled hosts: main, then backup.</summary>
    public static LicensingEndpoints Compiled { get; } = new([Main, Backup], null);

    /// <summary>The hosts from the environment (<paramref name="env"/> reads a variable), for a build with or without the
    /// development key.</summary>
    public static LicensingEndpoints Resolve(Func<string, string?> env, bool devKeys)
    {
        ArgumentNullException.ThrowIfNull(env);
        if (IsOn(env("FILMSENSE_LICENSE_OFFLINE"))) return new([], LicensingTexts.ChecksOff);
        string? server = env("FILMSENSE_LICENSE_SERVER");
        if (string.IsNullOrWhiteSpace(server)) return devKeys ? new([new Uri(DevUrl)], null) : Compiled;
        return Normalize(server.Trim()) is { } uri && Allowed(uri, devKeys) ? new([uri], null) : new([], LicensingTexts.ServerNotAllowed);
    }

    /// <summary>The hosts this build reads from its own environment.</summary>
    public static LicensingEndpoints FromEnvironment() => Resolve(Environment.GetEnvironmentVariable, LicenseTrust.KeySet == "dev");

    /// <summary>Hosts a test gives directly (its in-process stub); product code never calls this.</summary>
    internal static LicensingEndpoints ForTesting(params Uri[] hosts) => new(hosts.ToArray(), null);

    /// <summary>Off, with a reason (tests).</summary>
    internal static LicensingEndpoints OffForTesting(string reason) => new([], reason);

    /// <summary>Whether <paramref name="host"/> is one of the two compiled hosts.</summary>
    public static bool IsCompiledHost(Uri host) =>
        host.Host.Equals(Main.Host, StringComparison.OrdinalIgnoreCase) || host.Host.Equals(Backup.Host, StringComparison.OrdinalIgnoreCase);

    // "1" or "true", any case, spaces ignored
    private static bool IsOn(string? value) => value?.Trim() is { } v && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));

    // an absolute http(s) URL with no user, query or fragment; a bare host gets the licensing path, and the path ends in "/"
    private static Uri? Normalize(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) return null;
        string path = uri.AbsolutePath is "" or "/" ? "/api/licensing/" : uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath : uri.AbsolutePath + "/";
        return Uri.TryCreate($"{uri.Scheme}://{uri.Authority}{path}", UriKind.Absolute, out var normalized) ? normalized : null;
    }

    private static bool Allowed(Uri uri, bool devKeys)
    {
        bool compiled = uri.Scheme == "https" && uri.IsDefaultPort && IsCompiledHost(uri) && uri.AbsolutePath == Main.AbsolutePath;
        bool local = devKeys && uri.Scheme == "http" && (uri.Host == "localhost" || uri.Host == "127.0.0.1");
        return compiled || local;
    }
}

/// <summary>How requests reach the internet (licensing spec §8.8): the system proxy (HTTPS_PROXY and NO_PROXY included)
/// with this user's network credentials on Windows; a FILMSENSE_LICENSE_PROXY override; or, for tests, no proxy.</summary>
internal sealed record ProxySetting(ProxySetting.Kind Mode, Uri? Address)
{
    internal enum Kind { System, Override, None }

    public static ProxySetting System { get; } = new(Kind.System, null);
    public static ProxySetting Direct { get; } = new(Kind.None, null);
    public static ProxySetting Through(Uri address) => new(Kind.Override, address);

    /// <summary>FILMSENSE_LICENSE_PROXY: an http(s) proxy URL overrides the system proxy; anything else is ignored, with
    /// <paramref name="problem"/> saying so (Copy details).</summary>
    public static ProxySetting FromVariable(string? value, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(value)) return System;
        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0) return Through(uri);
        problem = "FILMSENSE_LICENSE_PROXY isn't a proxy address (http://host:port); the system proxy is used.";
        return System;
    }
}

/// <summary>What a <see cref="LicensingClient"/> uses. <see cref="FromEnvironment"/> gives the product's; tests set the
/// hosts (their stub), the clock (for timeouts), and two internal seams no product code sets.</summary>
internal sealed record LicensingClientOptions
{
    public LicensingApp App { get; init; } = LicensingApp.Sdk;
    /// <summary>The program's version, for the User-Agent.</summary>
    public string Version { get; init; } = "0";
    public required LicensingEndpoints Endpoints { get; init; }
    public ProxySetting Proxy { get; init; } = ProxySetting.System;
    /// <summary>A setting that couldn't be used (FILMSENSE_LICENSE_PROXY), for Copy details.</summary>
    public string? SettingProblem { get; init; }
    /// <summary>The clock of the request timeouts (and of the scheduler).</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    /// <summary>Tests only: how connections are made (to fail a host's DNS, say). Null in product code.</summary>
    internal Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? ConnectCallback { get; init; }
    /// <summary>Tests only: the certificate chain policy (a throwaway root). Null in product code: the system's trust.</summary>
    internal X509ChainPolicy? ChainPolicy { get; init; }

    /// <summary>The product's options: the hosts and the proxy from the environment, the system clock.</summary>
    public static LicensingClientOptions FromEnvironment(LicensingApp app, string version, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var proxy = ProxySetting.FromVariable(env("FILMSENSE_LICENSE_PROXY"), out string? problem);
        return new LicensingClientOptions
        {
            App = app,
            Version = version,
            Endpoints = LicensingEndpoints.Resolve(env, LicenseTrust.KeySet == "dev"),
            Proxy = proxy,
            SettingProblem = problem,
        };
    }
}

/// <summary>The kinds of failed attempt (licensing spec §8.8 "Failure texts").</summary>
internal enum FailureKind
{
    /// <summary>"Can't reach &lt;host&gt;…": DNS, connect or timeout.</summary>
    CantReach,
    /// <summary>"Something on this network blocked…": a TLS failure, a 3xx, or a body that isn't JSON.</summary>
    Blocked,
    /// <summary>"Film Sense's license server is busy…": any 5xx, or a 429 without a server message.</summary>
    Busy,
    /// <summary>"Film Sense couldn't accept this computer's check-in…": a check-in answered 400.</summary>
    CheckInRefused,
    /// <summary>"This network's proxy needs a sign-in…": a 407.</summary>
    ProxySignIn,
    /// <summary>"This computer's date is wrong…": a TLS failure whose only chain status is NotTimeValid.</summary>
    DateWrong,
    /// <summary>"The license server didn't answer…": an activation that timed out or lost its connection after it was sent.</summary>
    NoAnswer,
    /// <summary>A server's own message (a §6.5 code, such as a 429 with its text).</summary>
    ServerMessage,
}

/// <summary>A failed attempt: its kind, its sentence, what failed ("HTTP 503", or the exception type), and the host.
/// <see cref="Record"/> is what the state's check.error keeps.</summary>
internal sealed record LicensingFailure(FailureKind Kind, string Text, string What, string? Host)
{
    public string Record => $"{What}: {Text}";
    /// <summary>The four network failures after which FS Studio opens "No internet on this computer?" (spec §8.12).</summary>
    public bool OffersRequestFile => Kind is FailureKind.CantReach or FailureKind.Blocked or FailureKind.ProxySignIn or FailureKind.Busy;
}

/// <summary>What one POST came to: the host that answered or failed, the HTTP status and JSON body when there was an
/// answer, and the failure that is the same for every route (exceptions, 3xx, 407, 5xx, a body that isn't JSON, a 429
/// without a message). <see cref="ConnectionLevel"/> marks a DNS, TCP or TLS failure (the only kind that sends a request
/// to the backup host); <see cref="NotAnswered"/> one where the request may have been sent but no answer came (a timeout,
/// a dropped connection).</summary>
internal sealed record ServerReply(Uri Host, int? Status, JObject? Json, LicensingFailure? Failure, bool ConnectionLevel, bool NotAnswered)
{
    public string HostName => LicensingTexts.HostName(Host);
    /// <summary>The answer's §6.5 code, when it carries one this version knows.</summary>
    public string? Code => Json?["code"] is JValue { Type: JTokenType.String, Value: string code } && LicensingCodes.IsKnown(code) ? code : null;
    /// <summary>The answer's code as it came, a newer server's included, cleaned like <see cref="ServerMessage"/> (for the
    /// check record and the logs only).</summary>
    public string? RawCode => Json?["code"] is JValue { Type: JTokenType.String, Value: string code } ? Clean(code) : null;
    /// <summary>The answer's message (its "error"), cleaned: no control characters, at most 300 characters.</summary>
    public string? ServerMessage => Json?["error"] is JValue { Type: JTokenType.String, Value: string m } ? Clean(m) : null;

    private static string? Clean(string text)
    {
        var sb = new StringBuilder(Math.Min(text.Length, 300));
        foreach (char c in text)
            if (!char.IsControl(c) && sb.Length < 300) sb.Append(c);
        string s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }
}

/// <summary>Reads a TLS failure (licensing spec §8.8): a chain whose only status is NotTimeValid means this computer's
/// date is wrong (or the server's certificate expired, which looks the same from here).</summary>
internal static class TlsDiagnosis
{
    public static bool OnlyTimeInvalid(SslPolicyErrors errors, IReadOnlyCollection<X509ChainStatus>? statuses) =>
        errors == SslPolicyErrors.RemoteCertificateChainErrors && statuses is { Count: > 0 } && statuses.All(s => s.Status == X509ChainStatusFlags.NotTimeValid);
}

/// <summary>How a check-in run went.</summary>
internal enum CheckInRun
{
    /// <summary>Network calls are off (FILMSENSE_LICENSE_OFFLINE=1, or an unusable FILMSENSE_LICENSE_SERVER).</summary>
    Off,
    /// <summary>The user folder can't be written ("No user folder for licenses here…"), so no answer could be applied.</summary>
    NoUserFolder,
    /// <summary>No License-2 file bound to this computer and not tombstoned: nothing was sent.</summary>
    NothingToCheck,
    /// <summary>Another attempt of this user on this computer began less than 60 s ago: nothing was sent.</summary>
    Skipped,
    /// <summary>Requests were sent.</summary>
    Done,
}

/// <summary>One file's check-in: the answer applied (with what it did), an answer that was valid but changed nothing
/// (<see cref="Ignored"/>), or the failure.</summary>
internal sealed record CheckInFileResult(string ActivationId, string LicenseNumber, AnswerResult? Applied, string? Ignored, LicensingFailure? Failure)
{
    /// <summary>A verified answer came back (applied, or ignored for a reason that is no failure: not later than the
    /// last one applied, a status from a newer server, an activation tombstoned meanwhile).</summary>
    public bool Contact => Failure is null;
}

/// <summary>The outcome of <see cref="LicensingClient.CheckInAsync"/>. A run with no verified answer has the first
/// failure (its text is what Details show; a failed background check is never shown as a problem).</summary>
internal sealed record CheckInOutcome(CheckInRun Run, IReadOnlyList<CheckInFileResult> Files, LicensingFailure? Failure, string? Message)
{
    /// <summary>At least one verified answer came back.</summary>
    public bool Contact => Run == CheckInRun.Done && Files.Any(f => f.Contact);
    /// <summary>Requests went out and none brought a verified answer.</summary>
    public bool Failed => Run == CheckInRun.Done && !Contact;
}

/// <summary>Why an activation failed, which picks its buttons (spec §8.12).</summary>
internal enum ActivationFailure { None, Local, Off, PendingDeactivation, Network, NoAnswer, DateWrong, Server, File }

/// <summary>The outcome of <see cref="LicensingClient.ActivateAsync"/>: installed, or the one sentence that says why not.
/// <see cref="OffersRequestFile"/> is true after the four network failures (FS Studio then opens the no-internet
/// steps).</summary>
internal sealed record ActivationResult(bool Ok, string? Message, ActivationFailure Failure, string? Code, string? Path, string? ActivationId,
                                        bool Reused, string? RetiredActivationId, LicensingFailure? Network)
{
    public bool OffersRequestFile => Network?.OffersRequestFile == true && Failure == ActivationFailure.Network;
    public static ActivationResult Fail(ActivationFailure failure, string message, string? code = null, LicensingFailure? network = null) =>
        new(false, message, failure, code, null, null, false, null, network);
}

/// <summary>Where a deactivation stands (spec §8.9).</summary>
internal enum DeactivationOutcome
{
    /// <summary>Nothing was done (no such license here, no deactivation key, the files are busy).</summary>
    Refused,
    /// <summary>Deactivated here and Film Sense has it.</summary>
    Done,
    /// <summary>Deactivated here; Film Sense hasn't been told yet, and the outbox document is sent again on the backoff.</summary>
    Pending,
    /// <summary>Deactivated here; the server refused it for good; the outbox document stays, to upload in the portal.</summary>
    Final,
}

/// <summary>The outcome of <see cref="LicensingClient.DeactivateAsync"/>, with FS Studio's sentence and the CLI's.
/// <see cref="Unfinished"/>: pending, but this computer's own steps couldn't be finished (spec §8.9 step 2), so its license
/// file stays valid until they are; the CLI's sentence then says so instead of naming the outbox file, and
/// <see cref="Why"/> is the store's save or lock error that kept them from being finished.</summary>
internal sealed record DeactivationResult(DeactivationOutcome Outcome, string? Message, string? CliMessage, string? OutboxPath, string? ActivationId,
                                          string? LicenseNumber, LicensingFailure? Failure, bool Unfinished = false, string? Why = null)
{
    public bool Deactivated => Outcome != DeactivationOutcome.Refused;

    /// <summary>What fs_license_deactivate makes of this outcome (spec §8.11). The export only passes it on, so it is decided,
    /// and checked, here. Deactivated here: 1, with the one sentence of the CLI in fs_last_message: "This computer is
    /// deactivated.", the Saved for sending line, or, while the deactivation isn't finished here, §8.9 step 2's sentence
    /// alone (only the CLI prints <see cref="Why"/>, on stderr). Nothing deactivated, or refused for good: 0, with the
    /// refusal or the final text as the error, and fs_last_message left as it was.</summary>
    public NativeDeactivation Native => Outcome switch
    {
        DeactivationOutcome.Done => new(1, Message ?? "", null),
        DeactivationOutcome.Pending => new(1, CliMessage ?? Message ?? "", null),
        _ => new(0, null, Message ?? FileLock.BusyMessage),
    };
}

/// <summary>fs_license_deactivate's result (<see cref="DeactivationResult.Native"/>): its return value, its fs_last_message
/// (null: left as it was) and its error (null: none; otherwise the call fails with it, in fs_last_error and
/// fs_last_failure).</summary>
internal sealed record NativeDeactivation(int Code, string? Message, string? Error);

/// <summary>What one send of a deactivation document came to; <see cref="Answered"/> is false when no HTTP answer came
/// (a network failure).</summary>
internal sealed record DeactivationSend(LicenseStore.Settlement Settlement, string? Code, LicensingFailure? Failure, string? FinalText, bool Answered)
{
    public string? Record => Settlement switch
    {
        LicenseStore.Settlement.Done => null,
        LicenseStore.Settlement.Final => $"final {Code}: {FinalText}",
        _ => Failure?.Record,
    };
}

/// <summary>The outcome of <see cref="LicensingClient.SendPendingDeactivationsAsync"/>: how many were done, refused for
/// good, or left pending, and the first failure.</summary>
internal sealed record PendingSendResult(int Done, int Final, int Pending, LicensingFailure? Failure, bool Unanswered)
{
    public static readonly PendingSendResult None = new(0, 0, 0, null, false);
}

/// <summary>
/// The licensing client (licensing spec §8.8, §3.6, §8.9): one HttpClient over a SocketsHttpHandler that never follows a
/// redirect (a 3xx is an error), uses the system proxy (HTTPS_PROXY and NO_PROXY honored) with this user's network
/// credentials on Windows or the FILMSENSE_LICENSE_PROXY override, sends the plain-JSON documents of §3.5 with
/// "User-Agent: FilmSense-Licensing/1 (&lt;app&gt; &lt;version&gt;; &lt;os&gt;)", and times out after 30 s (activate, deactivate,
/// "Check in now") or 10 s (background checks). The backup host is tried only after a connection-level failure (DNS, TCP
/// or TLS) on the main host, never after an HTTP answer.
/// <list type="bullet">
/// <item><see cref="CheckInAsync"/>: one FilmSense-CheckIn-Request-1 per License-2 file bound to this computer whose
/// activation isn't tombstoned (the newer of two copies), each with a fresh single-use nonce. An answer is acted on only
/// when it verifies with a key allowed for CheckIn-1, echoes a nonce this process sent and still waits for, names the
/// request's activation, and has a serverTime later than the last one applied for that activation, or at least an hour
/// earlier (the store checks the last rule under the writer lock); the store then applies the notice rules of §3.6a and
/// installs an acceptable renewal. Unsigned answers, network failures and anything else change nothing.</item>
/// <item><see cref="ActivateAsync"/>: local refusals, pending deactivations first, pendingActivation saved (a retry reuses
/// its key and its retire), Activate-1, and the answer installed under the lock (the retired activation tombstoned only
/// after the 200).</item>
/// <item><see cref="DeactivateAsync"/> and <see cref="SendPendingDeactivationsAsync"/>: the outbox first, then the post;
/// done on a JSON 200 or a JSON 404 ACTIVATION_NOT_FOUND, final on a JSON 400, 401 or 403 with a §6.5 code, retried
/// otherwise.</item>
/// </list>
/// The writer lock is never held across a network call. FILMSENSE_LICENSE_OFFLINE=1 turns every network call off.
/// </summary>
internal sealed class LicensingClient : IDisposable
{
    /// <summary>Activate, deactivate, "Check in now" and `filmsense license checkin`.</summary>
    public static readonly TimeSpan InteractiveTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Background checks (the server answers within about 5 s even after a cold start).</summary>
    public static readonly TimeSpan BackgroundTimeout = TimeSpan.FromSeconds(10);
    /// <summary>How long making a connection (TCP and TLS) may take before it counts as a connection-level failure, which
    /// may go to the backup host; a request timeout after that is not one (step 11's own number: below the background
    /// timeout, so a host that never accepts a connection is told apart from one that doesn't answer).</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    /// <summary>An answer larger than this isn't the license server's (a check-in answer is a few KiB).</summary>
    public const int MaxAnswerBytes = 256 * 1024;

    /// <summary>Set by the selftest: any request to a compiled production host throws instead of being sent, so a test
    /// can never reach licensing.filmsense.com or licensing.film-sense.com. Product code never sets it.</summary>
    internal static volatile bool BlockCompiledHostsForTesting;

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, string> _waiting = new(StringComparer.Ordinal);   // nonce → activation id
    private readonly ConcurrentDictionary<string, (bool OnlyTime, long At)> _tls = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public LicensingClient(LicenseStore store, LicensingClientOptions options, LocalChecks? local = null)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Options = options ?? throw new ArgumentNullException(nameof(options));
        Files = new RequestFiles(store, local);
        UserAgent = $"FilmSense-Licensing/1 ({(options.App == LicensingApp.Studio ? "studio" : "sdk")} {Token(options.Version)}; {ClientDocuments.ThisOs})";

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            MaxResponseHeadersLength = 64,
        };
        var credentials = OperatingSystem.IsWindows() ? CredentialCache.DefaultNetworkCredentials : null;
        switch (options.Proxy.Mode)
        {
            case ProxySetting.Kind.None:
                handler.UseProxy = false;
                break;
            case ProxySetting.Kind.Override:
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(options.Proxy.Address!) { Credentials = credentials, BypassProxyOnLocal = false };
                break;
            default:
                handler.UseProxy = true;   // HttpClient.DefaultProxy: HTTPS_PROXY and NO_PROXY, else the system's settings
                handler.DefaultProxyCredentials = credentials;
                break;
        }
        handler.SslOptions.RemoteCertificateValidationCallback = ValidateCertificate;
        if (options.ChainPolicy != null) handler.SslOptions.CertificateChainPolicy = options.ChainPolicy;
        if (options.ConnectCallback != null) handler.ConnectCallback = options.ConnectCallback;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>A client for this computer: its store, the hosts and proxy from the environment.</summary>
    public static LicensingClient ForThisComputer(LicensingApp app, string version) =>
        new(LicenseStore.ForThisComputer(), LicensingClientOptions.FromEnvironment(app, version));

    public LicenseStore Store { get; }
    public LicensingClientOptions Options { get; }
    /// <summary>Request files, imports and deactivation files on the same store.</summary>
    public RequestFiles Files { get; }
    public string UserAgent { get; }
    public TimeProvider Clock => Options.Clock;
    /// <summary>The program's name in sentences: "FS Studio", or "the FS SDK".</summary>
    public string AppName => Options.App == LicensingApp.Studio ? ComputerNotice.Studio : ComputerNotice.Sdk;
    /// <summary>The nonces of the check-ins in flight (tests).</summary>
    internal int WaitingNonces => _waiting.Count;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _http.Dispose();
    }

    // ---- check-ins (spec §3.6, §3.6a, §8.8) ---------------------------------------------------------------------------

    /// <summary>The files a check-in sends (spec §8.8 "What is sent"): every License-2 file bound to this computer (m1
    /// listed, h1 compatible) whose activation isn't tombstoned, marked files and files past their date included; when an
    /// activation has two installed copies, only the newer. License-1 files never cause a network call.</summary>
    public List<LicenseTerms> FilesToCheck(StoreSnapshot? snapshot = null)
    {
        snapshot ??= Store.Snapshot();
        var context = snapshot.Context;
        return snapshot.Candidates
            .Select(c => c.Terms)
            .Where(t => t is { IsV1: false, ActivationId: not null } && LicenseStore.BoundHere(t, context) && context.TombstoneOf(t) == null)
            .Select(t => t!)
            .GroupBy(t => t.ActivationId!, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(t => t.IssuedAt).First())
            .ToList();
    }

    /// <summary>
    /// One check of every file of <see cref="FilesToCheck"/> (spec §8.8). <paramref name="interactive"/> ("Check in now",
    /// License.CheckInAsync, `filmsense license checkin`) always runs and waits up to 30 s; a background check waits up to
    /// 10 s and doesn't start within 60 s of another attempt of this user on this computer. lastAttemptUtc is written
    /// before the requests; a run without a verified answer records its failure in the state (shown only under Details).
    /// Never throws for network or file problems.
    /// </summary>
    public async Task<CheckInOutcome> CheckInAsync(bool interactive, CancellationToken cancel = default)
    {
        if (Options.Endpoints.Off) return new CheckInOutcome(CheckInRun.Off, [], null, Options.Endpoints.OffReason);
        if (Store.UserRootProblem is { } problem) return new CheckInOutcome(CheckInRun.NoUserFolder, [], null, problem);
        var files = FilesToCheck();
        if (files.Count == 0) return new CheckInOutcome(CheckInRun.NothingToCheck, [], null, null);
        var begin = Store.BeginAttempt(force: interactive, out bool started);
        if (!begin.Ok) return new CheckInOutcome(CheckInRun.Skipped, [], null, begin.Message);
        if (!started) return new CheckInOutcome(CheckInRun.Skipped, [], null, null);

        var results = new List<CheckInFileResult>();
        foreach (var file in files)
        {
            var (result, stop) = await CheckOneAsync(file, interactive, cancel).ConfigureAwait(false);
            results.Add(result);
            if (stop) break;   // no answer from the server (or the network): the other files would fare the same
        }
        var failure = results.Any(r => r.Contact) ? null : results.Select(r => r.Failure).FirstOrDefault(f => f != null);
        if (failure != null) Store.RecordFailure(failure.Record, failure.Host);
        return new CheckInOutcome(CheckInRun.Done, results, failure, failure?.Text);
    }

    // one file: (its result, whether the run should stop because nothing answered)
    private async Task<(CheckInFileResult Result, bool Stop)> CheckOneAsync(LicenseTerms file, bool interactive, CancellationToken cancel)
    {
        string activationId = file.ActivationId!;
        string nonce = ClientDocuments.NewNonce();
        string body;
        try { body = ClientDocuments.CheckInRequest(file.Document.Text, nonce, ClientDocuments.ThisOs); }
        catch (ArgumentException)
        {
            // a file too large to embed (the schema's 8,192 characters): the server would refuse it
            var refused = new LicensingFailure(FailureKind.CheckInRefused, LicensingTexts.CheckInRefused, "license text too long", null);
            return (new CheckInFileResult(activationId, file.Id, null, null, refused), false);
        }
        _waiting[nonce] = activationId;
        try
        {
            var reply = await PostAsync("checkin", body, interactive, cancel).ConfigureAwait(false);
            if (reply.Failure is { } transport)
                return (new CheckInFileResult(activationId, file.Id, null, null, transport), reply.Status is null);
            int status = reply.Status!.Value;
            if (status is >= 400 and < 500)
            {
                var refused = status == 429 && reply.ServerMessage is { } m
                    ? new LicensingFailure(FailureKind.ServerMessage, m, $"HTTP {status} {reply.Code ?? ""}".TrimEnd(), reply.HostName)
                    : new LicensingFailure(FailureKind.CheckInRefused, LicensingTexts.CheckInRefused, $"HTTP {status} {reply.Code ?? ""}".TrimEnd(), reply.HostName);
                return (new CheckInFileResult(activationId, file.Id, null, null, refused), false);
            }
            if (status != 200 || reply.Json!["checkin"] is not JValue { Type: JTokenType.String, Value: string text })
                return (new CheckInFileResult(activationId, file.Id, null, null, Unexpected(reply, $"HTTP {status} without a check-in answer")), false);

            // rule 2: a nonce this process sent and is still waiting for, used once
            if (!_waiting.TryRemove(nonce, out string? waitingFor) || waitingFor != activationId)
                return (new CheckInFileResult(activationId, file.Id, null, null, Unexpected(reply, "an answer to no request in flight")), false);
            var answer = CheckInAnswer.TryVerify(text, nonce, activationId, out string why);
            if (answer is null)
            {
                // a status from a newer server is a valid answer that changes nothing; any other refusal is a failure
                if (why == CheckInAnswer.UnknownStatus) return (new CheckInFileResult(activationId, file.Id, null, why, null), false);
                return (new CheckInFileResult(activationId, file.Id, null, null, Unexpected(reply, "answer not accepted (" + why.TrimEnd('.') + ")")), false);
            }
            string? renewal = reply.Json["license"] is JValue { Type: JTokenType.String, Value: string l } ? l : null;
            var applied = Store.ApplyAnswer(answer, renewal, reply.HostName);
            if (!applied.Ok)
            {
                // the answer was good but couldn't be saved (the files are busy, or can't be written): try again later
                var unsaved = new LicensingFailure(FailureKind.ServerMessage, applied.Message ?? FileLock.BusyMessage, "not saved", reply.HostName);
                return (new CheckInFileResult(activationId, file.Id, null, null, unsaved), false);
            }
            return (new CheckInFileResult(activationId, file.Id, applied.Applied ? applied : null, applied.Applied ? null : applied.Message, null), false);
        }
        finally
        {
            _waiting.TryRemove(nonce, out _);   // dropped at the request's end or timeout
        }
    }

    // an answer that isn't what the license server sends: "something on this network" changed or made it
    private static LicensingFailure Unexpected(ServerReply reply, string what) =>
        new(FailureKind.Blocked, LicensingTexts.Blocked(reply.HostName), what, reply.HostName);

    // ---- activation (spec §8.9 "Activating with a key") -------------------------------------------------------------

    /// <summary>
    /// Activates this computer with a license key (spec §8.9): local refusals first (a container, an ID that changes at
    /// every start, no OS or saved m1, no user folder); every pending deactivation is sent first (a network failure stops
    /// with "Couldn't reach the license server."); pendingActivation is saved under the lock (a retry reuses its key and
    /// its retire); then Activate-1. On a 200 the file is verified and installed under the lock with its key, its
    /// tombstone lifted, the retired activation tombstoned and deleted, the label and shared recorded and lastStop cleared.
    /// A timeout gives "The license server didn't answer; activating again won't use another computer."; an answer with a
    /// §6.5 code gives its message. The key is never logged or shown.
    /// </summary>
    public async Task<ActivationResult> ActivateAsync(string licenseKey, string? label, CancellationToken cancel = default)
    {
        var snapshot = Store.Snapshot();
        var machine = snapshot.Machine;
        if (Files.Refusal(machine) is { } refusal) return ActivationResult.Fail(ActivationFailure.Local, refusal);
        if (Options.Endpoints.Off)
            return ActivationResult.Fail(ActivationFailure.Off, Options.Endpoints.OffReason == LicensingTexts.ChecksOff ? LicensingTexts.ActivationOff : Options.Endpoints.OffReason!);
        string key = (licenseKey ?? "").Trim();
        if (key.Length is 0 or > ClientDocuments.MaxLicenseKeyChars)
            return ActivationResult.Fail(ActivationFailure.Local, LicensingCodes.Messages["LICENSE_KEY_INVALID"], "LICENSE_KEY_INVALID");

        // pending deactivations first, so their seats are free before this computer takes one
        var sent = await SendPendingDeactivationsAsync(interactive: true, cancel).ConfigureAwait(false);
        if (sent.Pending > 0 && sent.Failure is { } stopped)
            return ActivationResult.Fail(ActivationFailure.PendingDeactivation, sent.Unanswered ? LicensingTexts.CouldntReachServer : stopped.Text, null, stopped);

        // this attempt's key and retire, saved before the request: a retry after a lost reply reuses both
        var retire = Files.FindRetire(snapshot);
        PendingActivation? pending = null;
        var now = LicenseState.WholeSeconds(Clock.GetUtcNow());
        var saved = Store.UpdateState(s =>
        {
            if (s.PendingActivation is { } existing && StrictBase64.Decode(existing.Dk) is { Length: ClientDocuments.DeactivationKeyBytes })
            {
                pending = existing;
                return false;
            }
            byte[] fresh = ClientDocuments.NewDeactivationKey();
            pending = new PendingActivation(ClientDocuments.DeactivationKeyHash(fresh), Convert.ToBase64String(fresh), now, retire?.ActivationId);
            s.PendingActivation = pending;
            return true;
        });
        if (!saved.Ok || pending is null) return ActivationResult.Fail(ActivationFailure.Local, saved.Message ?? FileLock.BusyMessage);
        // a retry sends the retire its first attempt saved (none when it saved none)
        retire = pending.RetireActivationId is { } retireId
            ? retire?.ActivationId == retireId ? retire : Files.FindRetire(snapshot, retireId)
            : null;
        byte[] dk = StrictBase64.Decode(pending.Dk)!;

        string body = ClientDocuments.Activate(key, new ClientMachine(machine.M1!, machine.H1), ClientDocuments.ThisOs, label, pending.Dkh, retire?.Proof);
        var reply = await PostAsync("activate", body, interactive: true, cancel).ConfigureAwait(false);
        if (reply.Failure is { } failure)
        {
            if (reply.NotAnswered) return ActivationResult.Fail(ActivationFailure.NoAnswer, LicensingTexts.NoAnswer, null, failure);
            if (failure.Kind == FailureKind.DateWrong) return ActivationResult.Fail(ActivationFailure.DateWrong, failure.Text, null, failure);
            return ActivationResult.Fail(ActivationFailure.Network, failure.Text, null, failure);
        }
        int status = reply.Status!.Value;
        if (status == 200 && reply.Json!["license"] is JValue { Type: JTokenType.String, Value: string licenseText })
        {
            bool reused = reply.Json["reused"] is JValue { Type: JTokenType.Boolean, Value: true };
            return InstallActivation(licenseText, dk, label, reused, retire);
        }
        if (status is >= 400 and < 500 && reply.Code is { } code)
        {
            Store.UpdateState(s =>
            {
                if (s.PendingActivation?.Dkh != pending.Dkh) return false;
                s.PendingActivation = null;   // a final answer: the next attempt makes a new key
                return true;
            });
            return ActivationResult.Fail(ActivationFailure.Server, reply.ServerMessage ?? LicensingCodes.Messages[code], code);
        }
        if (status == 429) return ActivationResult.Fail(ActivationFailure.Network, LicensingTexts.Busy, null,
                                                         new LicensingFailure(FailureKind.Busy, LicensingTexts.Busy, "HTTP 429", reply.HostName));
        // a JSON 4xx with a code this version doesn't know (a newer server), or none: the license server answered, so its
        // message is shown, not the network texts (spec §8.8); not a final §6.5 answer, so pendingActivation stays for a retry
        if (status is >= 400 and < 500)
        {
            string text = reply.ServerMessage ?? LicensingCodes.Messages["SERVER_ERROR"];
            return ActivationResult.Fail(ActivationFailure.Server, text, null,
                                         new LicensingFailure(FailureKind.ServerMessage, text, $"HTTP {status} {reply.RawCode ?? "without a code"}", reply.HostName));
        }
        var odd = Unexpected(reply, $"HTTP {status}");
        return ActivationResult.Fail(ActivationFailure.Network, odd.Text, null, odd);
    }

    private ActivationResult InstallActivation(string licenseText, byte[] dk, string? label, bool reused, RetireCandidate? retire)
    {
        string dkh = ClientDocuments.DeactivationKeyHash(dk);
        LicenseTerms terms;
        try { terms = LicenseTerms.Read(licenseText); }
        catch (LicenseException ex)
        {
            DropPendingActivation(dkh);
            return ActivationResult.Fail(ActivationFailure.File, ex.Message);
        }
        var result = Store.Install(licenseText, new InstallOptions
        {
            LiftTombstone = true,
            DeactivationKey = dk,
            Label = label ?? "",
            Shared = reused,
            Retire = retire is null ? null : (retire.ActivationId, retire.LicenseNumber),
            AlsoUpdateState = s => { if (s.PendingActivation?.Dkh == dkh) s.PendingActivation = null; },
        });
        if (!result.Ok)
        {
            if (result.Refusal != null) DropPendingActivation(dkh);
            return ActivationResult.Fail(result.Refusal != null ? ActivationFailure.File : ActivationFailure.Local, result.Message ?? FileLock.BusyMessage);
        }
        if (!result.Installed && terms.ActivationId is { } id)
        {
            // a newer file of this activation is already installed: keep the key, label and shared with it
            Store.LiftTombstone(id, terms.Id);
            Store.UpdateState(s =>
            {
                s.DeactivationKeys[id] = Convert.ToBase64String(dk);
                var entry = s.Activation(id);
                if (label != null) entry.Label = ClientDocuments.CleanLabel(label);
                entry.Shared = reused;
                if (s.PendingActivation?.Dkh == dkh) s.PendingActivation = null;
                s.LastStop = null;
                return true;
            });
        }
        return new ActivationResult(true, null, ActivationFailure.None, null, result.Path, terms.ActivationId, reused, retire?.ActivationId, null);
    }

    private void DropPendingActivation(string dkh) => Store.UpdateState(s =>
    {
        if (s.PendingActivation?.Dkh != dkh) return false;
        s.PendingActivation = null;
        return true;
    });

    // ---- deactivation (spec §8.9 "Deactivation") ----------------------------------------------------------------------

    /// <summary>
    /// Deactivates this computer's license <paramref name="licenseNumber"/> (null: the one license it holds): the outbox
    /// document, the tombstone and lastStop, and the deleted file come first (<see cref="RequestFiles.PrepareDeactivation"/>),
    /// then the document is posted with a 30 s timeout. Done on a JSON 200 or a JSON 404 ACTIVATION_NOT_FOUND; final on a
    /// JSON 400, 401 or 403 with a §6.5 code (the document stays to upload in the portal); otherwise it stays pending and is
    /// sent again on the backoff. Refused means nothing was deactivated and nothing is left to send. A deactivation whose
    /// own steps here couldn't be finished is pending and isn't posted: it is posted only once this computer no longer
    /// holds the license (<see cref="LicenseStore.ReadyToSend"/>); until then it is <see cref="DeactivationResult.Unfinished"/>,
    /// the CLI's sentence names no outbox file, and <see cref="DeactivationResult.Why"/> holds the save or lock error.
    /// <paramref name="afterStep"/> is a test's crash point (1–3 the local steps, 4 the answer before it is recorded).
    /// </summary>
    public async Task<DeactivationResult> DeactivateAsync(string? licenseNumber, CancellationToken cancel = default, Action<int>? afterStep = null)
    {
        var prepared = Files.PrepareDeactivation(licenseNumber, afterStep);
        if (!prepared.Ok) return new DeactivationResult(DeactivationOutcome.Refused, prepared.Message, prepared.Message, null, null, null, null);
        if (prepared.Earlier)
        {
            if (prepared.Entry is { Final: true } refused) return FinalResult(prepared, refused);
            if (prepared.Entry is null) return Result(DeactivationOutcome.Done, prepared, LicensingTexts.Deactivated, null);
        }
        if (Options.Endpoints.Off)
            return prepared.Unfinished ? NotFinished(prepared, prepared.Message) : Result(DeactivationOutcome.Pending, prepared, LicensingTexts.NotToldYet(AppName), null);
        // this computer's own steps first: the entry as the state holds it now, finished here when it isn't yet
        var ready = Store.ReadyToSend(prepared.ActivationId!);
        if (prepared.Unfinished && (!ready.Ok || ready.Entry is null)) return NotFinished(prepared, ready.Ok ? prepared.Message : ready.Message);
        if (!ready.Ok) return Result(DeactivationOutcome.Pending, prepared, LicensingTexts.NotToldYet(AppName), null);
        if (ready.Entry is null) return Result(DeactivationOutcome.Done, prepared, LicensingTexts.Deactivated, null);   // another process settled it
        if (ready.Entry.Final) return FinalResult(prepared, ready.Entry);
        DeactivationSend send;
        try { send = await SendDeactivationAsync(ready.Entry.Document, interactive: true, cancel).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // cancelled once this computer is deactivated: the deactivation stays queued and is sent later
            return Result(DeactivationOutcome.Pending, prepared, LicensingTexts.NotToldYet(AppName), null);
        }
        afterStep?.Invoke(4);
        Store.SettleDeactivation(ready.Entry.ActivationId, send.Settlement, send.Record, ready.Entry.Document);
        return send.Settlement switch
        {
            LicenseStore.Settlement.Done => Result(DeactivationOutcome.Done, prepared, LicensingTexts.Deactivated, null),
            LicenseStore.Settlement.Final => Result(DeactivationOutcome.Final, prepared, send.FinalText!, null),
            _ => Result(DeactivationOutcome.Pending, prepared, LicensingTexts.NotToldYet(AppName), send.Failure),
        };
    }

    private static DeactivationResult FinalResult(PreparedDeactivation prepared, PendingDeactivation refused) =>
        Result(DeactivationOutcome.Final, prepared, refused.LastError?.Contains("DEACTIVATION_KEY_INVALID", StringComparison.Ordinal) == true
            ? LicensingTexts.DeactivationKeyInvalid : LicensingTexts.DeactivationRefused, null);

    private static DeactivationResult Result(DeactivationOutcome outcome, PreparedDeactivation p, string message, LicensingFailure? failure) =>
        new(outcome, message, outcome == DeactivationOutcome.Pending && p.OutboxPath != null ? LicensingTexts.SavedForSending(p.OutboxPath) : message,
            p.OutboxPath, p.ActivationId, p.LicenseNumber, failure);

    // queued here, but this computer's own steps couldn't be finished (spec §8.9 step 2): FS Studio and the SDK say it as for
    // any deactivation Film Sense hasn't got (their deactivation file finishes those steps first, or saves nothing, step 5);
    // the CLI and fs_license_deactivate say that the next start finishes it, never naming the outbox file; why is kept apart,
    // for the CLI to print on its own line on stderr (fs_last_message holds the sentence alone)
    private DeactivationResult NotFinished(PreparedDeactivation p, string? why) =>
        new(DeactivationOutcome.Pending, LicensingTexts.NotToldYet(AppName), LicensingTexts.NotFinished,
            p.OutboxPath, p.ActivationId, p.LicenseNumber, null, Unfinished: true, Why: why ?? FileLock.BusyMessage);

    /// <summary>
    /// Sends every pending deactivation that hasn't had a final answer (spec §8.9 step 8; activation sends them first),
    /// and records each outcome. Stops at the first one the server didn't answer at all (the rest would fare the same).
    /// Each is read again from the state right before it is sent (<see cref="LicenseStore.ReadyToSend"/>), and the
    /// document posted is the one the state holds then: an entry another process settled meanwhile, or that a tombstone
    /// lift dropped (the activation is back in use), is never sent, and one a lift made stale never shows (the store leaves
    /// it out). One whose own steps here didn't finish (a deactivation that stopped after its first step) is finished
    /// first, so nothing is posted while this computer still holds its license; when that can't be done, it waits, pending.
    /// Never throws for network or file problems.
    /// </summary>
    public async Task<PendingSendResult> SendPendingDeactivationsAsync(bool interactive, CancellationToken cancel = default)
    {
        if (Options.Endpoints.Off || Store.Machine().M1 is not { } m1) return PendingSendResult.None;
        var entries = Store.ReadState(m1).PendingDeactivations.Where(d => !d.Final).ToList();
        int done = 0, final = 0, pending = 0, gone = 0;
        LicensingFailure? first = null;
        bool unanswered = false;
        foreach (var listed in entries)
        {
            var ready = Store.ReadyToSend(listed.ActivationId);
            if (!ready.Ok)
            {
                // its own steps here couldn't be finished (or the files are busy): it waits, unsent, and that local reason
                // is its failure (an activation behind it stops with it; nothing went to the network)
                pending++;
                first ??= new LicensingFailure(FailureKind.ServerMessage, ready.Message ?? FileLock.BusyMessage, "not ready", null);
                continue;
            }
            if (ready.Entry is not { Final: false } entry)
            {
                gone++;
                continue;
            }
            var send = await SendDeactivationAsync(entry.Document, interactive, cancel).ConfigureAwait(false);
            Store.SettleDeactivation(entry.ActivationId, send.Settlement, send.Record, entry.Document);
            switch (send.Settlement)
            {
                case LicenseStore.Settlement.Done: done++; break;
                case LicenseStore.Settlement.Final: final++; break;
                default:
                    pending++;
                    first ??= send.Failure;
                    break;
            }
            if (send.Settlement == LicenseStore.Settlement.Retry && !send.Answered)
            {
                unanswered = true;
                pending += entries.Count - (done + final + pending + gone);
                break;
            }
        }
        return new PendingSendResult(done, final, pending, first, unanswered);
    }

    /// <summary>One post of a Deactivation-1 (spec §8.9 step 4), classified: done on a JSON 200 or a JSON 404 with
    /// ACTIVATION_NOT_FOUND; final on a JSON 400, 401 or 403 carrying a §6.5 code (a 401 DEACTIVATION_KEY_INVALID sends the
    /// user to their license manager); anything else (not JSON, an unknown code, a 3xx, a 407, a 5xx, no answer) is retried.
    /// A JSON 4xx that is retried was answered by the license server, so its failure is the server's message (else
    /// SERVER_ERROR's text), never a network text.</summary>
    public async Task<DeactivationSend> SendDeactivationAsync(string document, bool interactive, CancellationToken cancel = default)
    {
        var reply = await PostAsync("deactivate", document, interactive, cancel).ConfigureAwait(false);
        if (reply.Failure is { } failure) return new DeactivationSend(LicenseStore.Settlement.Retry, null, failure, null, reply.Status != null);
        int status = reply.Status!.Value;
        string? code = reply.Code;
        if (status == 200 || (status == 404 && code == "ACTIVATION_NOT_FOUND")) return new DeactivationSend(LicenseStore.Settlement.Done, code, null, null, true);
        if (status is 400 or 401 or 403 && code != null)
            return new DeactivationSend(LicenseStore.Settlement.Final, code, null,
                code == "DEACTIVATION_KEY_INVALID" ? LicensingTexts.DeactivationKeyInvalid : LicensingTexts.DeactivationRefused, true);
        var retry = status == 429 && reply.ServerMessage is { } m
            ? new LicensingFailure(FailureKind.ServerMessage, m, $"HTTP {status} {code ?? ""}".TrimEnd(), reply.HostName)
            : status is >= 400 and < 500
                ? new LicensingFailure(FailureKind.ServerMessage, reply.ServerMessage ?? LicensingCodes.Messages["SERVER_ERROR"],
                                       $"HTTP {status} {reply.RawCode ?? "without a code"}", reply.HostName)
                : Unexpected(reply, $"HTTP {status} {code ?? "without a code"}");
        return new DeactivationSend(LicenseStore.Settlement.Retry, code, retry, null, true);
    }

    // ---- the HTTP layer -----------------------------------------------------------------------------------------------

    /// <summary>
    /// POSTs <paramref name="body"/> (a §3.5 document) to <paramref name="route"/> on the main host, and on the backup host
    /// only after a connection-level failure (DNS, TCP or TLS) on the main host, never after an HTTP answer; the whole
    /// call has the 30 s (interactive) or 10 s (background) timeout, on <see cref="LicensingClientOptions.Clock"/>. When
    /// both hosts fail, the main host's failure is reported. Throws only when <paramref name="cancel"/> is cancelled.
    /// </summary>
    public async Task<ServerReply> PostAsync(string route, string body, bool interactive, CancellationToken cancel = default)
    {
        var hosts = Options.Endpoints.Hosts;
        if (hosts.Count == 0) throw new InvalidOperationException("Network calls are off: " + Options.Endpoints.OffReason);
        byte[] bytes = ClientDocuments.Utf8(body);
        using var timeout = new CancellationTokenSource(interactive ? InteractiveTimeout : BackgroundTimeout, Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, timeout.Token);
        ServerReply? first = null;
        foreach (var host in hosts)
        {
            var reply = await SendOnceAsync(host, route, bytes, linked.Token, timeout.Token, cancel).ConfigureAwait(false);
            if (first is null)
            {
                if (!reply.ConnectionLevel) return reply;
                first = reply;
                if (linked.IsCancellationRequested) break;
                continue;
            }
            return reply.Status != null ? reply : first;
        }
        return first!;
    }

    private async Task<ServerReply> SendOnceAsync(Uri host, string route, byte[] body, CancellationToken token, CancellationToken timeoutToken, CancellationToken cancel)
    {
        if (BlockCompiledHostsForTesting && LicensingEndpoints.IsCompiledHost(host))
            throw new InvalidOperationException($"A test tried to reach {host.Host}; tests use their in-process stub only.");
        string name = LicensingTexts.HostName(host);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host, route));
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content = content;
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            byte[]? answer = await ReadCappedAsync(response.Content, token).ConfigureAwait(false);
            return Classify(host, status, answer is null ? null : StrictJson.TryParseObject(answer));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested)
        {
            return new ServerReply(host, null, null, new LicensingFailure(FailureKind.CantReach, LicensingTexts.CantReach(name), "timeout", name), false, true);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            // the handler's ConnectTimeout: no connection was made, a connection-level failure
            return new ServerReply(host, null, null, new LicensingFailure(FailureKind.CantReach, LicensingTexts.CantReach(name), "connect timeout", name), true, false);
        }
        catch (HttpRequestException ex) { return FromException(host, ex); }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or ObjectDisposedException)
        {
            return new ServerReply(host, null, null, new LicensingFailure(FailureKind.CantReach, LicensingTexts.CantReach(name), ex.GetType().Name, name), false, true);
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength is > MaxAnswerBytes) return null;
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            int n = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (n == 0) break;
            if (buffer.Length + n > MaxAnswerBytes) return null;
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    // the failures that are the same for every route: a 3xx, a 407, a 5xx, a body that isn't JSON, a 429 without a message
    private static ServerReply Classify(Uri host, int status, JObject? json)
    {
        string name = LicensingTexts.HostName(host);
        string what = $"HTTP {status.ToString(CultureInfo.InvariantCulture)}";
        LicensingFailure? failure = status switch
        {
            >= 300 and < 400 => new(FailureKind.Blocked, LicensingTexts.Blocked(name), what, name),
            407 => new(FailureKind.ProxySignIn, LicensingTexts.ProxySignIn(name), what, name),
            >= 500 => new(FailureKind.Busy, LicensingTexts.Busy, what, name),
            _ when json is null => new(FailureKind.Blocked, LicensingTexts.Blocked(name), what + " (not JSON)", name),
            429 when json["error"] is not JValue { Type: JTokenType.String } => new(FailureKind.Busy, LicensingTexts.Busy, what, name),
            _ => null,
        };
        return new ServerReply(host, status, json, failure, false, false);
    }

    private ServerReply FromException(Uri host, HttpRequestException ex)
    {
        string name = LicensingTexts.HostName(host);
        var error = ex.HttpRequestError;
        string what = $"{ex.GetType().Name} ({error})";
        if (ex.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            return new ServerReply(host, null, null, new LicensingFailure(FailureKind.ProxySignIn, LicensingTexts.ProxySignIn(name), what, name), false, false);
        if (error == HttpRequestError.ProxyTunnelError)
            return new ServerReply(host, null, null, new LicensingFailure(FailureKind.Blocked, LicensingTexts.Blocked(name), what, name), false, false);
        if (error is HttpRequestError.SecureConnectionError || Inner<AuthenticationException>(ex) != null)
        {
            bool onlyTime = _tls.TryGetValue(host.Host, out var seen) && seen.OnlyTime && Environment.TickCount64 - seen.At < 60_000;
            var failure = onlyTime
                ? new LicensingFailure(FailureKind.DateWrong, LicensingTexts.DateWrong, what, name)
                : new LicensingFailure(FailureKind.Blocked, LicensingTexts.Blocked(name), what, name);
            return new ServerReply(host, null, null, failure, true, false);
        }
        // DNS, or no TCP connection: connection-level. A connection reset once the request is on its way (an inner
        // SocketException with any other error) is not: the request may have reached the server
        bool dns = Inner<SocketException>(ex)?.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData;
        if (error is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError || dns)
            return new ServerReply(host, null, null, new LicensingFailure(FailureKind.CantReach, LicensingTexts.CantReach(name), what, name), true, false);
        if (error is HttpRequestError.InvalidResponse or HttpRequestError.HttpProtocolError)
            return new ServerReply(host, null, null, new LicensingFailure(FailureKind.Blocked, LicensingTexts.Blocked(name), what, name), false, true);
        // the connection ended before an answer (or something else after the request went out)
        return new ServerReply(host, null, null, new LicensingFailure(FailureKind.CantReach, LicensingTexts.CantReach(name), what, name), false, true);
    }

    private static T? Inner<T>(Exception ex) where T : Exception
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
            if (e is T t) return t;
        return null;
    }

    // the system's decision, unchanged; only the reason of a failure is kept (a chain that fails only on its dates)
    private bool ValidateCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        try
        {
            if (sender is SslStream { TargetHostName: { Length: > 0 } target })
                _tls[target] = (TlsDiagnosis.OnlyTimeInvalid(errors, chain?.ChainStatus), Environment.TickCount64);
        }
        catch (Exception) { /* diagnosis only */ }
        return false;
    }

    // a version as one User-Agent token: letters, digits and . - + _
    private static string Token(string version)
    {
        var sb = new StringBuilder();
        foreach (char c in version ?? "")
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or '_') sb.Append(c);
        return sb.Length == 0 ? "0" : sb.ToString();
    }
}
