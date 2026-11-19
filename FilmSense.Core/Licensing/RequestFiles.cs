using System.Security.AccessControl;
using System.Security.Principal;
using Newtonsoft.Json.Linq;

namespace FilmSense.Licensing;

/// <summary>The FilmSense-Deactivation-1 in an outbox document or a .fsdeact file (licensing spec §3.5).</summary>
internal static class DeactivationDocument
{
    /// <summary>The activation and key a Deactivation-1's text carries; null when it isn't one (fmt, an activation id of
    /// 1–64 characters, and strict base64 of a 32-byte key).</summary>
    public static DeactivationProof? TryRead(string? text)
    {
        if (text is null || StrictJson.TryParseObject(text) is not { } o) return null;
        if (o["fmt"] is not JValue { Type: JTokenType.String, Value: string fmt } || fmt != LicenseFormats.Deactivation1) return null;
        if (o["activationId"] is not JValue { Type: JTokenType.String, Value: string { Length: >= 1 and <= ClientDocuments.MaxActivationIdChars } id }) return null;
        return StrictBase64.Decode(o["key"]) is { Length: ClientDocuments.DeactivationKeyBytes } key ? new DeactivationProof(id, key) : null;
    }
}

/// <summary>
/// What this computer refuses locally, before any network call (licensing spec §8.4): activating and saving a request
/// file inside a container ("/.dockerenv", "/run/.containerenv", or a cgroup naming docker, kubepods, containerd or lxc),
/// on a Linux computer whose machine id changes at every start (/proc/self/mountinfo shows /etc/machine-id as a mount
/// point or on tmpfs), and without an m1 from the operating system or saved on this computer (a host-name id never
/// activates). Every file it reads can be replaced, so a test can show a container or a fake mountinfo on any system.
/// </summary>
internal sealed class LocalChecks
{
    /// <summary>The checks of this computer.</summary>
    public static readonly LocalChecks ThisComputer = new();

    public Func<bool> IsLinux { get; init; } = OperatingSystem.IsLinux;
    public Func<string, bool> FileExists { get; init; } = path =>
    {
        try { return File.Exists(path); }
        catch (Exception) { return false; }
    };
    /// <summary>A small system file's text (cgroup, mountinfo); null when it can't be read.</summary>
    public Func<string, string?> ReadText { get; init; } = path =>
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception) { return null; }
    };

    /// <summary>The refusal for activating or saving a request file on this computer; null when there is none.</summary>
    public string? Refusal(MachineSnapshot machine)
    {
        if (InContainer()) return LicensingTexts.Container;
        if (MachineIdChangesAtStart()) return LicensingTexts.VolatileMachineId;
        if (machine.M1 is null || machine.Source is not ("os" or "saved")) return LicenseException.MachineIdUnavailable("").Message;
        return null;
    }

    public bool InContainer()
    {
        if (!IsLinux()) return false;
        if (FileExists("/.dockerenv") || FileExists("/run/.containerenv")) return true;
        string[] names = ["docker", "kubepods", "containerd", "lxc"];
        foreach (string path in new[] { "/proc/1/cgroup", "/proc/self/cgroup" })
            if (ReadText(path) is { } text && names.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase))) return true;
        return false;
    }

    public bool MachineIdChangesAtStart() => IsLinux() && ReadText("/proc/self/mountinfo") is { } mountinfo && VolatileMachineId(mountinfo);

    /// <summary>Whether a mountinfo text shows /etc/machine-id as a mount point, or the file system that holds it (the
    /// longest mount point containing it; a later line wins, as a later mount covers an earlier one) as tmpfs.</summary>
    internal static bool VolatileMachineId(string mountinfo)
    {
        const string target = "/etc/machine-id";
        string? point = null, type = null;
        foreach (string raw in mountinfo.Split('\n'))
        {
            string line = raw.Trim();
            int dash = line.IndexOf(" - ", StringComparison.Ordinal);
            if (dash < 0) continue;
            string[] left = line[..dash].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] right = line[(dash + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (left.Length < 5 || right.Length < 1) continue;
            string mount = Unescape(left[4]);
            if (mount == target) return true;
            bool holds = mount == "/" || target.StartsWith(mount.TrimEnd('/') + "/", StringComparison.Ordinal);
            if (holds && (point is null || mount.Length >= point.Length))
            {
                point = mount;
                type = right[0];
            }
        }
        return type == "tmpfs";
    }

    // mountinfo writes a space, tab, newline and backslash in a path as \040, \011, \012 and \134
    private static string Unescape(string s) => s.Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");
}

/// <summary>This computer's own license file stranded by an ID change, with its deactivation key (licensing spec §8.9
/// R10): what Activate-1 and request files carry as retire.</summary>
internal sealed record RetireCandidate(string ActivationId, string LicenseNumber, byte[] Key, DateTimeOffset IssuedAt, string Path)
{
    public DeactivationProof Proof => new(ActivationId, Key);
}

/// <summary>The outcome of <see cref="RequestFiles.WriteRequest"/>.</summary>
internal sealed record RequestFileResult(bool Ok, string? Message, string? Path, string? Dkh, string? RetireActivationId) : StoreResult(Ok, Message);

/// <summary>The outcome of <see cref="RequestFiles.Import"/>. <see cref="MatchedRequest"/> tells whether the file answered
/// a pending request of this computer (its key was moved, its tombstone lifted); <see cref="Note"/> says what else
/// happened, for the log.</summary>
internal sealed record ImportResult(bool Ok, string? Message, bool Installed, string? Path, bool MatchedRequest, string? RetiredActivationId,
                                    LicenseException? Validity, string? Note) : StoreResult(Ok, Message);

/// <summary>An activation deactivated on this computer (spec §8.9 steps 1–3 done), or the refusal, which leaves nothing
/// queued. Its document is in the outbox; <see cref="Entry"/> is its pendingDeactivations entry when it was deactivated
/// earlier. <see cref="Unfinished"/>: saved for sending, but its own steps here couldn't be finished (its tombstone
/// couldn't be written nor the deactivation taken back, or it was queued before and still can't be finished;
/// <see cref="StoreResult.Message"/> says what failed): its license file stays valid until it is finished, at the next
/// start or right before it is sent; it is never sent before, and no deactivation file is saved for it.</summary>
internal sealed record PreparedDeactivation(bool Ok, string? Message, string? ActivationId, string? LicenseNumber, string? Document,
                                            string? OutboxPath, bool Earlier, PendingDeactivation? Entry, bool Unfinished = false) : StoreResult(Ok, Message)
{
    public static PreparedDeactivation Refused(string message) => new(false, message, null, null, null, null, false, null);
}

/// <summary>The outcome of <see cref="RequestFiles.WriteDeactivationFile"/>: the file saved, or why not (the outbox copy
/// stays either way once the computer is deactivated). <see cref="Unfinished"/>: nothing saved because this computer's own
/// steps of the deactivation couldn't be finished (it stays queued, and its outbox file mustn't be uploaded yet).</summary>
internal sealed record DeactivationFileResult(bool Ok, string? Message, string? Path, string? OutboxPath, bool Deactivated, bool Unfinished = false)
    : StoreResult(Ok, Message);

/// <summary>
/// Request files, imports and deactivation files (licensing spec §8.9; v2 called it OfflineExchange), on one license
/// store. Nothing here goes to the network: <see cref="LicensingClient"/> sends.
/// <list type="bullet">
/// <item><see cref="WriteRequest"/>: a FilmSense-LicenseRequest-1 with a new deactivation key, remembered in
/// pendingRequests (the newest 20, never pruned by date), with retire for the newest stranded file that has its key;</item>
/// <item><see cref="Import"/>: a license file from the portal, matched to its pending request by dkh (the key moves to
/// deactivationKeys, the label is kept, the tombstone lifted, and a retired activation of the same license number
/// tombstoned and deleted);</item>
/// <item><see cref="PrepareDeactivation"/>: the deactivation on this computer: the outbox document first, then the
/// tombstone and lastStop, then the license file deleted; <see cref="WriteDeactivationFile"/> also copies the outbox
/// document to a chosen path;</item>
/// <item><see cref="FindRetire"/>: the R10 retire, looked up only in the state folder of the stranded file's m1 and only
/// when that folder was recorded on this computer (the same host name and, on Windows, the same h1; in this computer's own
/// m1 folder, after a motherboard swap, the host name is enough).</item>
/// </list>
/// </summary>
internal sealed class RequestFiles
{
    public RequestFiles(LicenseStore store, LocalChecks? local = null)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Local = local ?? LocalChecks.ThisComputer;
    }

    public LicenseStore Store { get; }
    public LocalChecks Local { get; }

    /// <summary>Why this computer can't be activated or save a request file (spec §8.4, §8.5); null when it can.</summary>
    public string? Refusal(MachineSnapshot? machine = null)
    {
        machine ??= Store.Machine();
        return Local.Refusal(machine) ?? Store.UserRootProblem;
    }

    /// <summary>The newest of this computer's own License-2 files that fail only the machine check (another computer, or
    /// the hardware changed) and whose deactivation key is in the state folder of the file's m1, recorded on this computer
    /// (spec §8.9 R10); null when there is none. A roaming peer's file is never one. With
    /// <paramref name="activationId"/>, only that activation's (a retried activation reuses its saved retire).</summary>
    public RetireCandidate? FindRetire(StoreSnapshot? snapshot = null, string? activationId = null)
    {
        snapshot ??= Store.Snapshot();
        var machine = snapshot.Machine;
        if (machine.M1 is null || machine.Host is null) return null;
        RetireCandidate? best = null;
        foreach (var candidate in snapshot.Candidates)
        {
            if (candidate.Terms is not { IsV1: false, ActivationId: { } id, IssuedAt: { } issued } terms) continue;
            if (activationId != null && id != activationId) continue;
            if (Store.Check(candidate, snapshot)?.Reason is not (LicenseFailure.OtherComputer or LicenseFailure.HardwareChanged)) continue;
            string fileM1 = terms.Machines[0];
            if (!ClientDocuments.IsMachineId(fileM1)) continue;
            var state = Store.ReadState(fileM1);
            if (state.SavedMachineId is not { } saved || saved.M1 != fileM1) continue;
            if (!string.Equals(saved.Host, machine.Host, StringComparison.OrdinalIgnoreCase)) continue;
            bool ownFolder = fileM1 == machine.M1;   // a motherboard swap keeps m1: the host name is enough
            if (!ownFolder && !string.Equals(saved.H1, machine.H1, StringComparison.Ordinal)) continue;
            if (!state.DeactivationKeys.TryGetValue(id, out string? text) || StrictBase64.Decode(text) is not { Length: ClientDocuments.DeactivationKeyBytes } key) continue;
            if (best is null || issued > best.IssuedAt) best = new RetireCandidate(id, terms.Id, key, issued, candidate.Path);
        }
        return best;
    }

    /// <summary>
    /// Saves a request file (spec §8.9): refused locally in a container, on a Linux computer whose ID changes at every
    /// start, and without an OS or saved m1. Makes a new deactivation key, remembers {dkh, dk, created, label,
    /// retireActivationId} in pendingRequests (the newest 20; the oldest dropped first, never by date), then writes the
    /// FilmSense-LicenseRequest-1 (UTF-8 without a BOM) to <paramref name="path"/>.
    /// </summary>
    public RequestFileResult WriteRequest(string path, string? label)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var snapshot = Store.Snapshot();
        if (Refusal(snapshot.Machine) is { } refusal) return new RequestFileResult(false, refusal, null, null, null);
        var machine = snapshot.Machine;
        var retire = FindRetire(snapshot);
        byte[] dk = ClientDocuments.NewDeactivationKey();
        string dkh = ClientDocuments.DeactivationKeyHash(dk);
        string clean = ClientDocuments.CleanLabel(label);
        string document = ClientDocuments.LicenseRequest(new ClientMachine(machine.M1!, machine.H1), ClientDocuments.ThisOs, clean, dkh, retire?.Proof);
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return new RequestFileResult(false, $"Couldn't save to {path}: {AtomicFile.Reason(ex)}.", null, null, null); }

        var now = LicenseState.WholeSeconds(Store.Options.Clock.GetUtcNow());
        var saved = Store.UpdateState(s =>
        {
            s.PendingRequests.Add(new PendingRequest(dkh, Convert.ToBase64String(dk), now, clean, retire?.ActivationId));
            if (s.PendingRequests.Count > LicenseState.MaxPendingRequests) s.PendingRequests.RemoveRange(0, s.PendingRequests.Count - LicenseState.MaxPendingRequests);
            return true;
        });
        if (!saved.Ok) return new RequestFileResult(false, saved.Message, null, null, null);
        try { AtomicFile.Write(full, ClientDocuments.Utf8(document)); }
        catch (Exception ex) when (AtomicFile.IsFileError(ex)) { return new RequestFileResult(false, $"Couldn't save to {path}: {AtomicFile.Reason(ex)}.", null, dkh, retire?.ActivationId); }
        return new RequestFileResult(true, null, full, dkh, retire?.ActivationId);
    }

    /// <summary>
    /// Imports a license file (spec §8.9): it must verify (§8.3 steps 1–2) and be bound to this computer (step 6). When
    /// its dkh matches a pending request, that request's key moves to deactivationKeys under the file's activationId, the
    /// request's label is kept, the activation's tombstone is lifted, and, when the request carried retire and the file's
    /// license number equals the retired file's, the retired activation is tombstoned (deactivated) and its file deleted.
    /// Otherwise the file is accepted without a key (it can then be removed only in the portal). It is installed only when
    /// no installed file of its activation has a later issuedAt; installing clears lastStop. For all users
    /// (<paramref name="machineWide"/>, elevated) the request's key is also copied to the machine-wide key folder.
    /// </summary>
    public ImportResult Import(string pathOrText, bool machineWide = false)
    {
        ArgumentNullException.ThrowIfNull(pathOrText);
        string text;
        if (pathOrText.TrimStart().StartsWith('{')) text = pathOrText;
        else
        {
            byte[]? bytes = AtomicFile.ReadCapped(pathOrText, LicenseStore.MaxLicenseFileBytes, out string? error, out bool tooLarge);
            if (error != null) return new ImportResult(false, error, false, null, false, null, null, null);
            text = (bytes is null || tooLarge ? null : Tombstones.Utf8OrNull(bytes)) ?? "";
        }
        LicenseTerms terms;
        try { terms = LicenseTerms.Read(text); }
        catch (LicenseException ex) { return new ImportResult(false, ex.Message, false, null, false, null, ex, null); }

        var snapshot = Store.Snapshot();
        var state = snapshot.State;
        string? dkh = terms.DeactivationKeyHash is { } hash ? Convert.ToBase64String(hash) : null;
        var request = dkh is null ? null : state.PendingRequests.LastOrDefault(r => r.Dkh == dkh);
        byte[]? dk = request is null ? null : StrictBase64.Decode(request.Dk);
        InstallOptions options;
        string? retired = null;
        string? note = null;
        if (request != null && dk is { Length: ClientDocuments.DeactivationKeyBytes } && terms.ActivationId is { } id)
        {
            (string, string)? retire = null;
            if (request.RetireActivationId is { } retireId && retireId != id)
            {
                var stranded = snapshot.Candidates.Select(c => c.Terms).FirstOrDefault(t => t is { IsV1: false } && t.ActivationId == retireId);
                if (stranded != null && stranded.Id == terms.Id)
                {
                    retire = (retireId, stranded.Id);
                    retired = retireId;
                }
                else if (stranded != null) note = "The request retired a file of another license, so that file was kept.";
            }
            options = new InstallOptions
            {
                MachineWide = machineWide,
                LiftTombstone = true,
                DeactivationKey = dk,
                Label = request.Label,
                Retire = retire,
                AlsoUpdateState = s => s.PendingRequests.RemoveAll(r => r.Dkh == dkh),
            };
        }
        else
        {
            options = new InstallOptions { MachineWide = machineWide };
            note = "This license file answers no request file of this computer; without its deactivation key it can be removed only in the customer portal.";
        }

        var result = Store.Install(text, options);
        if (!result.Ok || !result.Installed)
            return new ImportResult(result.Ok, result.Message, false, null, false, null, result.Refusal ?? result.Validity, note);
        bool matched = options.DeactivationKey != null;
        if (matched && machineWide && terms.ActivationId is { } activationId && WriteMachineKey(activationId, dk!) is { } keyProblem)
            note = keyProblem;
        return new ImportResult(true, null, true, result.Path, matched, retired, result.Validity, note);
    }

    /// <summary>
    /// Deactivates on this computer (spec §8.9 Deactivation steps 1–3; nothing is sent): the installed License-2 file of
    /// <paramref name="licenseNumber"/> that is bound here and not tombstoned (any one when the number is null and this
    /// computer holds one license); its deactivation key from this computer's state or, for a file installed for all
    /// users, the machine-wide key folder. A license deactivated here before gives its same document again (step 6).
    /// </summary>
    public PreparedDeactivation PrepareDeactivation(string? licenseNumber, Action<int>? afterStep = null) => Prepare(licenseNumber, afterStep, again: false);

    private PreparedDeactivation Prepare(string? licenseNumber, Action<int>? afterStep, bool again)
    {
        var snapshot = Store.Snapshot();
        var machine = snapshot.Machine;
        if (machine.M1 is not { } m1) return PreparedDeactivation.Refused(LicenseException.MachineIdUnavailable("").Message);
        if (Store.UserRootProblem is { } problem) return PreparedDeactivation.Refused(problem);
        var context = snapshot.Context;
        var held = snapshot.Candidates
            .Where(c => c.Terms is { IsV1: false, ActivationId: not null } t && LicenseStore.BoundHere(t, context) && context.TombstoneOf(t) == null &&
                        (licenseNumber is null || t.Id == licenseNumber))
            .GroupBy(c => c.Terms!.ActivationId!, StringComparer.Ordinal)
            .ToList();
        if (held.Count == 0)
            return Earlier(licenseNumber, snapshot, m1) ?? PreparedDeactivation.Refused(licenseNumber is null
                ? "No license is activated on this computer."
                : $"The license \"{licenseNumber}\" isn't activated on this computer.");
        if (licenseNumber is null && held.Select(g => g.First().Terms!.Id).Distinct(StringComparer.Ordinal).Count() > 1)
            return PreparedDeactivation.Refused("This computer holds more than one license; name the one to deactivate.");

        var group = held.OrderByDescending(g => g.Max(c => c.Terms!.IssuedAt)).First();
        string activationId = group.Key;
        string number = group.OrderByDescending(c => c.Terms!.IssuedAt).First().Terms!.Id;
        // a deactivation of it already queued here whose own steps didn't finish (it stopped after its first step): that
        // same deactivation again, with this computer's steps finished first, as before it is sent; while they can't be,
        // it is still unfinished (its license file stays valid)
        if (snapshot.State.PendingDeactivations.FirstOrDefault(d => d.ActivationId == activationId) is { } queued)
        {
            var ready = Store.ReadyToSend(activationId);
            if (!ready.Ok) return EarlierEntry(queued, m1) with { Message = ready.Message ?? FileLock.BusyMessage, Unfinished = true };
            if (ready.Entry is { } entry) return EarlierEntry(entry, m1);
            // settled, or dropped by a lift, in another process meanwhile: decided once more from the files as they are now
            return again ? PreparedDeactivation.Refused(FileLock.BusyMessage) : Prepare(licenseNumber, afterStep, again: true);
        }
        bool forAllUsers = group.All(c => c.Location == LicenseLocation.MachineWide);
        byte[]? key = KeyOf(activationId, snapshot.State, forAllUsers || group.Any(c => c.Location == LicenseLocation.MachineWide));
        if (key is null) return PreparedDeactivation.Refused(forAllUsers ? LicensingTexts.MachineWideNoKey : LicensingTexts.RemoveInPortal);
        string document = ClientDocuments.Deactivation(new DeactivationProof(activationId, key));
        var done = Store.DeactivateLocally(activationId, number, document, afterStep);
        if (!done.Ok)
        {
            // the same deactivation still queued in the outbox (an earlier attempt that couldn't be taken back): it stays
            // queued, so this attempt is unfinished too, never refused
            if (Store.OutboxPath(m1, activationId) is { } left && LicenseStore.OutboxHolds(left, document))
                return new PreparedDeactivation(true, done.Message ?? FileLock.BusyMessage, activationId, number, document, left, false, null, Unfinished: true);
            return PreparedDeactivation.Refused(done.Message ?? FileLock.BusyMessage);
        }
        if (done is UnfinishedDeactivation unfinished)
            return new PreparedDeactivation(true, unfinished.Problem, activationId, number, document, unfinished.OutboxPath, false, null, Unfinished: true);
        return new PreparedDeactivation(true, null, activationId, number, document, done.Message, false, null);
    }

    /// <summary>
    /// Saves a deactivation file (spec §8.9 step 5, `offline-deactivate`): deactivates on this computer first when it
    /// hasn't been (<see cref="PrepareDeactivation"/>), then copies the outbox document to <paramref name="path"/>. When
    /// that fails: "Couldn't save to &lt;path&gt;; a copy is kept in &lt;outbox path&gt;." The pending entry stays, so the
    /// deactivation is also sent the next time this computer is online. A deactivation whose own steps here can't be
    /// finished saves no file (uploading it would free the seat while this computer still holds a valid license): the
    /// result is the save error, and the deactivation stays queued.
    /// </summary>
    public DeactivationFileResult WriteDeactivationFile(string? licenseNumber, string path, Action<int>? afterStep = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var prepared = PrepareDeactivation(licenseNumber, afterStep);
        if (!prepared.Ok) return new DeactivationFileResult(false, prepared.Message, null, null, false);
        if (prepared.Unfinished) return new DeactivationFileResult(false, prepared.Message ?? FileLock.BusyMessage, null, prepared.OutboxPath, true, Unfinished: true);
        try
        {
            string full = System.IO.Path.GetFullPath(path);
            AtomicFile.Write(full, ClientDocuments.Utf8(prepared.Document!));
            return new DeactivationFileResult(true, null, full, prepared.OutboxPath, true);
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex))
        {
            return new DeactivationFileResult(false, LicensingTexts.CouldntSave(path, prepared.OutboxPath ?? ""), null, prepared.OutboxPath, true);
        }
    }

    // an activation deactivated here before: its entry's document (rewritten to the outbox when it went missing), or the
    // document rebuilt from its key, which is the same text (spec §8.9 step 6)
    private PreparedDeactivation? Earlier(string? licenseNumber, StoreSnapshot snapshot, string m1)
    {
        var state = snapshot.State;
        var entries = state.PendingDeactivations.Where(d => licenseNumber is null || d.LicenseNumber == licenseNumber).ToList();
        if (entries.Count == 1 || (entries.Count > 1 && licenseNumber != null)) return EarlierEntry(entries[^1], m1);
        if (licenseNumber is null || Store.UserTombstoneDir is not { } dir) return null;
        var tombstone = Tombstones.ReadFolder(dir, renameDamaged: false, [])
            .Where(t => t.LicenseNumber == licenseNumber && t.Reason == TombstoneReason.Deactivated && t.LiftedUtc is null &&
                        snapshot.Tombstones.TryGetValue(t.ActivationId, out var reason) && reason == TombstoneReason.Deactivated)
            .OrderByDescending(t => t.Created)
            .FirstOrDefault(t => state.DeactivationKeys.ContainsKey(t.ActivationId));
        if (tombstone is null || KeyOf(tombstone.ActivationId, state, machineWide: false) is not { } key) return null;
        string document = ClientDocuments.Deactivation(new DeactivationProof(tombstone.ActivationId, key));
        string? path = Store.OutboxPath(m1, tombstone.ActivationId);
        if (path != null && !Store.RestoreOutbox(tombstone.ActivationId, document, listed: false).Ok) path = null;
        return new PreparedDeactivation(true, null, tombstone.ActivationId, licenseNumber, document, path, true, null);
    }

    // a pending deactivation made here before: its document, written to the outbox again when it went missing (under the
    // lock, owner-only, while the state still lists it; when it can't be, the entry still holds the document)
    private PreparedDeactivation EarlierEntry(PendingDeactivation entry, string m1)
    {
        string? outbox = Store.OutboxPath(m1, entry.ActivationId);
        if (outbox != null && !File.Exists(outbox)) Store.RestoreOutbox(entry.ActivationId, entry.Document, listed: true);
        return new PreparedDeactivation(true, null, entry.ActivationId, entry.LicenseNumber, entry.Document, outbox, true, entry);
    }

    // a deactivation key: this computer's state, then, for a file installed for all users, the machine-wide key folder
    private byte[]? KeyOf(string activationId, LicenseState state, bool machineWide)
    {
        if (state.DeactivationKeys.TryGetValue(activationId, out string? text) && StrictBase64.Decode(text) is { Length: ClientDocuments.DeactivationKeyBytes } key)
            return key;
        if (!machineWide || Store.MachineKeysDir is not { } dir) return null;
        byte[]? bytes = AtomicFile.ReadCapped(System.IO.Path.Combine(dir, Tombstones.SafeName(activationId)), 1024, out _, out _);
        return bytes is null ? null : StrictBase64.Decode((Tombstones.Utf8OrNull(bytes) ?? "").Trim()) is { Length: ClientDocuments.DeactivationKeyBytes } machineKey ? machineKey : null;
    }

    // `import --machine-wide` (elevated): the request's key, copied to the machine-wide key folder, which only SYSTEM and
    // Administrators may read (root, 0700). Best effort: null when it worked, else why not (the user's state keeps the key)
    private string? WriteMachineKey(string activationId, byte[] key)
    {
        if (Store.MachineKeysDir is not { } dir || Store.Options.MachineStateDir is not { } parent) return "This computer has no machine-wide key folder.";
        var (status, message) = Store.CheckMachineFolder(parent, create: true);
        if (status != MachineFolderStatus.Ok) return message;
        try
        {
            if (!Directory.Exists(dir)) CreateKeysFolder(dir);
            AtomicFile.Write(System.IO.Path.Combine(dir, Tombstones.SafeName(activationId)), ClientDocuments.Utf8(Convert.ToBase64String(key)), null,
                             UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return null;
        }
        catch (Exception ex) when (AtomicFile.IsFileError(ex) || ex is IdentityNotMappedException or InvalidOperationException)
        {
            return AtomicFile.SaveFailed(ex);
        }
    }

    private static void CreateKeysFolder(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return;
        }
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetOwner(admins);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags both = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dir).Create(security);
    }
}
