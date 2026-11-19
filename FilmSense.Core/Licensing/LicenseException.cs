using System.Globalization;

namespace FilmSense.Licensing;

/// <summary>Why a license was refused (licensing spec §8.3). Each reason has one message, except
/// <see cref="OtherComputer"/>, whose message depends on the file's format and on whether this computer is a Mac; so
/// each start-up screen of spec §8.12a can be picked from the reason alone.</summary>
internal enum LicenseFailure
{
    /// <summary>Not strict JSON, a malformed envelope or payload, or a payload of the wrong shape for its format.</summary>
    Damaged,
    /// <summary>The envelope's format is not one the caller accepts.</summary>
    NotALicense,
    /// <summary>Signed with a key id this build doesn't know.</summary>
    UnknownKey,
    /// <summary>The signature doesn't verify, isn't 64-byte IEEE P1363, or its key may not sign this format.</summary>
    BadSignature,
    /// <summary>Its activation is tombstoned with reason deactivated: it was deactivated on this computer.</summary>
    Deactivated,
    /// <summary>Its activation is tombstoned with reason removed: this computer is no longer on the license.</summary>
    Removed,
    /// <summary>Its activation is tombstoned with reason revoked: Film Sense ended the license.</summary>
    Revoked,
    /// <summary>Its activation is marked suspended: the license is turned off.</summary>
    Suspended,
    /// <summary>Its activation is marked expired: the server's clock said the license's term had ended ("has ended").
    /// The fixtures' code is "expired", as for <see cref="Expired"/>.</summary>
    Ended,
    /// <summary>The clock-ahead text: raised by the license store, never by the validator, in place of an expiry refusal
    /// while a clock skew it measured says this computer's clock is more than an hour ahead.</summary>
    Clock,
    /// <summary>Past the license's last valid day, by this computer's clock ("expired on {date}").</summary>
    Expired,
    /// <summary>Bound to another computer: this computer's m1 isn't the file's (v2), or neither its m1 nor its legacy id
    /// is listed (v1).</summary>
    OtherComputer,
    /// <summary>A v2 file that names this computer's m1 but another hardware id (h1): the hardware changed, or the disk
    /// was cloned to another computer.</summary>
    HardwareChanged,
    /// <summary>A v2 file, on a computer whose m1 couldn't be read.</summary>
    MachineIdUnavailable,
}

/// <summary>A license that can't be used here, with the one message for its <see cref="Reason"/>.</summary>
internal sealed class LicenseException : Exception
{
    private LicenseException(LicenseFailure reason, string message, string? details = null) : base(message)
    {
        Reason = reason;
        Details = details;
    }

    public LicenseFailure Reason { get; }

    /// <summary>For support, never part of the message: the ids behind a refusal for another computer, a hardware
    /// change or an unreadable machine id (this computer's and the file's). Null for every other reason.</summary>
    public string? Details { get; }

    internal static LicenseException Damaged() =>
        new(LicenseFailure.Damaged, "The license file is damaged.");

    internal static LicenseException NotALicense() =>
        new(LicenseFailure.NotALicense, "Not a Film Sense license file.");

    internal static LicenseException UnknownKey() =>
        new(LicenseFailure.UnknownKey, "This license was signed with a key this version doesn't know; update the software.");

    internal static LicenseException BadSignature() =>
        new(LicenseFailure.BadSignature, "The license signature is not valid.");

    internal static LicenseException Deactivated(string id) =>
        new(LicenseFailure.Deactivated, $"The license \"{id}\" was deactivated on this computer.");

    internal static LicenseException Removed(string id) =>
        new(LicenseFailure.Removed, $"This computer is no longer on the license \"{id}\"; activate it again.");

    internal static LicenseException Revoked(string id) =>
        new(LicenseFailure.Revoked, $"The license \"{id}\" has been revoked.");

    internal static LicenseException Suspended(string id) =>
        new(LicenseFailure.Suspended, $"The license \"{id}\" is turned off.");

    /// <summary>A license whose activation is marked expired (the server's clock said its term had ended).</summary>
    internal static LicenseException Ended(string id) =>
        new(LicenseFailure.Ended, $"The license \"{id}\" has ended.");

    /// <summary>The clock-ahead text, which the license store raises instead of <see cref="Expired"/> when the measured
    /// clock skew says this computer's clock is more than an hour ahead (spec §8.3 step 5).</summary>
    internal static LicenseException Clock() =>
        new(LicenseFailure.Clock, "This computer's clock is ahead; correct the date and time.");

    internal static LicenseException Expired(string id, DateOnly lastValidDay) =>
        new(LicenseFailure.Expired, $"The license \"{id}\" expired on {Day(lastValidDay)}.");

    /// <summary>A v1 file for other computers: the v1 SDK's message, naming this computer's id.</summary>
    internal static LicenseException OtherComputerV1(string id, string thisComputer, string details) =>
        new(LicenseFailure.OtherComputer, $"The license \"{id}\" is for another computer (this one is {thisComputer}).", details);

    /// <summary>A v2 file whose machine isn't this computer's m1. On Windows and Linux a reinstall of the operating system
    /// gives a new m1; a Mac keeps its m1 (the hardware UUID), so it is told only to activate.</summary>
    internal static LicenseException OtherComputer(string id, bool macOS, string details) =>
        new(LicenseFailure.OtherComputer, macOS
            ? $"The license \"{id}\" was activated on another computer; activate this Mac."
            : $"The license \"{id}\" was activated on another computer or before the operating system was reinstalled; activate this computer again.",
            details);

    /// <summary>A v2 file that names this computer's m1 with another hardware id.</summary>
    internal static LicenseException HardwareChanged(string id, string details) =>
        new(LicenseFailure.HardwareChanged, $"The license \"{id}\" was activated before this computer's hardware changed; activate this computer again.", details);

    /// <summary>A v2 file, read where this computer's m1 is unknown.</summary>
    internal static LicenseException MachineIdUnavailable(string details) =>
        new(LicenseFailure.MachineIdUnavailable, "This computer's ID couldn't be read; restart the program, and contact Film Sense support if it happens again.", details);

    // dates in messages are UTC days, written the same in every culture (an interpolated DateOnly would follow the
    // current culture's calendar: 2027 prints as 2570 under th-TH)
    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
