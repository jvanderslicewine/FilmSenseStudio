using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Controls;

/// <summary>
/// Live alignment graphic (zoomed bullseye, signal bar, X/Y + signal readouts) bound to a
/// <see cref="ViewModels.MeasurementViewModel"/>. Used by the alignment pop-ups and the setup wizard.
/// </summary>
public sealed partial class AlignmentMonitorControl : UserControl
{
    public AlignmentMonitorControl() => InitializeComponent();

    public static readonly DependencyProperty ShowAlignButtonProperty = DependencyProperty.Register(
        nameof(ShowAlignButton), typeof(bool), typeof(AlignmentMonitorControl), new PropertyMetadata(true));

    /// <summary>Shows the Live Align / Stop Align toggle. Pop-ups that start alignment themselves hide it.</summary>
    public bool ShowAlignButton
    {
        get => (bool)GetValue(ShowAlignButtonProperty);
        set => SetValue(ShowAlignButtonProperty, value);
    }

    public static readonly DependencyProperty ShowReadoutsProperty = DependencyProperty.Register(
        nameof(ShowReadouts), typeof(bool), typeof(AlignmentMonitorControl), new PropertyMetadata(true));

    /// <summary>Shows the text column (X/Y, angle detector, signal). The Signal Display shows those above the target
    /// instead: without the column the control keeps one size, so it scales steadily to fill its space.</summary>
    public bool ShowReadouts
    {
        get => (bool)GetValue(ShowReadoutsProperty);
        set => SetValue(ShowReadoutsProperty, value);
    }

    /// <summary>Tap the signal bar: the maximum line restarts.</summary>
    private void SignalBar_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
        => (DataContext as ViewModels.MeasurementViewModel)?.ResetSignalPeak();
}
