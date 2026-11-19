// FilmSense SDK example 2: Measurement.
//   • connect to an instrument (or to the simulated one, to try everything without hardware)
//   • live alignment: the spot on a target, with the X / Y offsets and what to do
//   • Calibrate: System Calibration as one action; this page is its guide (the prompt, the alignment, the progress)
//   • Measure: the data, analyzed at once with the AI fit (structure, thickness, error bars); save the data
using FilmSense.Sdk;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage.Pickers;

namespace MeasurementExample;

public sealed class MeasurementPage : UserControl, ICalibrationGuide
{
    private Instrument? _instrument;
    private Measurement? _data;
    private CancellationTokenSource? _work;   // the running alignment or calibration

    private readonly TextBox _address = new() { Text = "169.254.1.1", Width = 160 };
    private readonly TextBlock _info = new() { Text = "Not connected.", Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
    private readonly Button _connect = new() { Content = "Connect" }, _simulated = new() { Content = "Simulated instrument" };
    private readonly Button _align = new() { Content = "Align", MinWidth = 100 }, _calibrate = new() { Content = "Calibrate…", MinWidth = 100 };
    private readonly Button _measure = new() { Content = "Measure", MinWidth = 100 }, _save = new() { Content = "Save data…" };
    private readonly TextBox _acq = new() { Text = "0", Width = 60 };
    private readonly Canvas _target = new() { Width = 150, Height = 150 };
    private readonly Ellipse _dot = new() { Width = 12, Height = 12 };
    private readonly TextBlock _alignText = new() { TextWrapping = TextWrapping.Wrap, Width = 260 };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Width = 260, Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _results = new() { Spacing = 2 };
    private static readonly FontFamily Mono = new(OperatingSystem.IsWindows() ? "Consolas" : "Menlo");
    private const double TargetRange = 0.1;   // the target shows offsets up to ±0.1

    public MeasurementPage()
    {
        _connect.Click += async (_, _) => await ConnectAsync(simulated: false);
        _simulated.Click += async (_, _) => await ConnectAsync(simulated: true);
        _align.Click += (_, _) => ToggleAlignment();
        _calibrate.Click += async (_, _) => await CalibrateAsync();
        _measure.Click += async (_, _) => await MeasureAsync();
        _save.Click += async (_, _) => await SaveDataAsync();
        DrawTarget();
        Content = Layout();
        EnableButtons();
    }

    // ---- connecting ------------------------------------------------------------------------------------------------------

    public async Task ConnectAsync(bool simulated)
    {
        await Run("Connecting…", async () =>
        {
            if (_instrument != null) await _instrument.DisposeAsync();
            _instrument = null;
            EnableButtons();
            _instrument = simulated
                ? await Instrument.ConnectSimulatedAsync(SimulatedSample())   // its stage holds this sample
                : await Instrument.ConnectAsync(_address.Text.Trim());
            _instrument.Disconnected += (_, _) => DispatcherQueue.TryEnqueue(() => { _info.Text = "The connection was lost."; EnableButtons(); });
            var i = _instrument.Info;
            _info.Text = $"{i.Model} · serial {i.SerialNumber} · firmware {i.Firmware} · {i.Leds} LEDs at {i.NominalAngle:0.#}°" + (i.IsSimulated ? " · simulated" : "");
            Status(i.CanCalibrate ? "Connected. Align the sample, then measure; calibrate when needed." : "Connected. (Alignment and calibration from software need firmware 9.x.)");
        });
    }

    /// <summary>The simulated instrument's sample: a 250 nm silicon nitride film on silicon.</summary>
    private static FilmModel SimulatedSample()
    {
        var m = FilmModel.Create("Si");
        m.AddLayer(Material.Library("SiO2 (Native - Herzinger)"), 1.5);
        m.AddLayer(Material.Cauchy(1.95, 0.012), 250);
        return m;
    }

    // ---- alignment --------------------------------------------------------------------------------------------------------

    public void ToggleAlignment()
    {
        if (_work != null) { _work.Cancel(); return; }   // Stop
        _ = AlignAsync();
    }

    private async Task AlignAsync()
    {
        _work = new CancellationTokenSource();
        _align.Content = "Stop";
        EnableButtons();
        try
        {
            await foreach (var r in _instrument!.WatchAlignmentAsync(_work.Token)) ShowAlignment(r);
        }
        catch (Exception ex) { Status(ex.Message, error: true); }
        finally
        {
            _work = null;
            _align.Content = "Align";
            EnableButtons();
        }
    }

    /// <summary>A reading on the target: the dot (green inside the ±0.02 ring) and the advice.</summary>
    public void ShowAlignment(AlignmentReading r)
    {
        double half = _target.Width / 2, k = half / TargetRange;
        Canvas.SetLeft(_dot, half + Math.Clamp(r.X, -TargetRange, TargetRange) * k - _dot.Width / 2);
        Canvas.SetTop(_dot, half - Math.Clamp(r.Y, -TargetRange, TargetRange) * k - _dot.Height / 2);
        _dot.Fill = new SolidColorBrush(r.IsAligned ? Colors.LimeGreen : Colors.Orange);
        _alignText.Text = $"X {r.X:+0.000;-0.000}   Y {r.Y:+0.000;-0.000}   signal {r.Intensity:0.0}\n{r.Advice}";
    }

    private void DrawTarget()
    {
        double half = _target.Width / 2, k = half / TargetRange;
        Ellipse Ring(double radius, Brush stroke, double thickness)
        {
            var e = new Ellipse { Width = 2 * radius, Height = 2 * radius, Stroke = stroke, StrokeThickness = thickness };
            Canvas.SetLeft(e, half - radius);
            Canvas.SetTop(e, half - radius);
            return e;
        }
        var faint = new SolidColorBrush(Windows.UI.Color.FromArgb(70, 255, 255, 255));
        _target.Children.Add(Ring(half - 1, faint, 1));
        _target.Children.Add(Ring(AlignmentReading.Tolerance * k, new SolidColorBrush(Colors.LimeGreen), 2));   // ±0.02
        _target.Children.Add(new Line { X1 = 0, Y1 = half, X2 = 2 * half, Y2 = half, Stroke = faint });
        _target.Children.Add(new Line { X1 = half, Y1 = 0, X2 = half, Y2 = 2 * half, Stroke = faint });
        _dot.Fill = new SolidColorBrush(Colors.Gray);
        Canvas.SetLeft(_dot, half - 6);
        Canvas.SetTop(_dot, half - 6);
        _target.Children.Add(_dot);
        _alignText.Text = "Align shows where the spot falls; adjust the stage until the dot is inside the green ring.";
    }

    // ---- calibration: one action; this page answers its prompts -----------------------------------------------------------

    public async Task CalibrateAsync()
    {
        if (_work != null) { _work.Cancel(); return; }   // Cancel a running calibration
        _work = new CancellationTokenSource();
        _calibrate.Content = "Cancel";
        _progress.Value = 0;
        EnableButtons();
        try
        {
            var result = await _instrument!.CalibrateAsync(this, _work.Token);
            Status(result.Succeeded ? $"{result.Message} RMSE {result.Rmse:0.000}, off-sample {result.OffSampleRmse:0.000}." : result.Message, error: !result.Succeeded && !result.Cancelled);
        }
        catch (Exception ex) { Status(ex.Message, error: true); }
        finally
        {
            _work = null;
            _calibrate.Content = "Calibrate…";
            _progress.Visibility = Visibility.Collapsed;
            EnableButtons();
        }
    }

    /// <summary>The calibration's prompt (load the calibration wafer), as a dialog.</summary>
    public async Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken)
    {
        var dialog = new ContentDialog
        {
            Title = title, PrimaryButtonText = "Continue", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, XamlRoot = XamlRoot,
        };
        Status("Calibration: load the calibration wafer.");
        bool ok = await dialog.ShowAsync() == ContentDialogResult.Primary;
        if (ok) Status("Calibration: align the wafer; it goes on by itself once aligned.");
        return ok;
    }

    public void ShowProgress(CalibrationProgress p)
    {
        _progress.Visibility = Visibility.Visible;
        _progress.Value = p.Fraction;
        Status("Calibrating — don't touch the instrument or the wafer. " + p.Text);
    }

    // ---- measuring -------------------------------------------------------------------------------------------------------

    public async Task MeasureAsync()
    {
        await Run("Measuring…", async () =>
        {
            double acq = double.TryParse(_acq.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var a) ? a : 0;
            _data = await _instrument!.MeasureAsync(acq);

            // analyze at once: the AI fit finds the structure and thickness, a fit then gives the error bars
            var data = _data;
            Status("Analyzing…");
            var ai = await Task.Run(() => AiFitting.Run(data, "si"));
            var fit = await Task.Run(() => Fitting.Fit(ai.Model, data));

            _results.Children.Clear();
            var (n, c, s) = _data.Ncs();
            Line($"{"λ (nm)",8} {"N",10} {"C",10} {"S",10}", 0.6);
            for (int i = 0; i < _data.Wavelengths.Count; i++) Line($"{_data.Wavelengths[i],8:0.0} {n[i],10:0.00000} {c[i],10:0.00000} {s[i],10:0.00000}");
            Line("");
            Line($"AI fit: {ai.Structure}, {ai.Thickness} · RMSE {fit.Rmse:0.000}", 0.8);
            foreach (var p in fit.Parameters) Line($"  {p.Key,-18} {p.Value,10:G6} ± {p.Error:G3} {p.Unit}");
            Status($"Measured at {DateTime.Now:T}.");
        });
    }

    private void Line(string text, double opacity = 1) =>
        _results.Children.Add(new TextBlock { Text = text, FontFamily = Mono, FontSize = 12, Opacity = opacity });

    private async Task SaveDataAsync()
    {
        if (_data == null) return;
        var picker = new FileSavePicker { SuggestedFileName = $"measurement {DateTime.Now:yyyy-MM-dd HHmm}" };
        picker.FileTypeChoices.Add("Film Sense data", new List<string> { ".fs" });
        if (await picker.PickSaveFileAsync() is { } file)
        {
            _data.Save(file.Path);   // FS Studio opens it
            Status($"Saved {file.Path}");
        }
    }

    // ---- layout and helpers ----------------------------------------------------------------------------------------------

    private FrameworkElement Layout()
    {
        StackPanel Row(params UIElement[] items)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var i in items) p.Children.Add(i);
            return p;
        }
        TextBlock Heading(string text) => new() { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) };

        var left = new StackPanel
        {
            Spacing = 10, Width = 420,
            Children =
            {
                Heading("Instrument"),
                Row(_address, _connect, _simulated),
                _info,
                Heading("Align and calibrate"),
                Row(_align, _calibrate),
                Row(_target, new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { _alignText, _progress } }),
                Heading("Measure"),
                Row(_measure, new TextBlock { Text = "acquisition (s, 0 = instrument's)", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 }, _acq),
                _save,
                _status,
            },
        };
        var grid = new Grid { Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"], Padding = new Thickness(20, 12, 20, 40), ColumnSpacing = 32 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(left);
        var right = new StackPanel { Spacing = 6, Children = { Heading("Data"), _results } };
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return new ScrollViewer { Content = grid };
    }

    private void EnableButtons()
    {
        bool connected = _instrument?.IsConnected == true, working = _work != null;
        _connect.IsEnabled = _simulated.IsEnabled = !working;
        _align.IsEnabled = connected && _instrument!.Info.CanAlign && (!working || _align.Content as string == "Stop");
        _calibrate.IsEnabled = connected && _instrument!.Info.CanCalibrate && (!working || _calibrate.Content as string == "Cancel");
        _measure.IsEnabled = connected && !working;
        _save.IsEnabled = _data != null;
    }

    private async Task Run(string text, Func<Task> work)
    {
        Status(text);
        _measure.IsEnabled = _connect.IsEnabled = _simulated.IsEnabled = false;
        try { await work(); }
        catch (Exception ex) { Status(ex.Message, error: true); }
        finally { EnableButtons(); }
    }

    private void Status(string text, bool error = false)
    {
        _status.Text = text;
        _status.Foreground = error ? new SolidColorBrush(Colors.IndianRed) : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
    }
}
