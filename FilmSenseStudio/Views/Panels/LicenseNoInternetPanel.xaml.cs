using FilmSenseStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// "No internet on this computer?" (licensing spec §8.12, §8.9): 1. save a request file, 2. upload it in the customer
/// portal (Copy portal address), 3. load the license file, for this user or "For all users of this computer (needs
/// administrator)". An activated computer without internet renews a timed license the same way. No network call.
/// </summary>
public sealed partial class LicenseNoInternetPanel : UserControl
{
    public LicenseNoInternetPanel()
    {
        InitializeComponent();
        StepsHeader.Target = Steps;
    }

    /// <summary>The computer name a request file carries (the Activate card's, else this computer's current one).</summary>
    public Func<string?>? LabelProvider { get; set; }

    /// <summary>Opens the steps and brings them into view (after a network failure, Use a license file, or the No internet
    /// link). The steps are laid out only after they show, so it scrolls once the section has grown.</summary>
    public void Open()
    {
        if (StepsHeader.IsExpanded)
        {
            BringStepsIntoView();
            return;
        }
        void Grown(object sender, SizeChangedEventArgs e)
        {
            Root.SizeChanged -= Grown;
            BringStepsIntoView();
        }
        Root.SizeChanged += Grown;
        StepsHeader.IsExpanded = true;
    }

    // the header and the steps when they fit in the page (with the least scrolling, so what is above them stays in
    // sight), else the header at the top
    private void BringStepsIntoView()
    {
        DependencyObject? parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(this);
        while (parent is not null and not ScrollViewer) parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent);
        bool fits = parent is not ScrollViewer viewer || Root.ActualHeight <= viewer.ViewportHeight;
        Root.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = fits ? double.NaN : 0 });
    }

    private async void SaveRequest_Click(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is not { } licensing) return;
        string label = LabelProvider?.Invoke()?.Trim() ?? "";
        string? path = LicenseUi.PickSaveFile("Save request file", LicenseUi.FileStem(label.Length > 0 ? label : Environment.MachineName, "computer") + ".fsreq",
                                              "Request file", ".fsreq");
        if (path is null) return;
        var outcome = await LicenseUi.WhileBusyAsync(SaveRequestButton, "Saving…", () => licensing.SaveRequestFileAsync(path, label));
        RequestResult.Text = outcome.Message.Text;
        RequestResult.Visibility = Visibility.Visible;
    }

    private void CopyPortal_Click(object sender, RoutedEventArgs e) => LicenseUi.CopyText(StudioLicenseTexts.PortalUrl);

    private async void LoadLicense_Click(object sender, RoutedEventArgs e)
    {
        if (LicensingService.Current is not { } licensing) return;
        string? path = LicenseUi.PickLicenseFile();
        if (path is null) return;
        bool forAllUsers = ForAllUsersBox.IsChecked == true;
        var outcome = await LicenseUi.WhileBusyAsync(LoadLicenseButton, "Loading…", () => licensing.LoadLicenseFileAsync(path, forAllUsers));
        LoadResult.Text = outcome.Message.Text;
        LoadResult.Visibility = Visibility.Visible;
    }
}
