using System.Diagnostics;
using System.Text;
using CommunityToolkit.WinUI.Controls;
using FilmSense.Licensing;
using FilmSenseStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace FilmSenseStudio.Views;

/// <summary>
/// The header of an expandable section on the License page and the activation screen ("No internet on this
/// computer?", "Details"): a clickable card like the Options cards, with a chevron on the right, that shows or hides
/// the cards below it (<see cref="Target"/>). It keeps the card color when open, on Windows and the Mac alike (the
/// toolkit's SettingsExpander drew an open header as a gray bar in the Uno build). Tab, Enter and Space work as on any
/// button, and screen readers get its name and whether it is expanded.
/// </summary>
public sealed partial class ExpandCardHeader : SettingsCard
{
    private const string ChevronDown = "\uE70D", ChevronUp = "\uE70E";   // Segoe Fluent Icons ChevronDown, ChevronUp
    private readonly FontIcon _chevron = new() { Glyph = ChevronDown };
    private UIElement? _target;
    private bool _isExpanded;

    public ExpandCardHeader()
    {
        IsClickEnabled = true;
        ActionIcon = _chevron;
        Click += (_, _) => IsExpanded = !IsExpanded;
    }

    /// <summary>Raised after the section opened or closed (the cards below are shown or hidden already).</summary>
    public event EventHandler? IsExpandedChanged;

    /// <summary>The cards this header shows while it is expanded.</summary>
    public UIElement? Target
    {
        get => _target;
        set
        {
            _target = value;
            if (value != null) value.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Whether the cards below show; closed at first.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            _chevron.Glyph = value ? ChevronUp : ChevronDown;
            if (_target != null) _target.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (FrameworkElementAutomationPeer.FromElement(this) is ExpandCardHeaderAutomationPeer peer) peer.RaiseExpandedChanged(!value, value);
            IsExpandedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ExpandCardHeaderAutomationPeer(this);
}

/// <summary>A screen reader reads <see cref="ExpandCardHeader"/> as a button with its header as the name, and as expanded
/// or collapsed (the expand/collapse pattern, as the toolkit's expander header gives it).</summary>
public sealed partial class ExpandCardHeaderAutomationPeer : SettingsCardAutomationPeer, IExpandCollapseProvider
{
    public ExpandCardHeaderAutomationPeer(ExpandCardHeader owner) : base(owner) { }

    private ExpandCardHeader Header => (ExpandCardHeader)Owner;

    protected override object? GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPatternCore(patternInterface);

    public ExpandCollapseState ExpandCollapseState => Header.IsExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    public void Expand() => Header.IsExpanded = true;

    public void Collapse() => Header.IsExpanded = false;

    /// <summary>Tells a screen reader the state changed. The Uno build doesn't implement the notification yet (the state is
    /// still read through the pattern), so a failure here never stops the section from opening.</summary>
    internal void RaiseExpandedChanged(bool wasExpanded, bool isExpanded)
    {
        try
        {
            RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                                      wasExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed,
                                      isExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
        }
        catch (Exception ex) { AppLog.Warn("Couldn't tell a screen reader that a section opened or closed: " + ex.Message); }
    }
}

/// <summary>One license file bound to this computer, as the License page's card template binds it (spec §8.12).</summary>
public sealed class LicenseBlockItem
{
    public required string LicenseRow { get; init; }
    public required string LicensedTo { get; init; }
    public required string Computer { get; init; }
    public required string LicenseNumber { get; init; }
    public bool CanDeactivate { get; init; }
    public bool Shared { get; init; }
    public string DeactivateLabel => Services.StudioLicenseTexts.DeactivateThisComputer;
    public Visibility DeactivateVisibility => CanDeactivate ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// What the License page and the start-up activation screen share (licensing spec §8.12, §8.12a): the cards of the
/// Options page (a SettingsCard with an icon, one sentence and its buttons), the buttons of <see cref="LicenseAction"/>,
/// the clipboard, the addresses, the file dialogs and the Deactivate dialog.
/// </summary>
internal static class LicenseUi
{
    /// <summary>Key: the license (the nav item, the status card, Activate).</summary>
    public const string KeyGlyph = "";
    public const string WarningGlyph = "";
    public const string ErrorGlyph = "";

    /// <summary>Asks the shell to show the License page (the Options card, the status bar).</summary>
    public static event Action? LicensePageRequested;

    public static void OpenLicensePage() => LicensePageRequested?.Invoke();

    /// <summary>A card for one message: its icon, its sentence, and its buttons on the right.</summary>
    public static SettingsCard MessageCard(LicenseMessage message, Action<LicenseMessage, LicenseAction, Button> onAction) => new()
    {
        Header = message.Text,
        HeaderIcon = new FontIcon { Glyph = Glyph(message.Kind) },
        Content = message.Actions.Length > 0 ? Buttons(message, onAction) : null,
    };

    /// <summary>The message's buttons in a row, as the Options cards place theirs.</summary>
    public static StackPanel Buttons(LicenseMessage message, Action<LicenseMessage, LicenseAction, Button> onAction)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var action in message.Actions)
        {
            var button = new Button { Content = StudioLicenseTexts.Label(action) };
            button.Click += (_, _) => onAction(message, action, button);
            row.Children.Add(button);
        }
        return row;
    }

    public static string Glyph(LicenseMessageKind kind) => kind switch
    {
        LicenseMessageKind.Warning => WarningGlyph,
        LicenseMessageKind.Error => ErrorGlyph,
        _ => KeyGlyph,
    };

    // ---- the outside world ------------------------------------------------------------------------------------------------

    /// <summary>Opens a web page (the customer portal, Film Sense's contact page) in the browser.</summary>
    public static async void OpenUri(string url)
    {
        try { await Windows.System.Launcher.LaunchUriAsync(new Uri(url)); }
        catch (Exception ex) { AppLog.Warn($"Couldn't open {url}: {ex.Message}"); }
    }

    public static void CopyText(string text)
    {
        try
        {
            var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            data.SetText(text);
            Clipboard.SetContent(data);
        }
        catch (Exception ex) { AppLog.Warn("Couldn't copy to the clipboard: " + ex.Message); }
    }

    /// <summary>The clipboard's text, or null.</summary>
    public static async Task<string?> ClipboardTextAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            return content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Shows a file in Explorer (Finder on the Mac), selected.</summary>
    public static void RevealFile(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("/usr/bin/open", new[] { "-R", path }) { UseShellExecute = false });
            else if (Path.GetDirectoryName(path) is { } dir)
                _ = Windows.System.Launcher.LaunchFolderPathAsync(dir);
        }
        catch (Exception ex) { AppLog.Warn($"Couldn't show {path}: {ex.Message}"); }
    }

    // ---- file dialogs: they start in the shared working folder, and leave it as it was (license, request and deactivation
    // files aren't the user's data) --------------------------------------------------------------------------------------

    private static IntPtr Owner => App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    private static string StartFolder => LastFolder.Path ?? Tutorial.NativeOpenFileDialog.DefaultFolder;

    public static string? PickSaveFile(string title, string suggestedName, string typeLabel, string extension) =>
        Tutorial.NativeOpenFileDialog.PickSaveFile(Owner, StartFolder, title, suggestedName, (typeLabel, extension));

    public static string? PickLicenseFile() =>
        Tutorial.NativeOpenFileDialog.PickFile(Owner, StartFolder, "Load license file", ("License file", ".fslic"));

    /// <summary>A file name from a computer's name, as the portal names license files: each run of characters other than
    /// A–Z, a–z and 0–9 becomes "-", dashes at either end go; empty gives <paramref name="fallback"/>.</summary>
    public static string FileStem(string? name, string fallback)
    {
        var sb = new StringBuilder();
        foreach (char c in name ?? "")
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        string stem = sb.ToString().Trim('-');
        return stem.Length == 0 ? fallback : stem;
    }

    // ---- dialogs -------------------------------------------------------------------------------------------------------

    /// <summary>"Deactivate this computer?" (spec §8.12): "You can activate it again later.", or on a shared computer "This
    /// turns FS Studio off for every user of this computer."; Deactivate and Cancel, Cancel the default.</summary>
    public static async Task<bool> ConfirmDeactivateAsync(XamlRoot root, bool shared)
    {
        var dialog = new ContentDialog
        {
            Title = StudioLicenseTexts.DeactivateTitle,
            Content = shared ? LicensingTexts.SharedComputer : StudioLicenseTexts.DeactivateBody,
            PrimaryButtonText = "Deactivate",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>Runs <paramref name="work"/> with <paramref name="button"/> reading <paramref name="busyText"/> and disabled.</summary>
    public static async Task<T> WhileBusyAsync<T>(Button button, string busyText, Func<Task<T>> work)
    {
        object? content = button.Content;
        button.Content = busyText;
        button.IsEnabled = false;
        try { return await work(); }
        finally
        {
            button.Content = content;
            button.IsEnabled = true;
        }
    }
}
