#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// The selected layer's parameters, open under its row in the Analysis panel's stack (DataContext: the layer's row).
/// What its controls do is the <see cref="AnalysisPanel"/>'s (dialogs, coupling, oscillators, the model): each event
/// goes to the panel this view sits in.
/// </summary>
public sealed partial class LayerEditorView : UserControl
{
    private AnalysisPanel? _host;

    public LayerEditorView()
    {
        InitializeComponent();
    }

    /// <summary>The Analysis panel this view is in.</summary>
    private AnalysisPanel? Host
    {
        get
        {
            if (_host is not null) return _host;
            for (DependencyObject? d = this; d is not null; d = VisualTreeHelper.GetParent(d))
                if (d is AnalysisPanel panel) return _host = panel;
            return null;
        }
    }

    private void LayerEditor_KeyDown(object sender, KeyRoutedEventArgs e) => Host?.LayerEditor_KeyDown(sender, e);
    private void LayerEditor_Loaded(object sender, RoutedEventArgs e) => Host?.LayerEditor_Loaded(sender, e);
    private void RoughApproachCombo_Loaded(object sender, RoutedEventArgs e) => Host?.RoughApproachCombo_Loaded(sender, e);
    private void RoughApproach_SelectionChanged(object sender, SelectionChangedEventArgs e) => Host?.RoughApproach_SelectionChanged(sender, e);
    private void GroupCollapse_Click(object sender, RoutedEventArgs e) => Host?.GroupCollapse_Click(sender, e);
    private void ArmHeader_Click(object sender, RoutedEventArgs e) => Host?.ArmHeader_Click(sender, e);
    private void ArmHeader_ContextRequested(UIElement sender, ContextRequestedEventArgs e) => Host?.ArmHeader_ContextRequested(sender, e);
    private void OscillatorEye_Click(object sender, RoutedEventArgs e) => Host?.OscillatorEye_Click(sender, e);
    private void OscillatorDelete_Click(object sender, RoutedEventArgs e) => Host?.OscillatorDelete_Click(sender, e);
    private void AddOscillator_Click(object sender, RoutedEventArgs e) => Host?.AddOscillator_Click(sender, e);
    private void GradientPlotProfile_Click(object sender, RoutedEventArgs e) => Host?.GradientPlotProfile_Click(sender, e);
    private void ParamCell_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (Host is { } host) host.ParamCell_Tapped(sender, e);
        else Services.AppLog.Warn("A parameter was tapped, but its Analysis panel could not be found.");
    }

    // A parameter is a plain tapped area: it lights up under the pointer, as a button would.
    private void ParamCell_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border b) b.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
    }

    private void ParamCell_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border b) b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void ParamCell_ContextRequested(UIElement sender, ContextRequestedEventArgs e) => Host?.ParamCell_ContextRequested(sender, e);
    private void ParamCell_Loaded(object sender, RoutedEventArgs e) => Host?.ParamCell_Loaded(sender, e);
    private void FitAllParams_Click(object sender, RoutedEventArgs e) => Host?.FitAllParams_Click(sender, e);
    private void EditOscillators_Click(object sender, RoutedEventArgs e) => Host?.EditOscillators_Click(sender, e);
}
