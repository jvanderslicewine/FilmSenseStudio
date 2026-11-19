namespace FilmSense.Licensing;

/// <summary>
/// Whether a verified license can be used here (licensing spec §8.3), in a fixed order with one message per failure.
/// Steps 1–2 (envelope, kid and format binding, signature, payload) are <see cref="SignedDocument"/> and
/// <see cref="LicenseTerms"/>; this class does the rest and stops at the first failure:
/// <list type="number">
/// <item>(3) a tombstone on the file's activation: its reason gives the refusal (deactivated on this computer, no longer
/// on the license, or revoked);</item>
/// <item>(4) a mark on the file's activation: suspended ("turned off") or expired ("has ended");</item>
/// <item>(5) expires, the last valid UTC day, for timed files: refused once today (UTC) is later. A perpetual file
/// (9999-12-31) never reads the clock, and nothing adds days to expires;</item>
/// <item>(6) the computer. v1 keeps the v1 SDK's rule and message: empty machines pass, otherwise m1 or the legacy id must
/// be listed, ignoring case. v2, exact: no m1 here gives "ID couldn't be read"; m1 not the file's machine gives "another
/// computer"; the file's hardwareId and the local h1 both known and different gives "hardware changed".</item>
/// </list>
/// So a tombstoned file reports its tombstone even when it is also marked or past its date, and a marked file reports
/// its mark before its date. A v1 file has no activation, so no tombstone or mark applies to it.
/// <para>No file is ever refused because of the clock: nothing compares now with issuedAt, and there is no high-water.
/// The clock-ahead text (<see cref="LicenseException.Clock"/>) replaces an expiry refusal only in the license store,
/// which alone knows the measured clock skew. Any valid file grants every feature (spec §2, §8.7), so there is no
/// per-feature step, and no instrument step.</para>
/// </summary>
internal static class LicenseValidator
{
    /// <summary>Steps 3–6; throws <see cref="LicenseException"/> for the first that fails.</summary>
    public static void EnsureValid(LicenseTerms terms, LicenseContext context)
    {
        switch (context.TombstoneOf(terms))
        {
            case TombstoneReason.Deactivated: throw LicenseException.Deactivated(terms.Id);
            case TombstoneReason.Removed: throw LicenseException.Removed(terms.Id);
            case TombstoneReason.Revoked: throw LicenseException.Revoked(terms.Id);
        }

        switch (context.MarkOf(terms))
        {
            case LicenseMark.Suspended: throw LicenseException.Suspended(terms.Id);
            case LicenseMark.Expired: throw LicenseException.Ended(terms.Id);
        }

        // a perpetual file has expires 9999-12-31 (DateOnly.MaxValue) and never reads the clock; days are compared, so the
        // last valid day is valid to its last second
        if (terms.Expires is { } lastDay && lastDay != DateOnly.MaxValue &&
            DateOnly.FromDateTime(context.Clock.GetUtcNow().UtcDateTime) > lastDay)
            throw LicenseException.Expired(terms.Id, lastDay);

        EnsureThisComputer(terms, context);
    }

    /// <summary>Require(feature): any valid license grants every feature (spec §2, §8.7), so this checks validity only,
    /// like <see cref="EnsureValid"/>. The feature stays in the call for the callers that name what they need (the SDK's
    /// Require(feature) and Guard.Enter(feature)).</summary>
    public static void Require(LicenseTerms terms, string feature, LicenseContext context) => EnsureValid(terms, context);

    /// <summary>The failure <see cref="EnsureValid"/> would throw; null when the license is valid here.</summary>
    public static LicenseException? Check(LicenseTerms terms, LicenseContext context)
    {
        try
        {
            EnsureValid(terms, context);
            return null;
        }
        catch (LicenseException ex) { return ex; }
    }

    /// <summary>Step 6 alone: whether the file is bound to this computer (the license store's "bound here" for imports,
    /// renewals and check-ins, spec §8.5 R4 and §8.9). Null when it is; otherwise the step's refusal.</summary>
    public static LicenseException? CheckComputer(LicenseTerms terms, LicenseContext context)
    {
        try
        {
            EnsureThisComputer(terms, context);
            return null;
        }
        catch (LicenseException ex) { return ex; }
    }

    // step 6, one reason per cause: v1 compares ids ignoring case and keeps its message, as the v1 SDK did; v2 ids are
    // exact ("FS-" + uppercase hex), and a v2 file always has exactly one machine
    private static void EnsureThisComputer(LicenseTerms terms, LicenseContext context)
    {
        if (terms.Machines.Count == 0) return;
        if (terms.IsV1)
        {
            if (!new[] { context.M1, context.LegacyId }.Any(id => id != null && terms.Machines.Contains(id, StringComparer.OrdinalIgnoreCase)))
                throw LicenseException.OtherComputerV1(terms.Id, context.M1 ?? context.LegacyId ?? "unknown", MachineDetails(terms, context));
            return;
        }
        if (context.M1 is not { } m1)
            throw LicenseException.MachineIdUnavailable(MachineDetails(terms, context));
        if (!terms.Machines.Contains(m1, StringComparer.Ordinal))
            throw LicenseException.OtherComputer(terms.Id, context.IsMacOS, MachineDetails(terms, context));
        if (terms.HardwareId != null && context.H1 != null && !string.Equals(terms.HardwareId, context.H1, StringComparison.Ordinal))
            throw LicenseException.HardwareChanged(terms.Id, MachineDetails(terms, context));
    }

    // for support (the messages name no ids): this computer's ids beside the ones the file is bound to
    private static string MachineDetails(LicenseTerms terms, LicenseContext context)
    {
        var here = new List<string> { context.M1 ?? "no machine ID" };
        if (context.H1 != null) here.Add("hardware " + context.H1);
        if (context.LegacyId != null && context.LegacyId != context.M1) here.Add("legacy " + context.LegacyId);
        var file = new List<string>(terms.Machines);
        if (terms.HardwareId != null) file.Add("hardware " + terms.HardwareId);
        return $"This computer: {string.Join(", ", here)}. License file: {string.Join(", ", file)}.";
    }
}
