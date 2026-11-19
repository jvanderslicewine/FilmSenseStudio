namespace FilmSense.Sdk.Licensing;

/// <summary>Thrown when a program with a user interface uses the SDK without showing the "Powered by Film Sense" badge.</summary>
public sealed class AttributionException(string message) : Exception(message);

/// <summary>A badge shown in a program's window (the SDK's PoweredByFilmSense control implements it).</summary>
public interface IAttributionBadge
{
    /// <summary>True while the badge is on screen: loaded, visible, not transparent, at least its minimum size and inside
    /// the window.</summary>
    bool IsShowing { get; }
}

/// <summary>
/// "Powered by Film Sense". Programs built on the SDK credit Film Sense in two ways, unless their license is
/// white-label:
/// <list type="number">
/// <item>Every file the SDK generates or saves carries <see cref="FileStamp"/>.</item>
/// <item>A program with a user interface shows the badge (the PoweredByFilmSense control from the SDK's UI package) in
/// its window. SDK operations check that it is showing.</item>
/// </list>
/// </summary>
public static class Attribution
{
    public const string Text = "Powered by Film Sense";

    private static readonly object Gate = new();
    private static readonly List<WeakReference<IAttributionBadge>> Badges = new();
    private static bool _declaredUi;

    /// <summary>The stamp written into generated and saved files ("" with a white-label license).</summary>
    public static string FileStamp => WhiteLabel ? "" : $"{Text} (FilmSense SDK {FilmSenseSdk.ApiVersion.ToString(3)})";

    // a white-label license here (any valid one, spec §8.7), or the license this process uses (it stays in use for the
    // process, spec §8.12b, so the badge rule never changes under a running program). Never throws: a licensing fault
    // reads as not white-label
    private static bool WhiteLabel
    {
        get
        {
            try
            {
                var process = FilmSense.Licensing.LicensingProcess.Get(FilmSenseSdk.LicensingVersion);
                return process.Decide().InUse?.Terms?.WhiteLabel == true || process.Entitlements.WhiteLabel;
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Called by the badge control when it is created (the SDK UI package's PoweredByFilmSense, or a program's
    /// own badge for another toolkit or a web page, as AGENTS.md describes).</summary>
    public static void RegisterBadge(IAttributionBadge badge)
    {
        ArgumentNullException.ThrowIfNull(badge);
        lock (Gate) Badges.Add(new WeakReference<IAttributionBadge>(badge));
    }

    /// <summary>Declares that this program has a user interface (the badge is then required). Programs using a
    /// known UI framework are detected without this.</summary>
    public static void DeclareUserInterface() => _declaredUi = true;

    /// <summary>True when the program has a user interface: declared, a badge registered, or a UI framework loaded.</summary>
    public static bool IsUserInterfaceProgram
    {
        get
        {
            if (_declaredUi) return true;
            lock (Gate) if (Badges.Count > 0) return true;
            return AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is { } n && UiFrameworks.Any(f => n.StartsWith(f, StringComparison.Ordinal)));
        }
    }

    private static readonly string[] UiFrameworks =
    {
        "Microsoft.WinUI", "Uno.UI", "PresentationFramework", "System.Windows.Forms", "Avalonia.Controls", "Microsoft.Maui.Controls",
    };

    /// <summary>Throws <see cref="AttributionException"/> when a program with a user interface is not showing the badge
    /// (white-label licenses excepted).</summary>
    public static void Check()
    {
        if (!IsUserInterfaceProgram || WhiteLabel) return;
        lock (Gate)
        {
            Badges.RemoveAll(w => !w.TryGetTarget(out _));
            if (Badges.Any(w => w.TryGetTarget(out var b) && b.IsShowing)) return;
        }
        throw new AttributionException(
            $"Show the \"{Text}\" badge (the PoweredByFilmSense control of the FilmSense SDK UI package) in your program's " +
            "window, unobscured, to use the SDK. A white-label license removes this requirement.");
    }
}

/// <summary>
/// The checks every SDK operation outside the License API runs first (licensing spec §8.1): a valid license, decided once
/// per process (§8.12b: after a valid license is found it passes for the life of the process; while none is found it looks
/// again at most once a minute, and at once after License.Install or License.ActivateAsync) and covered by §8.12c (a
/// licensing fault passes on a computer licensed within the last 30 days); then, in a program with a user interface, the
/// badge showing. The first call of a process also starts the background check-in (§8.8).
/// </summary>
internal static class Guard
{
    /// <summary>Throws <see cref="LicenseException"/> ("FS SDK is not activated on this computer; run filmsense license
    /// activate.") without a license, and <see cref="AttributionException"/> when the badge isn't showing. Any valid license
    /// unlocks every feature: <paramref name="feature"/> ("ai") stays only to name what the caller needs.</summary>
    public static void Enter(string? feature = null)
    {
        var process = FilmSense.Licensing.LicensingProcess.Get(FilmSenseSdk.LicensingVersion);
        process.StartBackground();
        if (!process.Decide().Open) throw new LicenseException(FilmSense.Licensing.Entitlements.SdkNotActivatedMessage);
        Attribution.Check();
    }
}
