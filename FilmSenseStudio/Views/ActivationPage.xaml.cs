using FilmSenseStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views;

/// <summary>
/// The start-up activation screen (licensing spec §8.12a), shown by MainWindow in place of the shell only while the build
/// switch FilmSenseLicensingEnforced is on and this computer isn't licensed at start: the reason in one sentence with its
/// button (Check in now when a check could clear it; the first check also runs by itself 5 s after start; never Activate,
/// since the Activate card is right below), the Activate card, "No internet on this computer?", Open customer portal,
/// Copy details, Contact Film Sense and Quit. The licensing
/// service raises ShellRequested when an activation, a load or a check makes the computer licensed, and MainWindow then
/// opens the shell.
/// </summary>
public sealed partial class ActivationPage : Page
{
    private LicenseMessage? _result;   // the last action's sentence (a check that didn't clear the reason, a refusal)

    public ActivationPage()
    {
        InitializeComponent();
        NoInternetPanel.LabelProvider = () => ActivatePanel.ComputerName;
        ActivatePanel.NoInternetRequested += (_, _) => NoInternetPanel.Open();
        ActualThemeChanged += (_, _) => Render();   // the cards built in code follow a theme switch (see LicensePage)
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is { } licensing) licensing.Changed += OnLicensingChanged;
        Render();
        ActivatePanel.Shown();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is { } licensing) licensing.Changed -= OnLicensingChanged;
    }

    private void OnLicensingChanged(object? sender, EventArgs e) => Render();

    private void Render()
    {
        var view = LicensingService.Current?.View;
        MessageCards.Children.Clear();
        // the Activate card is always on this screen: the reason shows without an Activate button of its own (§8.12a)
        LicenseMessage?[] messages = view is null
            ? [new LicenseMessage(StudioLicenseTexts.FaultNotLicensed, [LicenseAction.CopyDetails], LicenseMessageKind.Error)]
            : new[] { view.StatusBeside(activateCardShown: true), view.Fault }.Concat(view.Deactivations).Append(_result).ToArray();
        foreach (var message in messages)
            if (message != null) MessageCards.Children.Add(LicenseUi.MessageCard(message, OnAction));
    }

    private async void OnAction(LicenseMessage message, LicenseAction action, Button button)
    {
        if (LicensingService.Current is not { } licensing) return;
        switch (action)
        {
            case LicenseAction.Activate:
                ActivatePanel.FocusKey();
                break;
            case LicenseAction.CheckInNow:
            {
                var outcome = await LicenseUi.WhileBusyAsync(button, StudioLicenseTexts.CheckingIn, () => licensing.CheckInNowAsync());
                // a check that clears the reason opens the shell (ShellRequested); otherwise say what it came to
                _result = outcome.Message with { Actions = [] };
                Render();
                break;
            }
            case LicenseAction.ContactFilmSense:
                LicenseUi.OpenUri(StudioLicenseTexts.ContactUrl);
                break;
            case LicenseAction.OpenPortal:
                LicenseUi.OpenUri(StudioLicenseTexts.LicensesUrl);
                break;
            case LicenseAction.CopyDetails:
                LicenseUi.CopyText(licensing.DetailsText());
                break;
            case LicenseAction.UseLicenseFile:
                NoInternetPanel.Open();
                break;
            case LicenseAction.SaveDeactivationFile:
            {
                string? path = LicenseUi.PickSaveFile("Save deactivation file", LicenseUi.FileStem(message.LicenseNumber, "computer") + ".fsdeact",
                                                      "Deactivation file", ".fsdeact");
                if (path is null) return;
                var outcome = await LicenseUi.WhileBusyAsync(button, "Saving…", () => licensing.SaveDeactivationFileAsync(message.LicenseNumber, path));
                _result = outcome.Message;
                Render();
                break;
            }
            case LicenseAction.ShowFile when message.Path is { } file:
                LicenseUi.RevealFile(file);
                break;
        }
    }

    private void OpenPortal_Click(object sender, RoutedEventArgs e) => LicenseUi.OpenUri(StudioLicenseTexts.LicensesUrl);

    private void CopyDetails_Click(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is { } licensing) LicenseUi.CopyText(licensing.DetailsText());
    }

    private void Contact_Click(object sender, RoutedEventArgs e) => LicenseUi.OpenUri(StudioLicenseTexts.ContactUrl);

    private void Quit_Click(object sender, RoutedEventArgs e) => Application.Current.Exit();
}
