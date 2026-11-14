using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views;

/// <summary>
/// Technician-only Factory Setup screen (shown in the app nav rail while Options → Factory
/// Setup mode is enabled — password-gated). A sub-dashboard: a compact icon rail of production
/// tools hosting the selected tool's UserControl. Each tool owns its hardware only while
/// displayed (Loaded/Unloaded). First tool: Wavelength Calibration.
/// </summary>
public sealed partial class FactorySetupPage : Page
{
    public FactorySetupPage()
    {
        InitializeComponent();
        ShowSelectedTool();
    }

    private void ToolNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        => ShowSelectedTool();

    private void ShowSelectedTool()
    {
        // IsSelected="True" raises SelectionChanged DURING InitializeComponent, before ToolHost
        // is constructed — the ctor's explicit call covers that initial state.
        if (ToolHost == null || ToolNav == null) return;

        string tag = (ToolNav.SelectedItem as NavigationViewItem)?.Tag as string ?? "wavelengthcal";
        switch (tag)
        {
            case "instrument":
                ToolTitle.Text = "Instrument (FS-API)";
                ToolHost.Content = new Panels.InstrumentApiView();
                break;
            case "productionhistory":
                ToolTitle.Text = "Production History";
                ToolHost.Content = new Panels.ProductionHistoryView();
                break;
            default:   // "wavelengthcal" — future tools add cases + nav items
                ToolTitle.Text = "Wavelength Calibration";
                ToolHost.Content = new Panels.WavelengthCalibrationView();
                break;
        }
    }
}
