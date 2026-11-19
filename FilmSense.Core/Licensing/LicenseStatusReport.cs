using System.Globalization;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>
/// This computer's licensing as `filmsense license status` shows it (licensing spec §8.10) and as fs_license_status_json
/// returns it (§8.11): one builder, so the CLI's --json and the native library's JSON have the same members.
/// <list type="bullet">
/// <item>today's members: status ("valid" or "no valid license found"), id, licensee, product, features, expires (null for
/// 9999-12-31 and for a License-1 file without an end), whiteLabel (of the license in use), thisComputer (this computer's
/// m1, or its host-name id when no m1 is known) and searched (the search locations);</item>
/// <item>v3's: hardwareId (h1), server (the base URL in use; null while network calls are off), licenses[] (every file
/// found: file, id, activationId, expires, valid, reason), pendingDeactivations, lastCheckin (successUtc, attemptUtc,
/// host, error) and notice (status, message, sinceUtc, stopsAfterUtc; null when there is none);</item>
/// <item>marker, the build's FS-LICENSE-KEYS marker (spec §8.2: shown in status output).</item>
/// </list>
/// Days are written yyyy-MM-dd and instants yyyy-MM-ddTHH:mm:ssZ (UTC), in the invariant culture. Reading it never waits
/// on the network.
/// </summary>
internal static class LicenseStatusReport
{
    /// <summary>The notice sentences name the SDK (spec §8.1: "the FS SDK" in place of "FS Studio").</summary>
    public const string App = ComputerNotice.Sdk;

    /// <summary>Everything the report shows, read once.</summary>
    internal sealed record Facts(
        bool Licensed,
        LicenseTerms? InUse,
        LicensingStatus Status,
        LicenseState State,
        string? M1,
        string? ThisComputer,
        IReadOnlyList<string> Searched,
        string? Server,
        string? ChecksOff);

    /// <summary>Reads the facts of <paramref name="process"/>: its decision (the license in use, §8.12b), the live status
    /// (§8.7), this computer's state and the network settings.</summary>
    public static Facts Read(LicensingProcess process)
    {
        var decision = process.Decide();
        var status = process.Entitlements.Status();
        var machine = status.Machine;
        var state = machine.M1 is { } m1 ? process.Store.ReadState(m1) : new LicenseState();
        // a deactivation saved for sending without its entry (spec §8.9 step 2) is listed with the pending ones: the next
        // start finishes it, and it is sent after that
        foreach (var (id, number, _) in process.Store.UnqueuedDeactivations(process.Store.Snapshot()))
            state.PendingDeactivations.Add(new PendingDeactivation(id, number, "", 0, null));
        LicenseTerms? inUse = decision.InUse?.Terms;
        bool licensed = status.Licensed;
        if (decision.InUse is { } candidate && process.Store.Check(candidate, process.Store.Snapshot()) == null) licensed = true;
        // with no license in use (none found yet, or a search within the last minute), the first valid file now
        inUse ??= status.Files.FirstOrDefault(f => f.Valid)?.Terms;
        var endpoints = process.Client.Options.Endpoints;
        return new Facts(licensed, inUse, status, state, machine.M1, machine.M1 ?? machine.LegacyId, process.SearchLocations,
                         endpoints.Server, endpoints.OffReason);
    }

    /// <summary>The report as JSON (the CLI's --json, fs_license_status_json).</summary>
    public static JObject Json(LicensingProcess process) => Json(Read(process), process.Store, TimeZoneInfo.Local);

    /// <summary>The report as JSON; <paramref name="zone"/> dates the notice sentence (the caller's local zone).</summary>
    public static JObject Json(Facts f, LicenseStore store, TimeZoneInfo zone)
    {
        var t = f.InUse;
        var machine = f.Status.Machine;
        return new JObject
        {
            ["status"] = f.Licensed ? "valid" : "no valid license found",
            ["id"] = Str(t?.Id),
            ["licensee"] = Str(t?.Licensee),
            ["product"] = Str(t?.Product),
            ["features"] = new JArray(t?.Features ?? []),
            ["expires"] = Day(t?.Expires),
            ["whiteLabel"] = t is null ? JValue.CreateNull() : t.WhiteLabel,
            ["thisComputer"] = Str(f.ThisComputer),
            ["searched"] = new JArray(f.Searched),
            ["hardwareId"] = Str(machine.H1),
            ["server"] = Str(f.Server),
            ["licenses"] = new JArray(f.Status.Files.Select(file => new JObject
            {
                ["file"] = file.Candidate.Path,
                ["id"] = Str(file.Terms?.Id),
                ["activationId"] = Str(file.Terms?.ActivationId),
                ["expires"] = Day(file.Terms?.Expires),
                ["valid"] = file.Valid,
                ["reason"] = Str(file.Refusal?.Message),
            })),
            ["pendingDeactivations"] = f.M1 is { } m1 ? CheckInReport.PendingDeactivations(f.State, id => store.OutboxPath(m1, id)) : new JArray(),
            ["lastCheckin"] = CheckInReport.LastCheckin(f.State.Check),
            ["notice"] = f.Status.Notice is { } n
                ? new JObject
                {
                    ["status"] = n.Status,
                    ["message"] = n.Message(App, zone),
                    ["sinceUtc"] = LicenseState.TimeText(n.SinceUtc),
                    ["stopsAfterUtc"] = LicenseState.TimeText(n.StopsAfterUtc),
                }
                : JValue.CreateNull(),
            ["marker"] = LicenseTrust.BuildMarker,
        };
    }

    /// <summary>The report as text lines (the CLI without --json): the same facts, the line "Last successful check-in
    /// &lt;time&gt;. Last attempt &lt;time&gt;: &lt;reason&gt;" in <paramref name="zone"/>, the notice sentence during a notice, and
    /// "Checks with Film Sense are turned off on this computer." while they are.</summary>
    public static IReadOnlyList<string> Text(Facts f, LicenseStore store, TimeZoneInfo zone)
    {
        var lines = new List<string>();
        void Row(string name, string? value) => lines.Add($"{name,-14} {value ?? ""}".TrimEnd());
        var t = f.InUse;
        Row("status", f.Licensed ? "valid" : "no valid license found");
        if (t != null)
        {
            Row("id", t.Id);
            Row("licensee", t.Licensee);
            if (t.Product.Length > 0) Row("product", t.Product);
            Row("features", string.Join(", ", t.Features));
            Row("expires", Day(t.Expires) is JValue { Value: string day } ? day : "perpetual");
            Row("whiteLabel", t.WhiteLabel ? "yes" : "no");
        }
        Row("thisComputer", f.ThisComputer ?? "unknown");
        if (f.Status.Machine.H1 is { } h1) Row("hardwareId", h1);
        Row("server", f.Server ?? "none (checks are off)");
        Row("marker", LicenseTrust.BuildMarker);
        if (f.Status.Files.Count > 0)
        {
            lines.Add("licenses:");
            foreach (var file in f.Status.Files)
            {
                string what = file.Terms is { } terms ? terms.Id + (terms.ActivationId is { } id ? $" ({id})" : "") : "(unreadable)";
                lines.Add($"   {what}: {(file.Valid ? "valid" : file.Refusal?.Message)}  {file.Candidate.Path}");
            }
        }
        if (f.State.PendingDeactivations.Count > 0)
        {
            lines.Add("pendingDeactivations:");
            foreach (var d in f.State.PendingDeactivations)
            {
                string file = f.M1 is { } m1 && store.OutboxPath(m1, d.ActivationId) is { } p ? "  " + p : "";
                string how = d.Final ? "refused for good" : d.Attempts == 1 ? "1 attempt" : $"{d.Attempts.ToString(CultureInfo.InvariantCulture)} attempts";
                lines.Add($"   {d.LicenseNumber} ({d.ActivationId}): {how}{(d.LastError is { } e ? ", last: " + e : "")}{file}");
            }
        }
        lines.Add("searched:");
        foreach (string s in f.Searched) lines.Add("   " + s);
        lines.Add(CheckInReport.Line(f.State.Check, zone));
        if (f.Status.Notice is { } n) lines.Add(n.Message(App, zone));
        if (f.ChecksOff is { } off) lines.Add(off);
        return lines;
    }

    private static JToken Str(string? s) => s is null ? JValue.CreateNull() : s;

    /// <summary>A last valid day as yyyy-MM-dd; null for 9999-12-31 (perpetual) and for none.</summary>
    public static JToken Day(DateOnly? day) =>
        day is { } d && d != DateOnly.MaxValue ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : JValue.CreateNull();
}
