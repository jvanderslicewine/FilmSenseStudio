using FilmSenseStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views;

/// <summary>
/// The License page (licensing spec §8.12; reached from the nav-footer License item and the Options card, D9). It shows
/// the licensing service's view: the status card ("FS Studio is activated on this computer.", or the §8.12a reason with
/// its button), what needs attention (a notice, a term warning, a deactivation Film Sense hasn't got, a licensing fault),
/// one block per license file bound to this computer (License, Licensed to, Computer with Deactivate this computer,
/// License number with Copy), the Activate card while the computer isn't licensed (build switch off), and Help: Check in
/// now, Open customer portal, No internet on this computer? and Details with Copy details. Save request file and Load
/// license file work in every state. While the Activate card shows, the status card has no Activate button of its own.
/// </summary>
public sealed partial class LicensePage : Page
{
    private LicenseMessage? _result;    // the last action's refusal (a deactivation), shown under the status
    private string? _checkResult;        // what Check in now came to, under its card's title
    private bool _activateRevealed;      // the reason's Activate button showed the Activate card (build switch on)
    private bool _activateWasShown;

    public LicensePage()
    {
        InitializeComponent();
        DetailsHeader.Target = DetailsCard;
        NoInternetPanel.LabelProvider = () => ActivatePanel.ComputerName is { Length: > 0 } name ? name : LicensingService.Current?.CurrentLabel();
        ActivatePanel.NoInternetRequested += (_, _) => NoInternetPanel.Open();
        // the cards built in code are built again in the new theme: the Uno build kept a card made in the light theme
        // dark-on-dark after a switch to dark
        ActualThemeChanged += (_, _) => Render();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is { } licensing)
        {
            licensing.Changed += OnLicensingChanged;
            licensing.TermWarningSeen();   // the status bar and the nav dot let the term warning rest until its next step
        }
        Render();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is { } licensing) licensing.Changed -= OnLicensingChanged;
    }

    // raised on the UI thread
    private void OnLicensingChanged(object? sender, EventArgs e) => Render();

    private void Render()
    {
        var licensing = LicensingService.Current;
        var view = licensing?.View;

        MessageCards.Children.Clear();
        if (view is null)
        {
            MessageCards.Children.Add(LicenseUi.MessageCard(new LicenseMessage(StudioLicenseTexts.Fault, [], LicenseMessageKind.Error), OnAction));
            return;
        }
        // beside the Activate card, the status shows its sentence without the reason's Activate button (§8.12)
        bool showActivate = view.ActivateCardShown || (_activateRevealed && view.NeedsActivation);
        foreach (var message in new[] { view.StatusBeside(showActivate), view.Notice, view.Term, view.Fault }.Concat(view.Deactivations).Append(_result))
            if (message != null) MessageCards.Children.Add(LicenseUi.MessageCard(message, OnAction));

        ActivatePanel.Visibility = showActivate ? Visibility.Visible : Visibility.Collapsed;
        if (showActivate && !_activateWasShown) ActivatePanel.Shown();
        _activateWasShown = showActivate;

        LicensesHeader.Visibility = LicenseBlocks.Visibility = view.Licenses.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LicenseBlocks.ItemsSource = view.Licenses.Select(b => new LicenseBlockItem
        {
            LicenseRow = b.LicenseRow,
            LicensedTo = b.LicensedTo,
            Computer = b.Computer,
            LicenseNumber = b.LicenseNumber,
            CanDeactivate = b.CanDeactivate,
            Shared = b.Shared,
        }).ToList();

        CheckInCard.Description = _checkResult!;   // null hides the line
        DetailsCard.Header = view.CheckInLine;
        DetailsCard.Description = view.ChecksOff!;
    }

    private async void OnAction(LicenseMessage message, LicenseAction action, Button button)
    {
        if (LicensingService.Current is not { } licensing) return;
        switch (action)
        {
            case LicenseAction.Activate:
                _activateRevealed = true;
                Render();
                ActivatePanel.FocusKey();
                break;
            case LicenseAction.CheckInNow:
                await CheckInAsync(button);
                break;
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

    private async void CheckIn_Click(object sender, RoutedEventArgs e) => await CheckInAsync(CheckInButton);

    private async Task CheckInAsync(Button button)
    {
        if (LicensingService.Current is not { } licensing) return;
        var outcome = await LicenseUi.WhileBusyAsync(button, StudioLicenseTexts.CheckingIn, () => licensing.CheckInNowAsync());
        _checkResult = outcome.Message.Text;
        Render();
    }

    private async void Deactivate_Click(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is not { } licensing || (sender as FrameworkElement)?.Tag is not LicenseBlockItem block || sender is not Button button) return;
        if (XamlRoot is not { } root || !await LicenseUi.ConfirmDeactivateAsync(root, block.Shared)) return;
        var outcome = await LicenseUi.WhileBusyAsync(button, StudioLicenseTexts.Deactivating, () => licensing.DeactivateAsync(block.LicenseNumber));
        _result = outcome.Ok ? null : outcome.Message;
        Render();
    }

    private void CopyNumber_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string number) LicenseUi.CopyText(number);
    }

    private void OpenPortal_Click(object sender, RoutedEventArgs e) => LicenseUi.OpenUri(StudioLicenseTexts.LicensesUrl);

    private void CopyDetails_Click(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is { } licensing) LicenseUi.CopyText(licensing.DetailsText());
    }
}
