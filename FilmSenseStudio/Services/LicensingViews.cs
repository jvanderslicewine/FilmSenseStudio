using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FilmSense.Licensing;

namespace FilmSenseStudio.Services;

// What FS Studio's License page and start-up activation screen show (licensing spec §8.12, §8.12a–c), with no UI types:
// the pages render these records, and `fslicense selftest-studio` checks them. Every message is one sentence, with its
// fix as buttons next to it.

/// <summary>What a button next to a licensing message does.</summary>
internal enum LicenseAction
{
    Activate,
    CheckInNow,
    ContactFilmSense,
    OpenPortal,
    CopyDetails,
    TryAgain,
    UseLicenseFile,
    SaveDeactivationFile,
    ShowFile,
}

/// <summary>How a message reads: the page's own status, something to look at, or a failure.</summary>
internal enum LicenseMessageKind { Status, Warning, Error }

/// <summary>One sentence with the buttons that fix it. <see cref="LicenseNumber"/> is the license a Save deactivation
/// file… button saves; <see cref="Path"/> the file a Show file button shows.</summary>
internal sealed record LicenseMessage(string Text, LicenseAction[] Actions, LicenseMessageKind Kind = LicenseMessageKind.Status,
                                      string? LicenseNumber = null, string? Path = null)
{
    public string Signature => $"{Kind}|{Text}|{string.Join(",", Actions)}|{LicenseNumber}|{Path}";
}

/// <summary>What an action came to: its sentence (with buttons), whether it worked, and whether the no-internet steps
/// open by themselves (after the four network failures of an activation, spec §8.12).</summary>
internal sealed record LicenseActionOutcome(bool Ok, LicenseMessage Message, bool OpenNoInternet = false);

/// <summary>One license file bound to this computer, as the License page lists it (spec §8.12).</summary>
internal sealed record LicenseBlockView(
    string LicenseRow,
    string LicensedTo,
    string Computer,
    string LicenseNumber,
    string? ActivationId,
    bool CanDeactivate,
    bool Shared)
{
    public string Signature => $"{LicenseRow}|{LicensedTo}|{Computer}|{LicenseNumber}|{ActivationId}|{CanDeactivate}|{Shared}";
}

/// <summary>
/// The licensing of this FS Studio session as the UI shows it (spec §8.12):
/// <list type="bullet">
/// <item><see cref="Status"/>: "FS Studio is activated on this computer.", or the §8.12a reason with its buttons, or the
/// licensing-fault sentence of §8.12c when the license couldn't be checked at all (<see cref="Known"/> false);</item>
/// <item><see cref="Notice"/>, <see cref="Term"/>, <see cref="Fault"/> and <see cref="Deactivations"/>: what needs
/// attention, each with its fix;</item>
/// <item><see cref="Licenses"/>: one block per valid license file bound to this computer;</item>
/// <item><see cref="Attention"/>: the dot on the nav item (a notice, a term warning not yet seen, an unsent
/// deactivation); <see cref="StatusBarText"/>: the status bar's line (a notice, a term warning not yet seen, or the reason
/// once the license stopped in this session; never a failed check);</item>
/// <item><see cref="CheckInLine"/> and <see cref="ChecksOff"/>: what Details shows.</item>
/// </list>
/// </summary>
internal sealed record LicenseView(
    bool Known,
    bool Licensed,
    LicenseMessage Status,
    LicenseMessage? Notice,
    LicenseMessage? Term,
    LicenseMessage? Fault,
    LicenseMessage[] Deactivations,
    LicenseBlockView[] Licenses,
    bool NeedsActivation,
    bool Enforced,
    string CheckInLine,
    string? ChecksOff,
    bool Attention,
    string? StatusBarText,
    TermWarning? TermWarning)
{
    /// <summary>The License page shows the Activate card at once while this computer isn't licensed and the build switch
    /// is off (spec §8.12); with the switch on (a license that stopped in this session) the reason's Activate button shows
    /// it.</summary>
    public bool ActivateCardShown => NeedsActivation && !Enforced;

    /// <summary>The status card's message, with the Activate card on the same screen or not (spec §8.12, §8.12a): beside
    /// the card the reason has no Activate button of its own (<see cref="StudioLicenseTexts.BesideActivateCard"/>).</summary>
    public LicenseMessage StatusBeside(bool activateCardShown) => StudioLicenseTexts.BesideActivateCard(Status, activateCardShown);

    /// <summary>Everything the UI shows, as one string: a refresh that changes nothing raises no Changed.</summary>
    public string Signature
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append(Known).Append('|').Append(Licensed).Append('|').Append(Status.Signature).Append('|')
              .Append(Notice?.Signature).Append('|').Append(Term?.Signature).Append('|').Append(Fault?.Signature).Append('|');
            foreach (var d in Deactivations) sb.Append(d.Signature).Append(';');
            sb.Append('|');
            foreach (var b in Licenses) sb.Append(b.Signature).Append(';');
            sb.Append('|').Append(NeedsActivation).Append('|').Append(CheckInLine).Append('|').Append(ChecksOff).Append('|')
              .Append(Attention).Append('|').Append(StatusBarText);
            return sb.ToString();
        }
    }
}

/// <summary>The sentences, labels and addresses FS Studio's licensing UI uses (spec §8.12, §8.12a–c), in one place.
/// They use the portal's words: license key, license file, request file, deactivation file, customer portal; "connect"
/// means the instrument, so licensing says "check in".</summary>
internal static class StudioLicenseTexts
{
    // ---- the status and the §8.12a reasons ---------------------------------------------------------------------------
    public const string Activated = "FS Studio is activated on this computer.";
    public const string NotActivated = "FS Studio is not activated on this computer.";
    public const string TurnedOff = "This license is turned off.";
    public const string HasEnded = "This license has ended.";
    public const string NoLongerOnLicense = "This computer is no longer on this license.";
    public const string Revoked = "This license has been revoked.";
    public const string DeactivatedHere = "FS Studio was deactivated on this computer.";
    public const string ClockAhead = "This computer's clock is ahead; correct the date and time.";
    public const string UnknownKey = "This license was signed with a key this version doesn't know; update the software.";
    public static string TrialEnded(DateOnly lastDay) => $"Your trial ended on {Day(lastDay)}.";
    public static string LicenseEnded(DateOnly lastDay) => $"Your license ended on {Day(lastDay)}.";

    /// <summary>The licensing-fault sentence (spec §8.12c), while FS Studio opens anyway.</summary>
    public const string Fault = "The license check failed, but FS Studio keeps working; send the details to Film Sense support.";
    /// <summary>The activation screen's sentence when the license check failed on a computer not licensed at a start in the
    /// last 30 days (spec §8.12c gives the screen, not a sentence for it).</summary>
    public const string FaultNotLicensed = "The license check failed; send the details to Film Sense support.";

    // ---- activating ----------------------------------------------------------------------------------------------------
    public const string ActivateHeader = "Activate this computer";
    public const string KeyHeader = "License key";
    public const string KeyPlaceholder = "FSK-XXXXX-XXXXX-XXXXX-XXXXX";
    public const string KeySymbols = "Keys don't use 0, 1, I or O.";
    public const string PasteKey = "Paste the license key from the clipboard?";
    public const string ComputerNameHeader = "Computer name (optional)";
    public const string ComputerNameHelper = "Shown in the customer portal.";
    public const string Activating = "Activating…";
    /// <summary>Activate while checks with Film Sense are turned off (FILMSENSE_LICENSE_OFFLINE=1), worded after its
    /// button, Use a license file (which opens the no-internet steps); the SDK and the CLI say "use a request file".</summary>
    public const string ActivationOff = "Checks with Film Sense are turned off on this computer; use a license file instead.";
    public const string GetKey = "Get a license key";
    public const string NoInternet = "No internet on this computer?";

    // ---- no internet on this computer ----------------------------------------------------------------------------------
    public const string NoInternetStep1 = "Save a request file and take it to a computer with internet.";
    public const string NoInternetStep2 = "In the customer portal, open Licenses, then Computers without internet on your license, and upload it.";
    public const string NoInternetStep3 = "Load the license file you downloaded.";
    public const string ForAllUsers = "For all users of this computer (needs administrator)";
    public static string SavedRequest(string path) => $"Saved the request file {path}.";
    public static string SavedDeactivation(string path) => $"Saved the deactivation file {path}.";

    // ---- deactivating ----------------------------------------------------------------------------------------------------
    public const string DeactivateThisComputer = "Deactivate this computer";
    public const string DeactivateTitle = "Deactivate this computer?";
    public const string DeactivateBody = "You can activate it again later.";
    public const string Deactivating = "Deactivating…";

    // ---- checking in -------------------------------------------------------------------------------------------------------
    public const string CheckingIn = "Checking in…";
    public const string NothingToCheck = LicensingTexts.NothingToCheck;

    // ---- the License page's rows -------------------------------------------------------------------------------------------
    public const string LicenseRowHeader = "License";
    public const string LicensedToHeader = "Licensed to";
    public const string ComputerHeader = "Computer";
    public const string LicenseNumberHeader = "License number";

    /// <summary>"FS Studio · Perpetual", "FS Studio · Trial, ends Dec 15, 2026" or "FS Studio · Ends Dec 15, 2026".</summary>
    public static string LicenseRow(LicenseTerms terms)
    {
        if (terms.Expires is not { } last || last == DateOnly.MaxValue) return "FS Studio · Perpetual";
        return terms.Trial ? $"FS Studio · Trial, ends {Day(last)}" : $"FS Studio · Ends {Day(last)}";
    }

    /// <summary>The computer's default name when none was entered (spec §5.4 step 1): the OS name, a space, "·" and the last
    /// 6 characters of m1, for example "Windows PC ·1A2B3C".</summary>
    public static string DefaultComputerName(string? m1, string os)
    {
        string name = os switch { "windows" => "Windows PC", "macos" => "Mac", _ => "Linux PC" };
        return m1 is { Length: >= 6 } ? $"{name} ·{m1[^6..]}" : name;
    }

    // ---- buttons and addresses -----------------------------------------------------------------------------------------
    public static string Label(LicenseAction action) => action switch
    {
        LicenseAction.Activate => "Activate",
        LicenseAction.CheckInNow => "Check in now",
        LicenseAction.ContactFilmSense => "Contact Film Sense",
        LicenseAction.OpenPortal => "Open customer portal",
        LicenseAction.CopyDetails => "Copy details",
        LicenseAction.TryAgain => "Try again",
        LicenseAction.UseLicenseFile => "Use a license file",
        LicenseAction.SaveDeactivationFile => "Save deactivation file…",
        LicenseAction.ShowFile => "Show file",
        _ => action.ToString(),
    };

    /// <summary>The customer portal's Licenses page: Open customer portal and Get a license key.</summary>
    public const string LicensesUrl = "https://filmsense.com/support/portal/licenses";
    /// <summary>The customer portal: Copy portal address (the step then says "open Licenses").</summary>
    public const string PortalUrl = "https://filmsense.com/support/portal";
    /// <summary>Film Sense's contact page.</summary>
    public const string ContactUrl = "https://filmsense.com/contact";

    /// <summary>A day as the customer texts write it: "Nov 19, 2026" (en-US short form, any culture).</summary>
    public static string Day(DateOnly day) => day.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);

    /// <summary>A moment as the License page writes it (the check-in line in Details and after Check in now): "Nov 16, 2026,
    /// 7:44 AM", local, in the invariant culture like <see cref="Day"/>. Copy details keeps the CLI's "2026-11-16 07:44".</summary>
    public const string TimeFormat = "MMM d, yyyy, h:mm tt";

    /// <summary>The check-in line as the License page shows it (<see cref="CheckInReport.Line"/> in <see cref="TimeFormat"/>).</summary>
    public static string CheckInLine(CheckRecord record, TimeZoneInfo zone) => CheckInReport.Line(record, zone, TimeFormat);

    // ---- the reasons of §8.12a -------------------------------------------------------------------------------------------

    /// <summary>
    /// The start-up screen's row for why this computer isn't licensed (spec §8.12a), picked from the reason alone: its one
    /// sentence and its buttons. <paramref name="terms"/> is the deciding file's (for the date-passed sentence);
    /// <paramref name="idChanged"/> says a retire is possible (the ID-changed text of §8.9 replaces the built text);
    /// <paramref name="deactivatedNow"/> says this session just deactivated (the result sentence "This computer is
    /// deactivated." replaces the start-up one).
    /// </summary>
    public static LicenseMessage ForReason(NotLicensedReason reason, LicenseTerms? terms, bool idChanged, bool deactivatedNow)
    {
        if (reason.NoFile) return new(NotActivated, [LicenseAction.Activate], LicenseMessageKind.Status);
        return reason.Reason switch
        {
            LicenseFailure.Suspended => new(TurnedOff, [LicenseAction.CheckInNow], LicenseMessageKind.Warning),
            LicenseFailure.Ended => new(HasEnded, [LicenseAction.CheckInNow, LicenseAction.ContactFilmSense], LicenseMessageKind.Warning),
            LicenseFailure.Removed => new(NoLongerOnLicense, [LicenseAction.Activate], LicenseMessageKind.Warning),
            LicenseFailure.Revoked => new(Revoked, [LicenseAction.ContactFilmSense], LicenseMessageKind.Warning),
            LicenseFailure.Deactivated => new(deactivatedNow ? LicensingTexts.Deactivated : DeactivatedHere, [LicenseAction.Activate], LicenseMessageKind.Status),
            LicenseFailure.Expired => new(terms is { Expires: { } last } && last != DateOnly.MaxValue
                                              ? terms.Trial ? TrialEnded(last) : LicenseEnded(last)
                                              : HasEnded,
                                          [LicenseAction.CheckInNow, LicenseAction.ContactFilmSense], LicenseMessageKind.Warning),
            LicenseFailure.Clock => new(ClockAhead, [], LicenseMessageKind.Warning),
            LicenseFailure.UnknownKey => new(UnknownKey, [], LicenseMessageKind.Warning),
            LicenseFailure.OtherComputer or LicenseFailure.HardwareChanged when idChanged =>
                new(LicensingTexts.IdChanged, [LicenseAction.Activate], LicenseMessageKind.Warning),
            // OtherComputer, HardwareChanged, MachineIdUnavailable, Damaged, BadSignature, NotALicense: the built texts
            _ => new(reason.Message, [LicenseAction.Activate], LicenseMessageKind.Warning),
        };
    }

    /// <summary>
    /// A reason as the status card shows it while the Activate card is on the same screen (always on the activation
    /// screen; on the License page while the build switch is off): without its Activate button. That button would only
    /// move the keyboard into the card below, under the same label as the card's own Activate. The reason's other buttons
    /// stay, and with the card hidden (the License page with the switch on, after a license stopped in this session) the
    /// message is unchanged: there its Activate button shows the card.
    /// </summary>
    public static LicenseMessage BesideActivateCard(LicenseMessage message, bool activateCardShown) =>
        activateCardShown && message.Actions.Contains(LicenseAction.Activate)
            ? message with { Actions = message.Actions.Where(a => a != LicenseAction.Activate).ToArray() }
            : message;

    // ---- what actions come to (spec §8.12 "When activation fails", "Deactivate", §8.9) -------------------------------

    /// <summary>An activation's sentence and buttons: the server's texts as they come (§6.5), the network texts of §8.8 with
    /// Try again and Use a license file, and the local refusals with no button.</summary>
    public static LicenseActionOutcome ForActivation(ActivationResult r)
    {
        if (r.Ok) return new(true, new(Activated, []));
        LicenseAction[] actions = r.Failure switch
        {
            ActivationFailure.Server => r.Code switch
            {
                "LICENSE_KEY_INVALID" => [LicenseAction.TryAgain],
                "SEATS_EXHAUSTED" or "LICENSE_SUSPENDED" => [LicenseAction.OpenPortal],
                "TRANSFER_LIMIT" or "LICENSE_REVOKED" or "LICENSE_EXPIRED" or "ACCOUNT_INACTIVE" => [LicenseAction.ContactFilmSense],
                "RATE_LIMITED" => [],
                _ => [LicenseAction.TryAgain],
            },
            ActivationFailure.Network => r.Network?.Kind switch
            {
                FailureKind.CantReach or FailureKind.Busy => [LicenseAction.TryAgain, LicenseAction.UseLicenseFile],
                FailureKind.Blocked or FailureKind.ProxySignIn => [LicenseAction.UseLicenseFile],
                _ => [LicenseAction.TryAgain],
            },
            ActivationFailure.NoAnswer or ActivationFailure.PendingDeactivation => [LicenseAction.TryAgain],
            ActivationFailure.Off => [LicenseAction.UseLicenseFile],
            _ => [],   // Local refusals, a wrong date, a file the server sent that this build can't use
        };
        string text = r.Failure == ActivationFailure.Off && r.Message == LicensingTexts.ActivationOff ? ActivationOff
                    : r.Message ?? LicensingCodes.Messages["SERVER_ERROR"];
        return new(false, new(text, actions, LicenseMessageKind.Error), r.OffersRequestFile);
    }

    /// <summary>A deactivation's sentence: "This computer is deactivated." once it is (the pending and final lines then come
    /// from the state, <see cref="ForPendingDeactivation"/>), or the refusal with its fix.</summary>
    public static LicenseActionOutcome ForDeactivation(DeactivationResult r)
    {
        if (r.Deactivated) return new(true, new(LicensingTexts.Deactivated, []));
        string text = r.Message ?? FileLock.BusyMessage;
        LicenseAction[] actions = text is LicensingTexts.RemoveInPortal or LicensingTexts.MachineWideNoKey ? [LicenseAction.OpenPortal] : [];
        return new(false, new(text, actions, LicenseMessageKind.Error));
    }

    /// <summary>A deactivation Film Sense hasn't got (spec §8.9): while it is still sent, the not-told-yet line with Save
    /// deactivation file…; after a final refusal, the final text with Show file.</summary>
    public static LicenseMessage ForPendingDeactivation(PendingDeactivation d, string? outboxPath)
    {
        if (!d.Final)
            return new(LicensingTexts.NotToldYet(ComputerNotice.Studio), [LicenseAction.SaveDeactivationFile], LicenseMessageKind.Warning, d.LicenseNumber, outboxPath);
        string text = d.LastError?.Contains("DEACTIVATION_KEY_INVALID", StringComparison.Ordinal) == true
            ? LicensingTexts.DeactivationKeyInvalid
            : LicensingTexts.DeactivationRefused;
        return new(text, outboxPath is null ? [] : [LicenseAction.ShowFile], LicenseMessageKind.Warning, d.LicenseNumber, outboxPath);
    }

    /// <summary>What Check in now came to: the check-in line after an answer, the failure text otherwise (Check in now
    /// stays as the retry), or why nothing was sent.</summary>
    public static LicenseActionOutcome ForCheckIn(CheckInOutcome outcome, CheckRecord record, TimeZoneInfo zone) => outcome.Run switch
    {
        CheckInRun.Done when outcome.Contact => new(true, new(CheckInLine(record, zone), [])),
        CheckInRun.Done => new(false, new(outcome.Message ?? LicensingTexts.Busy, [LicenseAction.CheckInNow], LicenseMessageKind.Error)),
        CheckInRun.NothingToCheck => new(true, new(NothingToCheck, [])),
        CheckInRun.Skipped => new(false, new(outcome.Message ?? FileLock.BusyMessage, [LicenseAction.CheckInNow], LicenseMessageKind.Error)),
        _ => new(false, new(outcome.Message ?? LicensingTexts.ChecksOff, [], LicenseMessageKind.Error)),   // Off, NoUserFolder
    };
}

/// <summary>
/// The license key field (spec §8.12 "Activating"): it takes a paste with spaces, lower case or no dashes and formats
/// as you type, "FSK-" and the 20 symbols in groups of five. A symbol outside the key alphabet (0, 1, I, O) is kept and
/// flagged ("Keys don't use 0, 1, I or O."), and the key is complete only with all 20 symbols from the alphabet. The
/// caret stays after the same symbol. A leading "FSK" is the key's prefix when a dash follows it (as the field shows it),
/// when the edit only deleted that dash, or when 23 symbols are typed (the website's normalization: a key's own symbols
/// may start with FSK).
/// </summary>
internal static class LicenseKeyField
{
    public const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    public const int Symbols = 20;

    /// <summary>The field's text and caret after formatting; <see cref="Body"/> is the key's symbols as typed.</summary>
    internal readonly record struct Formatted(string Text, int Caret, string Body, bool WrongSymbol, bool Complete);

    // the key alphabet's symbols (no 0, 1, I or O), matched on the upper-cased text as Format upper-cases it
    private static readonly Regex KeyShape = new(@"^\s*(FSK)?[\s-]*([2-9A-HJ-NP-Z][\s-]*){20}$", RegexOptions.CultureInvariant);

    /// <summary>Formats <paramref name="text"/> with its caret at <paramref name="caret"/>; <paramref name="previous"/> is what
    /// the field showed before this edit (an "FSK-" whose dash was just deleted is still the prefix).</summary>
    public static Formatted Format(string? text, int caret, string? previous = null)
    {
        text ??= "";
        caret = Math.Clamp(caret, 0, text.Length);
        string upper = text.ToUpperInvariant();
        bool dashDeleted = previous is { Length: > 4 } && previous.StartsWith("FSK-", StringComparison.Ordinal) &&
                           string.Equals(text, previous.Remove(3, 1), StringComparison.OrdinalIgnoreCase);
        var symbols = new StringBuilder(upper.Length);
        int beforeCaret = 0;
        for (int i = 0; i < upper.Length; i++)
        {
            char c = upper[i];
            if (!char.IsAsciiLetterOrDigit(c)) continue;
            symbols.Append(c);
            if (i < caret) beforeCaret++;
        }
        string all = symbols.ToString();
        int skip = 0;
        if (upper.StartsWith("FSK-", StringComparison.Ordinal) || dashDeleted) skip = 3;
        else if (all.Length >= Symbols + 3 && all.StartsWith("FSK", StringComparison.Ordinal)) skip = 3;   // pasted with FSK, no dash
        string body = all[skip..];
        if (body.Length > Symbols && body.StartsWith("FSK", StringComparison.Ordinal))
        {
            body = body[3..];   // the prefix typed by hand after the one the field shows
            skip += 3;
        }
        if (body.Length > Symbols) body = body[..Symbols];
        int k = Math.Clamp(beforeCaret - skip, 0, body.Length);
        string formatted = body.Length == 0 ? "" : "FSK-" + Group(body);
        int newCaret = body.Length == 0 ? 0 : 4 + k + (k == 0 ? 0 : (k - 1) / 5);
        bool wrong = body.Any(c => !Alphabet.Contains(c));
        return new Formatted(formatted, Math.Min(newCaret, formatted.Length), body, wrong, body.Length == Symbols && !wrong);
    }

    /// <summary>Whether <paramref name="text"/> (the clipboard's) is shaped like a license key: 20 symbols of the key alphabet
    /// in any case, with an optional FSK in front, and only spaces or dashes between them. Text with a 0, 1, I or O can
    /// never be a key.</summary>
    public static bool LooksLikeKey(string? text) => text is { Length: > 0 and <= 200 } && KeyShape.IsMatch(text.ToUpperInvariant());

    /// <summary>Whether the Activate card may read the clipboard when it appears, to offer "Paste the license key from the
    /// clipboard?" (spec §8.12 "Activating"). Not on macOS: reading the pasteboard without a user action raises the
    /// system's "paste from other apps" privacy alert, which must never be the first thing a new Mac user sees; there
    /// Cmd+V into the key field formats the pasted key the same way.</summary>
    public static bool ReadsClipboardUnasked => !OperatingSystem.IsMacOS();

    private static string Group(string body)
    {
        var sb = new StringBuilder(body.Length + 4);
        for (int i = 0; i < body.Length; i++)
        {
            if (i > 0 && i % 5 == 0) sb.Append('-');
            sb.Append(body[i]);
        }
        return sb.ToString();
    }
}
