using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>The statuses of a FilmSense-CheckIn-1 answer (licensing spec §3.6). Any other comes from a newer server and
/// is ignored.</summary>
internal static class CheckInStatus
{
    public const string Active = "active", Suspended = "suspended", Expired = "expired", Removed = "removed", Revoked = "revoked";

    /// <summary>The five statuses, in the website's order (CHECKIN_STATUSES).</summary>
    public static readonly IReadOnlyList<string> All = [Active, Suspended, Expired, Removed, Revoked];

    public static bool IsKnown(string? status) => status != null && All.Contains(status);

    /// <summary>A stop: suspended, expired, removed or revoked (spec §3.6a).</summary>
    public static bool IsStop(string? status) => status is Suspended or Expired or Removed or Revoked;

    /// <summary>The mark a suspended or expired stop leaves; <see cref="LicenseMark.None"/> for the other statuses.</summary>
    public static LicenseMark MarkOf(string status) => status switch
    {
        Suspended => LicenseMark.Suspended,
        Expired => LicenseMark.Expired,
        _ => LicenseMark.None,
    };

    public static string? NameOf(LicenseMark mark) => mark switch
    {
        LicenseMark.Suspended => Suspended,
        LicenseMark.Expired => Expired,
        _ => null,
    };
}

/// <summary>A running notice on one activation (licensing spec §3.6a): the stop status the server last named, when this
/// computer first got a stop answer (its own clock) and that answer's serverTime. A later stop answer at least
/// <see cref="Length"/> after <see cref="SinceUtc"/> applies the stop.</summary>
internal sealed record LicenseNotice(string Status, DateTimeOffset SinceUtc, DateTimeOffset ServerTime)
{
    /// <summary>The notice: 72 hours, compiled in (the server's NOTICE_HOURS is the same number).</summary>
    public static readonly TimeSpan Length = TimeSpan.FromHours(72);

    /// <summary><see cref="SinceUtc"/> + 72 h: the date the notice texts name (never past 9999-12-31T23:59:59Z).</summary>
    public DateTimeOffset StopsAfterUtc => LicenseState.AddSaturating(SinceUtc, Length);

    /// <summary>Whether a stop answer at <paramref name="localNow"/> applies its stop (72 h or more after the notice
    /// began, by this computer's clock; a clock set back before the notice began delays it).</summary>
    public bool IsDue(DateTimeOffset localNow) => localNow - SinceUtc >= Length;
}

/// <summary>One activation's entry in the state (spec §8.6 <c>activations</c>).</summary>
internal sealed class ActivationState
{
    /// <summary>The computer name sent at activation, or carried by the request file (for the License page).</summary>
    public string Label { get; set; } = "";
    /// <summary>Set when Activate-1 answered reused: true (a shared PC, spec §8.9).</summary>
    public bool Shared { get; set; }
    /// <summary>The serverTime of the last answer applied: an answer not later than it, but less than an hour earlier, is
    /// ignored (spec §3.6 rule 4; one an hour or more earlier replaces it). A lift or a new file for the activation clears
    /// it.</summary>
    public DateTimeOffset? LastAnswerServerTime { get; set; }
    public LicenseNotice? Notice { get; set; }
    /// <summary>The mark a suspended or expired stop left; <see cref="LicenseMark.None"/> when there is none.</summary>
    public LicenseMark Mark { get; set; }
    /// <summary>Members a newer version wrote, kept as they are.</summary>
    internal JObject Unknown { get; } = new();
}

/// <summary>A request file this computer wrote and whose license file hasn't been imported yet (spec §8.9).</summary>
internal sealed record PendingRequest(string Dkh, string Dk, DateTimeOffset Created, string Label, string? RetireActivationId);

/// <summary>The activation with a license key in flight (spec §8.9): a retry reuses its key and its retire.</summary>
internal sealed record PendingActivation(string Dkh, string Dk, DateTimeOffset Created, string? RetireActivationId);

/// <summary>A deactivation in the outbox (spec §8.9): its Deactivation-1 text, sent until Film Sense has it.
/// <see cref="Final"/> is set when the server refused it with a final answer (a JSON 400, 401 or 403 carrying a §6.5
/// code): it is no longer sent, and the entry and its outbox document stay so the customer can upload the file in the
/// customer portal (step 11; the spec's member list has no such flag, so a final answer would otherwise be retried after
/// every restart, or forgotten). <see cref="CreatedUtc"/> is when this computer deactivated (its clock, but at least 1 s
/// after any earlier lift of the activation, like its tombstone's created time), so an entry that a later tombstone lift
/// made stale is told apart from a new deactivation; null in an entry written before it was recorded.</summary>
internal sealed record PendingDeactivation(string ActivationId, string LicenseNumber, string Document, int Attempts, string? LastError, bool Final = false,
                                           DateTimeOffset? CreatedUtc = null);

/// <summary>This computer's check record (spec §8.6, §8.8), shared by this user's processes on this computer.</summary>
internal sealed record CheckRecord(DateTimeOffset? LastAttemptUtc, DateTimeOffset? LastSuccessUtc, string? Host, string? Error)
{
    public static readonly CheckRecord None = new(null, null, null, null);
}

/// <summary>m1 with the host name and h1 of the computer it was read on (spec §8.4): used when a later read fails, only on
/// a computer with the same host name (and h1 on Windows).</summary>
internal sealed record SavedMachineId(string M1, string Host, string? H1);

/// <summary>local now − serverTime at an applied answer, in seconds, and when it was measured (local clock).</summary>
internal sealed record ClockSkew(long Seconds, DateTimeOffset MeasuredUtc);

/// <summary>How a license last left this computer (spec §8.6): deactivated here, or a removed or revoked stop.</summary>
internal sealed record LastStop(string Status, string LicenseNumber, DateTimeOffset AtUtc);

/// <summary>
/// One computer's license state, FilmSense-LicenseState-1 (licensing spec §8.6): unsigned, in state/{m1}/state.json with
/// owner-only permissions, written only under the writer lock (<see cref="FileLock"/>).
/// <para>Read leniently: a member of the wrong type, or a number out of range, reads as absent, and members this version
/// doesn't know (a newer version's) are kept and written back as they were. A JSON object whose fmt names a later
/// version ("FilmSense-LicenseState-2" and up) was written by a newer version of Film Sense: <see cref="Parse"/> throws
/// <see cref="NewerFormatException"/>, and the store leaves the file as it is and writes nothing. Any other file that
/// isn't a JSON object with fmt "FilmSense-LicenseState-1" is damaged: <see cref="Parse"/> throws
/// <see cref="FormatException"/>, and the store renames it and continues from its .bak copy or an empty state
/// (§8.6).</para>
/// Instants are "yyyy-MM-ddTHH:mm:ssZ" (UTC, whole seconds, invariant culture).
/// </summary>
internal sealed class LicenseState
{
    /// <summary>At most this many pending request files are remembered, the newest (spec §8.9).</summary>
    public const int MaxPendingRequests = 20;

    /// <summary>Why this process leaves the state alone: its file names a later format (spec §3.1, the freeze rule).</summary>
    public const string NewerStateMessage = "This license state was written by a newer version of Film Sense.";

    /// <summary>Whether <paramref name="fmt"/> names a later version of the format <paramref name="current"/>: the same
    /// name with a higher number after its last "-" ("FilmSense-LicenseState-1": "FilmSense-LicenseState-2" and
    /// up).</summary>
    public static bool IsNewerFormat(string? fmt, string current)
    {
        int dash = current.LastIndexOf('-');
        if (fmt is null || dash < 0 || !fmt.AsSpan().StartsWith(current.AsSpan(0, dash + 1), StringComparison.Ordinal)) return false;
        var number = fmt.AsSpan(dash + 1);
        if (number.Length is 0 or > 9 || number[0] == '0' || number.ContainsAnyExceptInRange('0', '9')) return false;
        return int.Parse(number, NumberStyles.None, CultureInfo.InvariantCulture) > int.Parse(current.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture);
    }

    /// <summary>activationId → deactivation key (base64 of 32 bytes).</summary>
    public Dictionary<string, string> DeactivationKeys { get; } = new(StringComparer.Ordinal);
    public List<PendingRequest> PendingRequests { get; } = [];
    public PendingActivation? PendingActivation { get; set; }
    public List<PendingDeactivation> PendingDeactivations { get; } = [];
    public CheckRecord Check { get; set; } = CheckRecord.None;
    public SavedMachineId? SavedMachineId { get; set; }
    public ClockSkew? ClockSkew { get; set; }
    /// <summary>The last start that found a valid license (spec §8.12c).</summary>
    public DateTimeOffset? LastLicensedUtc { get; set; }
    public LastStop? LastStop { get; set; }
    /// <summary>activationId → its entry.</summary>
    public Dictionary<string, ActivationState> Activations { get; } = new(StringComparer.Ordinal);
    /// <summary>Top-level members a newer version wrote, kept as they are.</summary>
    internal JObject Unknown { get; } = new();

    private static readonly string[] KnownMembers =
    [
        "fmt", "deactivationKeys", "pendingRequests", "pendingActivation", "pendingDeactivations", "check", "savedMachineId",
        "clockSkew", "lastLicensedUtc", "lastStop", "activations",
    ];
    private static readonly string[] KnownActivationMembers = ["label", "shared", "lastAnswerServerTime", "notice", "mark"];

    /// <summary>The entry of <paramref name="activationId"/>, added when missing.</summary>
    public ActivationState Activation(string activationId)
    {
        if (!Activations.TryGetValue(activationId, out var entry)) Activations[activationId] = entry = new ActivationState();
        return entry;
    }

    /// <summary>The marks of this computer's activations (activation id → mark), for the validator's context.</summary>
    public Dictionary<string, LicenseMark> Marks() =>
        Activations.Where(a => a.Value.Mark != LicenseMark.None).ToDictionary(a => a.Key, a => a.Value.Mark, StringComparer.Ordinal);

    // ---- reading ------------------------------------------------------------------------------------------------------

    /// <summary>Reads a state file's text; throws <see cref="NewerFormatException"/> when a newer version wrote it (a JSON
    /// object whose fmt names a later format), and <see cref="FormatException"/> when it is damaged (not a JSON object
    /// with fmt "FilmSense-LicenseState-1").</summary>
    public static LicenseState Parse(string text)
    {
        var o = StrictJson.TryParseObject(text) ?? throw new FormatException("The license state is not a JSON object.");
        string? fmt = Str(o["fmt"]);
        if (fmt != LicenseFormats.LicenseState1)
            throw IsNewerFormat(fmt, LicenseFormats.LicenseState1) ? new NewerFormatException() : new FormatException("The license state has another format.");
        var state = new LicenseState();
        foreach (var p in o.Properties())
            if (!KnownMembers.Contains(p.Name)) state.Unknown[p.Name] = p.Value.DeepClone();

        if (o["deactivationKeys"] is JObject keys)
            foreach (var p in keys.Properties())
                if (Str(p.Value) is { } dk) state.DeactivationKeys[p.Name] = dk;
        foreach (var r in o["pendingRequests"] as JArray ?? [])
            if (r is JObject req && Str(req["dkh"]) is { } dkh && Str(req["dk"]) is { } dk && Time(req["created"]) is { } created)
                state.PendingRequests.Add(new PendingRequest(dkh, dk, created, Str(req["label"]) ?? "", Str(req["retireActivationId"])));
        if (o["pendingActivation"] is JObject pa && Str(pa["dkh"]) is { } paDkh && Str(pa["dk"]) is { } paDk && Time(pa["created"]) is { } paCreated)
            state.PendingActivation = new PendingActivation(paDkh, paDk, paCreated, Str(pa["retireActivationId"]));
        foreach (var d in o["pendingDeactivations"] as JArray ?? [])
            if (d is JObject pd && Str(pd["activationId"]) is { } id && Str(pd["document"]) is { } document)
                state.PendingDeactivations.Add(new PendingDeactivation(id, Str(pd["licenseNumber"]) ?? "", document,
                    Integer(pd["attempts"]) is { } a ? (int)Math.Clamp(a, 0, int.MaxValue) : 0, Str(pd["lastError"]),
                    pd["final"] is JValue { Type: JTokenType.Boolean, Value: true }, Time(pd["createdUtc"])));
        if (o["check"] is JObject c)
            state.Check = new CheckRecord(Time(c["lastAttemptUtc"]), Time(c["lastSuccessUtc"]), Str(c["host"]), Str(c["error"]));
        if (o["savedMachineId"] is JObject s && Str(s["m1"]) is { } m1 && Str(s["host"]) is { } host)
            state.SavedMachineId = new SavedMachineId(m1, host, Str(s["h1"]));
        if (o["clockSkew"] is JObject k && Integer(k["seconds"]) is { } seconds && Time(k["measuredUtc"]) is { } measured)
            state.ClockSkew = new ClockSkew(seconds, measured);
        state.LastLicensedUtc = Time(o["lastLicensedUtc"]);
        if (o["lastStop"] is JObject ls && Str(ls["status"]) is { } stop && Time(ls["atUtc"]) is { } at)
            state.LastStop = new LastStop(stop, Str(ls["licenseNumber"]) ?? "", at);
        if (o["activations"] is JObject activations)
            foreach (var p in activations.Properties())
                if (p.Value is JObject a) state.Activations[p.Name] = ParseActivation(a);
        return state;
    }

    private static ActivationState ParseActivation(JObject a)
    {
        var entry = new ActivationState
        {
            Label = Str(a["label"]) ?? "",
            Shared = a["shared"] is JValue { Type: JTokenType.Boolean, Value: true },
            LastAnswerServerTime = Time(a["lastAnswerServerTime"]),
        };
        if (a["notice"] is JObject n && Str(n["status"]) is { } status && CheckInStatus.IsStop(status) &&
            Time(n["sinceUtc"]) is { } since && Time(n["serverTime"]) is { } serverTime)
            entry.Notice = new LicenseNotice(status, since, serverTime);
        if (a["mark"] is JObject m && Str(m["status"]) is { } markStatus) entry.Mark = CheckInStatus.MarkOf(markStatus);
        foreach (var p in a.Properties())
            if (!KnownActivationMembers.Contains(p.Name)) entry.Unknown[p.Name] = p.Value.DeepClone();
        return entry;
    }

    // ---- writing ------------------------------------------------------------------------------------------------------

    /// <summary>The file's text: the members of §8.6 in order (then any a newer version wrote), indented, LF line ends.</summary>
    public string ToText()
    {
        var keys = new JObject();
        foreach (var (id, dk) in DeactivationKeys) keys[id] = dk;
        var activations = new JObject();
        foreach (var (id, a) in Activations)
        {
            var entry = new JObject
            {
                ["label"] = a.Label,
                ["shared"] = a.Shared,
                ["lastAnswerServerTime"] = TimeOrNull(a.LastAnswerServerTime),
                ["notice"] = a.Notice is { } n
                    ? new JObject { ["status"] = n.Status, ["sinceUtc"] = TimeText(n.SinceUtc), ["serverTime"] = TimeText(n.ServerTime) }
                    : JValue.CreateNull(),
                ["mark"] = CheckInStatus.NameOf(a.Mark) is { } mark ? new JObject { ["status"] = mark } : JValue.CreateNull(),
            };
            foreach (var p in a.Unknown.Properties()) entry[p.Name] = p.Value.DeepClone();
            activations[id] = entry;
        }
        var o = new JObject
        {
            ["fmt"] = LicenseFormats.LicenseState1,
            ["deactivationKeys"] = keys,
            ["pendingRequests"] = new JArray(PendingRequests.Select(r => new JObject
            {
                ["dkh"] = r.Dkh, ["dk"] = r.Dk, ["created"] = TimeText(r.Created), ["label"] = r.Label,
                ["retireActivationId"] = r.RetireActivationId is { } retire ? retire : JValue.CreateNull(),
            })),
            ["pendingActivation"] = PendingActivation is { } p2
                ? new JObject
                {
                    ["dkh"] = p2.Dkh, ["dk"] = p2.Dk, ["created"] = TimeText(p2.Created),
                    ["retireActivationId"] = p2.RetireActivationId is { } retire ? retire : JValue.CreateNull(),
                }
                : JValue.CreateNull(),
            ["pendingDeactivations"] = new JArray(PendingDeactivations.Select(d => new JObject
            {
                ["activationId"] = d.ActivationId, ["licenseNumber"] = d.LicenseNumber, ["document"] = d.Document,
                ["attempts"] = d.Attempts, ["lastError"] = d.LastError is { } e ? e : JValue.CreateNull(), ["final"] = d.Final,
                ["createdUtc"] = TimeOrNull(d.CreatedUtc),
            })),
            ["check"] = new JObject
            {
                ["lastAttemptUtc"] = TimeOrNull(Check.LastAttemptUtc), ["lastSuccessUtc"] = TimeOrNull(Check.LastSuccessUtc),
                ["host"] = Check.Host is { } host ? host : JValue.CreateNull(),
                ["error"] = Check.Error is { } error ? error : JValue.CreateNull(),
            },
            ["savedMachineId"] = SavedMachineId is { } s
                ? new JObject { ["m1"] = s.M1, ["host"] = s.Host, ["h1"] = s.H1 is { } h1 ? h1 : JValue.CreateNull() }
                : JValue.CreateNull(),
            ["clockSkew"] = ClockSkew is { } k ? new JObject { ["seconds"] = k.Seconds, ["measuredUtc"] = TimeText(k.MeasuredUtc) } : JValue.CreateNull(),
            ["lastLicensedUtc"] = TimeOrNull(LastLicensedUtc),
            ["lastStop"] = LastStop is { } l
                ? new JObject { ["status"] = l.Status, ["licenseNumber"] = l.LicenseNumber, ["atUtc"] = TimeText(l.AtUtc) }
                : JValue.CreateNull(),
            ["activations"] = activations,
        };
        foreach (var p in Unknown.Properties()) o[p.Name] = p.Value.DeepClone();
        return o.ToString(Formatting.Indented).ReplaceLineEndings("\n") + "\n";
    }

    // ---- times --------------------------------------------------------------------------------------------------------

    /// <summary>A licensing instant's text: "yyyy-MM-ddTHH:mm:ssZ", UTC, invariant culture.</summary>
    public static string TimeText(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary><paramref name="t"/> cut to whole seconds (UTC): the precision the state keeps, so a value reads back as
    /// it was written.</summary>
    public static DateTimeOffset WholeSeconds(DateTimeOffset t)
    {
        var utc = t.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    /// <summary><paramref name="t"/> + <paramref name="span"/>, never past <see cref="DateTimeOffset.MaxValue"/> (dates
    /// end at 9999-12-31).</summary>
    public static DateTimeOffset AddSaturating(DateTimeOffset t, TimeSpan span) =>
        DateTimeOffset.MaxValue - t <= span ? DateTimeOffset.MaxValue : t + span;

    private static JToken TimeOrNull(DateTimeOffset? t) => t is { } v ? TimeText(v) : JValue.CreateNull();

    private static string? Str(JToken? t) => t is JValue { Type: JTokenType.String, Value: string s } ? s : null;

    // a JSON integer that fits in 64 bits; null for anything else (Newtonsoft reads a larger one as a BigInteger, which
    // reads as absent here rather than overflowing)
    private static long? Integer(JToken? t) => t is JValue { Type: JTokenType.Integer, Value: long n } ? n : null;

    private static DateTimeOffset? Time(JToken? t) => LicenseTerms.TryParseTime(Str(t), out var time) ? time : null;
}

/// <summary>A state file that is a JSON object whose fmt names a later version of its format: written by a newer version
/// of Film Sense. It isn't damaged: the store leaves it as it is (spec §3.1). A tombstone file in a later format is
/// reported by <see cref="TombstoneEntry.TryParse(string?, out bool)"/> instead.</summary>
internal sealed class NewerFormatException() : FormatException(LicenseState.NewerStateMessage);
