using FilmSenseStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// The Activate card (licensing spec §8.12 "Activating"): the license key field (a paste with spaces, lower case or no
/// dashes is fine; it formats as you type; "Keys don't use 0, 1, I or O."), the optional computer name, Activate
/// ("Activating…" while it runs, 30 s at most), and the links Get a license key and No internet on this computer?. An
/// empty key field with a key on the clipboard offers to paste it (not on the Mac, where only Cmd+V reads the
/// pasteboard). A failed activation shows its one sentence with its buttons, and the four network failures open the
/// no-internet steps by themselves.
/// </summary>
public sealed partial class LicenseActivatePanel : UserControl
{
    private string _shown = "";
    private bool _busy;

    public LicenseActivatePanel()
    {
        InitializeComponent();
    }

    /// <summary>Use a license file, the No internet link, or a network failure: the page opens its no-internet steps.</summary>
    public event EventHandler? NoInternetRequested;

    /// <summary>The computer name typed (a request file carries it too).</summary>
    public string ComputerName => NameBox.Text.Trim();

    /// <summary>Puts the keyboard in the key field and brings the card into view (the reason's Activate button).</summary>
    public void FocusKey()
    {
        StartBringIntoView();
        KeyBox.Focus(FocusState.Programmatic);
    }

    /// <summary>The card has just been shown: with an empty key field and a key on the clipboard, offer to paste it. Not on
    /// the Mac, where reading the pasteboard without a user action raises macOS's "paste from other apps" privacy alert;
    /// there Cmd+V into the key field does the same (<see cref="LicenseKeyField.ReadsClipboardUnasked"/>).</summary>
    public async void Shown()
    {
        try
        {
            if (KeyBox.Text.Length > 0 || !LicenseKeyField.ReadsClipboardUnasked) return;
            string? text = await LicenseUi.ClipboardTextAsync();
            PastePrompt.Visibility = KeyBox.Text.Length == 0 && LicenseKeyField.LooksLikeKey(text) ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { AppLog.Warn("Licensing: reading the clipboard failed: " + ex.Message); }
    }

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        string? text = await LicenseUi.ClipboardTextAsync();
        PastePrompt.Visibility = Visibility.Collapsed;
        if (text is null) return;
        KeyBox.Text = text.Trim();
        KeyBox.SelectionStart = KeyBox.Text.Length;
        KeyBox.Focus(FocusState.Programmatic);
    }

    // formats as you type: "FSK-" and the symbols in groups of five, the caret after the same symbol
    private void KeyBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var f = LicenseKeyField.Format(KeyBox.Text, KeyBox.SelectionStart, _shown);
        bool changed = f.Text != _shown;
        _shown = f.Text;
        if (f.Text != KeyBox.Text)
        {
            KeyBox.Text = f.Text;   // raises TextChanged again (at once on some platforms), which finds nothing to change
            KeyBox.SelectionStart = f.Caret;
        }
        KeyError.Visibility = f.WrongSymbol ? Visibility.Visible : Visibility.Collapsed;
        ActivateButton.IsEnabled = f.Complete && !_busy;
        if (f.Text.Length > 0) PastePrompt.Visibility = Visibility.Collapsed;
        if (changed) ResultPanel.Visibility = Visibility.Collapsed;   // an edited key: the last result no longer applies
    }

    private async void Activate_Click(object sender, RoutedEventArgs e) => await ActivateAsync();

    private async Task ActivateAsync()
    {
        if (_busy || LicensingService.Current is not { } licensing) return;
        var key = LicenseKeyField.Format(KeyBox.Text, 0);
        if (!key.Complete) return;
        _busy = true;
        KeyBox.IsEnabled = NameBox.IsEnabled = false;
        ResultPanel.Visibility = Visibility.Collapsed;
        LicenseActionOutcome outcome;
        try { outcome = await LicenseUi.WhileBusyAsync(ActivateButton, StudioLicenseTexts.Activating, () => licensing.ActivateAsync(key.Text, NameBox.Text)); }
        finally
        {
            _busy = false;
            KeyBox.IsEnabled = NameBox.IsEnabled = true;
            ActivateButton.IsEnabled = LicenseKeyField.Format(KeyBox.Text, 0).Complete;
        }
        ShowResult(outcome.Message);
        if (outcome.Ok) KeyBox.Text = "";
        if (outcome.OpenNoInternet) NoInternetRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ShowResult(LicenseMessage message)
    {
        ResultText.Text = message.Text;
        ResultButtons.Children.Clear();
        ResultButtons.Children.Add(LicenseUi.Buttons(message, OnAction));
        ResultPanel.Visibility = Visibility.Visible;
    }

    private async void OnAction(LicenseMessage message, LicenseAction action, Button button)
    {
        switch (action)
        {
            case LicenseAction.TryAgain:
                await ActivateAsync();
                break;
            case LicenseAction.UseLicenseFile:
                NoInternetRequested?.Invoke(this, EventArgs.Empty);
                break;
            case LicenseAction.OpenPortal:
                LicenseUi.OpenUri(StudioLicenseTexts.LicensesUrl);
                break;
            case LicenseAction.ContactFilmSense:
                LicenseUi.OpenUri(StudioLicenseTexts.ContactUrl);
                break;
            case LicenseAction.CopyDetails when LicensingService.Current is { } licensing:
                LicenseUi.CopyText(licensing.DetailsText());
                break;
        }
    }

    private void GetKey_Click(object sender, RoutedEventArgs e) => LicenseUi.OpenUri(StudioLicenseTexts.LicensesUrl);

    private void NoInternet_Click(object sender, RoutedEventArgs e) => NoInternetRequested?.Invoke(this, EventArgs.Empty);
}
