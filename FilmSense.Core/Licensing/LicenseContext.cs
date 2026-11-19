namespace FilmSense.Licensing;

/// <summary>Why the client tombstoned an activation (licensing spec §8.6). The tombstone refuses the activation's files
/// with this reason's message (§8.3 step 3).</summary>
internal enum TombstoneReason
{
    /// <summary>Deactivated on this computer.</summary>
    Deactivated,
    /// <summary>A "removed" stop applied after its notice (§3.6a): this computer is no longer on the license.</summary>
    Removed,
    /// <summary>A "revoked" stop applied after its notice: Film Sense ended the license.</summary>
    Revoked,
}

/// <summary>A stop's mark on an activation (licensing spec §3.6a, §8.6): the file is kept and keeps checking in, but it is
/// refused while marked (§8.3 step 4); a later "active" answer clears the mark.</summary>
internal enum LicenseMark
{
    None,
    /// <summary>A "suspended" stop: the license is turned off.</summary>
    Suspended,
    /// <summary>An "expired" stop: the license's term has ended, by the server's clock.</summary>
    Expired,
}

/// <summary>A clock that always reads the same instant (tests and fixtures).</summary>
internal sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow.ToUniversalTime();
}

/// <summary>
/// Everything a license is checked against besides its own terms (licensing spec §8.3): the clock, this computer's ids
/// and operating system, and the local tombstones and marks. Every input can be set, so tests and fixtures run the same
/// checks as the product. Times are UTC throughout; nothing reads the local time zone.
/// </summary>
internal sealed class LicenseContext
{
    /// <summary>The clock (UTC). Only timed files read it.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>This computer's m1, from the operating system (or the id saved from it); null when unknown, which refuses
    /// every v2 file ("couldn't be read").</summary>
    public string? M1 { get; init; }

    /// <summary>This computer's h1 (Windows hardware id); null when unknown.</summary>
    public string? H1 { get; init; }

    /// <summary>The id the v1 SDK used here (the host-name id on Linux): accepted for v1 files only.</summary>
    public string? LegacyId { get; init; }

    /// <summary>Whether this computer runs macOS, which picks the other-computer message: a Mac keeps its m1 when its
    /// operating system is reinstalled. The running system unless set.</summary>
    public bool IsMacOS { get; init; } = OperatingSystem.IsMacOS();

    /// <summary>The tombstones on this computer: activation id → why it was tombstoned. Ids match exactly
    /// (case-sensitive), so give the dictionary the default ordinal comparer.</summary>
    public IReadOnlyDictionary<string, TombstoneReason> Tombstones { get; init; } = new Dictionary<string, TombstoneReason>(StringComparer.Ordinal);

    /// <summary>The marks on this computer: activation id → mark. Ids match exactly, like <see cref="Tombstones"/>.</summary>
    public IReadOnlyDictionary<string, LicenseMark> Marks { get; init; } = new Dictionary<string, LicenseMark>(StringComparer.Ordinal);

    /// <summary>Why the activation of <paramref name="terms"/> was tombstoned here; null when it wasn't, and always for a
    /// v1 file, which has no activation.</summary>
    public TombstoneReason? TombstoneOf(LicenseTerms terms) =>
        terms.ActivationId is { } id && Tombstones.TryGetValue(id, out var reason) ? reason : null;

    /// <summary>The mark on the activation of <paramref name="terms"/>; <see cref="LicenseMark.None"/> when there is none,
    /// and always for a v1 file.</summary>
    public LicenseMark MarkOf(LicenseTerms terms) =>
        terms.ActivationId is { } id && Marks.TryGetValue(id, out var mark) ? mark : LicenseMark.None;

    /// <summary>This computer as it is now: the system clock, m1 from the operating system and the v1 legacy id (from one
    /// read, so they agree; either may be null, and nothing here throws), no local state. (h1, the saved id, tombstones
    /// and marks come with the license store.)</summary>
    public static LicenseContext ForThisComputer(TimeProvider? clock = null)
    {
        var ids = MachineIdentity.Snapshot;
        return new()
        {
            Clock = clock ?? TimeProvider.System,
            M1 = ids.OperatingSystemId,
            LegacyId = ids.LegacyId,
        };
    }
}
