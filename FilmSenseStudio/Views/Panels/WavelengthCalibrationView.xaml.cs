#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Data;
using FilmSenseStudio.Production;
using FilmSenseStudio.Services;
using FilmSenseStudio.Services.StellarNet;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

using static ProductionTables;

/// <summary>
/// Factory Setup → Wavelength Calibration tool. The ViewModel owns the StellarNet spectrometer
/// and all sequencing; this code-behind only renders plot updates and shows the hard-error
/// dialog. The spectrometer is opened when the view loads and disposed when it unloads — the
/// hardware never outlives the visible tool.
/// </summary>
public sealed partial class WavelengthCalibrationView : UserControl
{
    private readonly WavelengthCalibrationViewModel _vm = new();
    private bool _errorDialogOpen;

    // Which spectrum-plot curves the technician has hidden (by legend click), kept STATIC so the
    // choice survives leaving and returning to Factory Setup — the view (and its ScatterPlot) is
    // recreated on every navigation, which would otherwise un-hide everything. Mirrors the VM's
    // static persistence of the completed cal and the loaded comparison cal.
    private static readonly HashSet<string> _hiddenSpectrumSeries = new();

    public WavelengthCalibrationView()
    {
        InitializeComponent();
        DataContext = _vm;

        _vm.PlotUpdate += OnPlotUpdate;
        _vm.HardwareError += OnHardwareError;
        _vm.SendCompleted += OnSendCompleted;
        _vm.ConfirmAsync = ShowConfirmAsync;   // "remove the light source" prompt for scope background
        _vm.ReviewSimulatedAsync = ReviewSimulatedAsync;   // after Simulate…: set each unit's pinhole, add to history

        // Results (with the production check) re-render when the results or their check change — the check
        // follows the production history and the alarm settings (Factory Setup ▸ Production History) live.
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WavelengthCalibrationViewModel.CalCheck)) RenderResults();
        };
        _vm.Results.CollectionChanged += (_, _) => RenderResults();
        RenderResults();

        // Record legend hide/show so it persists across navigation (the plot also toggles itself —
        // we do NOT set Handled). Re-applied to the fresh plot on Load.
        SpectrumPlot.LegendItemToggled += (_, e) =>
        {
            if (e.WillHide) _hiddenSpectrumSeries.Add(e.SeriesName);
            else _hiddenSpectrumSeries.Remove(e.SeriesName);
        };

        // async void event handlers must never let an exception escape (dispatcher UnhandledException).
        Loaded += async (_, _) =>
        {
            // Restore the hidden-curve choice into this freshly-created plot BEFORE frames arrive
            // (SetSeriesHidden pre-loads the plot's set, so matching series are filtered on arrival).
            foreach (var name in _hiddenSpectrumSeries) SpectrumPlot.SetSeriesHidden(name, true);

            try { await _vm.InitializeAsync(); }
            catch (Exception ex) { AppLog.Error("Wavelength calibration InitializeAsync failed", ex); }
        };
        Unloaded += async (_, _) =>
        {
            try { await _vm.CleanupAsync(); }
            catch (Exception ex) { AppLog.Error("Wavelength calibration CleanupAsync failed", ex); }
        };
    }

    private void OnPlotUpdate(List<PlotSeries> series, string xLabel, string title)
    {
        ApplyStickyYScale(series);
        SpectrumPlot.SetSeriesAndRedraw(series, xLabel, title);
    }

    /// <summary>Confirmation for the VM (e.g. "remove the light source" before a scope background
    /// capture, "Send anyway", "Add to history"). Returns true on the primary button.</summary>
    private async System.Threading.Tasks.Task<bool> ShowConfirmAsync(string title, string message, string? primaryText, string? closeText = null)
    {
        if (XamlRoot == null) return false;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 480 },
            PrimaryButtonText = primaryText ?? "OK",
            CloseButtonText = closeText ?? (primaryText == null ? "Cancel" : "Not now"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }


    /// <summary>After Simulate…: every fitted recording (system, recorded date, type from the LEDs lit) with
    /// a pinhole choice per unit. Returns true (Add to history) with the chosen pinholes set on the records.</summary>
    private async System.Threading.Tasks.Task<bool> ReviewSimulatedAsync(List<ProductionRecord> records, string? note)
    {
        if (XamlRoot == null) return false;
        var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Fitted {records.Count} recorded calibration(s) with the production fit method (mixing held at 1.5). " +
                   "The type comes from the LEDs lit in each recording; set each unit's pinhole, then add them to the " +
                   "production history. Choose Not now to only preview.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap,
        });
        if (note != null)
            panel.Children.Add(new TextBlock { Text = note, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("SystemFillColorCautionBrush") });

        var grid = new Grid { ColumnSpacing = 14, RowSpacing = 4 };
        foreach (var _ in Enumerable.Range(0, 4)) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r <= records.Count; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string[] headers = { "System", "Recorded", "Type", "Pinhole" };
        for (int c = 0; c < headers.Length; c++) grid.Children.Add(Cell(headers[c], c, 0, header: true));
        string[] pinholes = { WavelengthCalibrationViewModel.StandardPinhole, WavelengthCalibrationViewModel.SmallPinhole };
        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            foreach (var (text, col) in new[] { (rec.Unit, 0), (rec.Date.ToString("yyyy-MM-dd"), 1), (rec.InstrumentType, 2) })
            {
                var t = Cell(text, col, i + 1);
                t.VerticalAlignment = VerticalAlignment.Center;
                grid.Children.Add(t);
            }
            var pin = new ComboBox { FontSize = 12, MinWidth = 100, ItemsSource = pinholes, SelectedItem = rec.Pinhole ?? pinholes[0] };
            pin.SelectionChanged += (_, _) => rec.Pinhole = pin.SelectedItem as string;
            Grid.SetColumn(pin, 3); Grid.SetRow(pin, i + 1);
            grid.Children.Add(pin);
        }
        panel.Children.Add(new ScrollViewer { Content = grid, MaxHeight = 320 });

        var dialog = new ContentDialog
        {
            Title = "Add to production history?",
            Content = panel,
            PrimaryButtonText = "Add to history",
            CloseButtonText = "Not now",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // ---- sticky Y scale ---------------------------------------------------
    // Per-frame autoscale would make the axis jump with every noise/LED flicker. Instead the
    // Y range is HELD: top = nice ceiling with 25% headroom above the tallest peak seen,
    // expanding immediately when data exceeds it, shrinking only after the signal has stayed
    // below half the range for ~20 consecutive frames (a real change, e.g. shorter integration —
    // not a flicker). Bottom is pinned at 0 (counts are non-negative; sub-zero baseline noise
    // after background subtraction just clips at the axis).

    private double _yTop = double.NaN;
    private int _yShrinkStreak;

    private void ApplyStickyYScale(List<PlotSeries> series)
    {
        // A manual scale from the plot's Custom Scale dialog outranks the auto-scaler: it stays
        // exactly where the user pinned it until they clear the boxes back to auto.
        if (SpectrumPlot.UserPrimaryYScaleActive) return;

        double peak = double.NegativeInfinity;
        foreach (var s in series)
            foreach (double v in s.Y)
                if (double.IsFinite(v) && v > peak) peak = v;

        if (!double.IsFinite(peak) || peak <= 0) return;

        double target = NiceCeil(peak * 1.25);
        if (!double.IsFinite(_yTop) || target > _yTop)
        {
            _yTop = target;             // expand instantly (saturation must be visible)
            _yShrinkStreak = 0;
        }
        else if (target <= _yTop * 0.5)
        {
            if (++_yShrinkStreak >= 20) // sustained drop: adopt the smaller range
            {
                _yTop = target;
                _yShrinkStreak = 0;
            }
        }
        else
        {
            _yShrinkStreak = 0;
        }

        SpectrumPlot.PrimaryYAxisMinOverride = 0;
        SpectrumPlot.PrimaryYAxisMaxOverride = _yTop;
    }

    /// <summary>Smallest 1/2/5 × 10^k value ≥ v (keeps the axis top on a "nice" number).</summary>
    private static double NiceCeil(double v)
    {
        double mag = Math.Pow(10, Math.Floor(Math.Log10(v)));
        double m = v / mag;
        double nice = m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10;
        return nice * mag;
    }

    /// <summary>TEMPORARY bring-up aid (planned for removal): pick a Spectra.txt recorded by the
    /// OLD wavelength-cal tool, replay it through our fitter, and show the comparison against the
    /// recorded results (the VM does the parsing/fitting; companion files are auto-detected in
    /// the same folder).</summary>
    private async void VerifyRecordedCal_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try
        {
            IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            string start = Services.LastFolder.Path
                ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);
            var files = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Open a recorded Spectra.txt (legacy wavelength-cal tool)", ".txt");
            if (files.Length == 0) return;
            Services.LastFolder.Note(files[0]);

            string? report = await _vm.VerifyRecordedCalAsync(files[0]);
            if (report == null) return;   // failure reason is in StatusText
            await ShowCopyableReportAsync("Recorded cal vs our fit (tab-delimited — Copy, then paste into Excel)", report);
        }
        catch (Exception dlgEx)
        {
            Services.AppLog.Error("Wavelength calibration: verify-recorded-cal UI failed", dlgEx);
        }
        finally
        {
            _vm.ResumeLiveAfterVerify();
        }
    }

    /// <summary>TEMPORARY comparison aid: pick a previous cal's parameter file; the VM overlays
    /// its LED curves on the plot for visual comparison.</summary>
    private void LoadPreviousCal_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try
        {
            IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            string start = Services.LastFolder.Path
                ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);

            var picked = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start,
                "Load previous cal — pick a parameter file (WvlCal.txt / WvlCal nc.txt / WvlCalData.txt)", ".txt");
            if (picked.Length == 0) return;
            Services.LastFolder.Note(picked[0]);

            _vm.LoadPreviousCal(picked[0]);   // outcome lands in StatusText + the plot
        }
        catch (Exception dlgEx)
        {
            Services.AppLog.Error("Wavelength calibration: load previous cal UI failed", dlgEx);
        }
    }

    private async System.Threading.Tasks.Task ShowCopyableReportAsync(string title, string report)
    {
        if (XamlRoot == null) return;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
                MaxHeight = 520,
                Content = new TextBlock
                {
                    Text = report,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                    FontSize = 12,
                    IsTextSelectionEnabled = true,
                },
            },
            PrimaryButtonText = "Copy",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;   // copying keeps the dialog open
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(report);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        };
        await dialog.ShowAsync();
    }

    /// <summary>Copies the results table (all columns, including Fit Diff) to the clipboard as tab-separated
    /// text — the table itself isn't written to a cal file (the files store err = FitDiff/1000), so this is
    /// how the technician captures the on-screen table verbatim.</summary>
    private void CopyResults_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        var rows = _vm.Results;
        if (rows == null || rows.Count == 0) return;

        // No spaces inside any field: some paste targets split on whitespace (tabs AND spaces), which would
        // break "LED 1" / "P (nm)" / "Fit Diff" into extra columns and shift the whole table. Tab-only fields
        // paste one-column-per-tab everywhere.
        var sb = new System.Text.StringBuilder();
        sb.Append("LED\tP(nm)\tW\tE_L\tE_R\tE_L2\tE_R2\tS\tFitDiff\r\n");
        foreach (var r in rows)
            sb.Append(r.Label.Replace(" ", "")).Append('\t')      // "LED1", "LED2", …
              .Append(r.PText).Append('\t').Append(r.WText).Append('\t')
              .Append(r.ELText).Append('\t').Append(r.ERText).Append('\t')
              .Append(r.EL2Text).Append('\t').Append(r.ER2Text).Append('\t')
              .Append(r.SText).Append('\t').Append(r.FitDiffText).Append("\r\n");

        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage
        {
            RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy,
        };
        dp.SetText(sb.ToString());
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
    }

    // ---- Results ---------------------------------------------------------------------------------------

    /// <summary>The Results table with the production check folded in: every value is compared with the
    /// other units' production calibrations — out-of-limit values are bold red, and hovering a value shows
    /// the production average and allowed range. The green / red result line sits under the table.</summary>
    private void RenderResults()
    {
        var check = _vm.CalCheck;
        // The tab label flags an out-of-limit calibration even while the history tab is showing.
        ResultsTab.Text = check is { AnyOutside: true } ? "Results ⚠" : "Results";

        ResultsContent.Children.Clear();
        var rows = _vm.Results;
        string[][] text = rows.Select(r => new[] { r.PText, r.WText, r.ELText, r.ERText, r.EL2Text, r.ER2Text, r.SText, r.FitDiffText }).ToArray();
        var grid = LedTable(rows.Count, (led, k) => text[led][k], check);

        // Fit status icon (fit warning) per LED.
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        for (int i = 0; i < rows.Count; i++)
        {
            var status = new FontIcon { Glyph = rows[i].StatusGlyph, FontSize = 12 };
            ToolTipService.SetToolTip(status, rows[i].StatusTip);
            Grid.SetColumn(status, LedTableWidths.Length); Grid.SetRow(status, i + 1);
            grid.Children.Add(status);
        }
        ResultsContent.Children.Add(grid);
        if (check == null) return;

        // The result line: green when every value is in range, red when any is out.
        bool anyWithin = check.Cells.Any(c => c.State == ProductionCheck.CheckState.Within);
        ResultsContent.Children.Add(new TextBlock
        {
            Text = check.Summary + (check.AnyOutside ? "" : anyWithin ? " ✓" : ""),
            FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = check.AnyOutside ? ThemeBrush("SystemFillColorCriticalBrush")
                : anyWithin ? ThemeBrush("SystemFillColorSuccessBrush") : ThemeBrush("TextFillColorSecondaryBrush"),
        });

        // An FS-4 checked against the FS-8 seed says so.
        if (check.IsSeed)
            ResultsContent.Children.Add(new TextBlock
            {
                Text = $"Note: FS-8 data is currently used for the production history until " +
                       $"{ProductionCheck.OwnHistoryMinimum} FS-4s have been tested.",
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
                Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
            });
    }

    /// <summary>Simulate…: choose units (each unit's recorded Spectra.txt in the run-file folder) — or
    /// browse for a single file — then refit them with the current fit settings.</summary>
    private async void SimulateCalibration_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (XamlRoot == null) return;
            var panel = new StackPanel { Spacing = 6, MinWidth = 440 };
            var folderText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            var list = new StackPanel { Spacing = 0 };
            var checks = new List<(string Path, CheckBox Box)>();

            void Populate()
            {
                folderText.Text = $"Recorded spectra in: {_vm.ArchiveRoot}";
                list.Children.Clear();
                checks.Clear();
                if (System.IO.Directory.Exists(_vm.ArchiveRoot))
                {
                    foreach (var dir in System.IO.Directory.GetDirectories(_vm.ArchiveRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        // The unit's newest run (date-stamped run folder, or older runs in the unit folder).
                        if (WvlCalArchive.LatestSpectra(dir) is not { } spectra) continue;
                        var cb = new CheckBox
                        {
                            Content = $"{System.IO.Path.GetFileName(dir)}   (recorded {System.IO.File.GetLastWriteTime(spectra):yyyy-MM-dd})",
                        };
                        checks.Add((spectra, cb));
                        list.Children.Add(cb);
                    }
                }
                if (checks.Count == 0)
                    list.Children.Add(new TextBlock
                    {
                        Text = "No unit folders with a Spectra.txt here — Change… to the folder holding them (e.g. the factory 'Wavelength Cal' folder).",
                        FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                    });
            }

            var change = new Button { Content = "Change folder…", Padding = new Thickness(8, 2, 8, 2), FontSize = 12 };
            change.Click += async (_, _) =>
            {
                if (await PickFolderAsync() is { } p) { _vm.ArchiveRoot = p; Populate(); }
            };
            var all = new Button { Content = "Select all", Padding = new Thickness(8, 2, 8, 2), FontSize = 12 };
            all.Click += (_, _) => { foreach (var c in checks) c.Box.IsChecked = true; };

            panel.Children.Add(new TextBlock
            {
                Text = "Each unit's last recorded calibration spectra are refit with the production fit method (mixing terms held at 1.5). " +
                       "Any unit can be used — the refit applies the production fit even to spectra recorded by the old tool.",
                FontSize = 12, TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(folderText);
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { change, all } });
            panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 300 });
            Populate();

            var dialog = new ContentDialog
            {
                Title = "Simulate calibrations",
                Content = panel,
                PrimaryButtonText = "Simulate selected",
                SecondaryButtonText = "Browse for a file…",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            var result = await dialog.ShowAsync();

            List<string> files;
            if (result == ContentDialogResult.Primary)
                files = checks.Where(c => c.Box.IsChecked == true).Select(c => c.Path).ToList();
            else if (result == ContentDialogResult.Secondary)
            {
                IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                string start = System.IO.Directory.Exists(_vm.ArchiveRoot) ? _vm.ArchiveRoot
                    : System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);
                files = Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start,
                    "Simulate a calibration — pick a recorded Spectra.txt", ".txt").ToList();
            }
            else return;
            if (files.Count == 0) return;

            await _vm.SimulateCalibrationsAsync(files);
        }
        catch (Exception ex)
        {
            AppLog.Error("Wavelength calibration: simulate UI failed", ex);
        }
    }

    private async System.Threading.Tasks.Task<string?> PickFolderAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        if (App.MainWindow is { } w)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(w));
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    /// <summary>Explicit verification after "Send to instrument": a factory-critical write gets a
    /// dialog stating plainly whether the instrument stored the calibration, not just a status line.</summary>
    private async void OnSendCompleted(bool ok, string message)
    {
        if (XamlRoot == null) return;
        try
        {
            var dialog = new ContentDialog
            {
                Title = ok ? "Calibration written to instrument" : "Calibration NOT written",
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    MaxWidth = 460,
                },
                CloseButtonText = "OK",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            };
            await dialog.ShowAsync();
        }
        catch (Exception dlgEx)
        {
            AppLog.Error("Wavelength calibration send-verification dialog failed", dlgEx);
        }
    }

    /// <summary>Hard spectrometer failure: full remedy text + Retry. There is deliberately no
    /// "continue in simulation" path — the tool either works against real hardware or it doesn't.</summary>
    private async void OnHardwareError(StellarNetException ex)
    {
        if (_errorDialogOpen || XamlRoot == null) return;   // one dialog at a time
        _errorDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = "Spectrometer not available",
                Content = new TextBlock
                {
                    Text = ex.UserMessage,
                    TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                    MaxWidth = 460,
                },
                PrimaryButtonText = "Retry",
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                await _vm.OpenSpectrometerAsync();
            }
        }
        catch (Exception dlgEx)
        {
            AppLog.Error("Wavelength calibration error dialog failed", dlgEx);
        }
        finally
        {
            _errorDialogOpen = false;
        }
    }
}
