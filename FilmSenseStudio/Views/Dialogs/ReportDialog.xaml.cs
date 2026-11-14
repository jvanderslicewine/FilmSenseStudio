#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Analysis.Reporting;
using FilmSenseStudio.Controls;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// The Analysis Report: options on the left, a live preview on the right (the report page itself, in a WebView2),
/// and Save to PDF / HTML / per-point text. The report is built from copies; nothing in the analysis changes.
/// </summary>
public sealed partial class ReportDialog : ContentDialog
{
    private const string A4Key = "Report.A4";
    private const string FormatsKey = "Report.Formats";

    private readonly AnalysisSession _s = AppServices.Analysis;
    private readonly MapViewModel _mapVm = AppServices.Map;
    private readonly ReportOptions _defaults;
    private readonly DispatcherQueueTimer _debounce;
    private readonly List<(CheckBox Box, string Key)> _quantityBoxes = new();
    private readonly List<(CheckBox Box, int Index)> _layerBoxes = new();
    private List<int> _timeWlIndices = new();

    private bool _uiReady;
    private bool _webOk;
    private int _seq;
    private Task? _refresh;
    private string? _html;
    private ReportOptions? _builtOptions;

    /// <summary>Shows the report dialog, or a short message when no report can be made right now.</summary>
    public static async Task ShowForAsync(XamlRoot root)
    {
        var s = AppServices.Analysis;
        string? reason =
            s.IsSystemMode ? "The Analysis Report covers sample analyses; it is not available for a System Model analysis."
            : AppServices.Measurement.IsCapturing ? "Stop the measurement before creating a report."
            : (s.MeasuredData == null && s.Store.Count == 0 && s.CurrentMap == null) || s.Model?.Layers is not { Count: > 0 }
                ? "Load data and a model first."
            : null;
        if (reason != null)
        {
            await new ContentDialog { XamlRoot = root, Title = "Analysis Report", Content = reason, CloseButtonText = "OK" }.ShowAsync();
            return;
        }

        var dlg = new ReportDialog { XamlRoot = root };
        dlg.Resources["ContentDialogMaxWidth"] = 2000.0;
        dlg.Resources["ContentDialogMaxHeight"] = 2000.0;
        dlg.Root.Width = Math.Clamp(root.Size.Width - 120, 720, 1320);
        dlg.Root.Height = Math.Clamp(root.Size.Height - 230, 420, 900);
        await dlg.ShowAsync();
    }

    public ReportDialog()
    {
        InitializeComponent();
        _defaults = ReportDataBuilder.Defaults(_s, _mapVm);
        _debounce = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _debounce.Interval = TimeSpan.FromMilliseconds(450);
        _debounce.IsRepeating = false;
        _debounce.Tick += (_, _) => _refresh = RefreshAsync();

        InitOptions();
        PrimaryButtonClick += OnSave;
        SecondaryButtonClick += OnOpenInBrowser;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _webOk = ReportExporter.RuntimeAvailable;
        if (_webOk)
        {
            try
            {
                await Preview.EnsureCoreWebView2Async();
            }
            catch
            {
                _webOk = false;
            }
        }

        if (!_webOk)
        {
            Preview.Visibility = Visibility.Collapsed;
            PdfCheck.IsChecked = false;
            PdfCheck.IsEnabled = false;
            HtmlCheck.IsChecked = true;
            SetStatus("The preview and PDF need the Microsoft Edge WebView2 Runtime; HTML export still works.", busy: false);
        }

        _uiReady = true;
        _refresh = RefreshAsync();
    }

    // ---- Options ----------------------------------------------------------------

    private void InitOptions()
    {
        var o = _defaults;
        TitleBox.Text = o.Title;
        RawBox.SelectedIndex = (int)o.Raw;
        PageBox.SelectedIndex = LoadSetting(A4Key, false) ? 1 : 0;
        string formats = LoadSetting(FormatsKey, "pdf");
        PdfCheck.IsChecked = formats.Contains("pdf");
        HtmlCheck.IsChecked = formats.Contains("html");
        TxtCheck.IsChecked = formats.Contains("txt");
        MsaCheck.Visibility = _s.MsaHistory.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        switch (o.Kind)
        {
            case ReportKind.Single:
                KindText.Text = "Single measurement";
                RawBox.Header = "Raw data (spectrum)";
                break;

            case ReportKind.MultiSample:
                KindText.Text = $"Multi-sample analysis ({_s.Store.Count} datasets)";
                RawBox.Header = "Raw data (spectra)";
                break;

            case ReportKind.Map when _s.CurrentMap is { } map:
            {
                KindText.Text = map.IsLineScan ? $"Line scan, {map.Points.Count} points" : $"Map, {map.Points.Count} points";
                RawBox.Header = map.IsLineScan ? "Raw data along the scan" : "Raw-data map";
                OverviewCheck.Content = RawBox.Header;
                OverviewCheck.Visibility = Visibility.Visible;
                MapWlBox.Header = map.IsLineScan ? "Raw-data wavelength" : "Raw-data map wavelength";
                foreach (double w in map.Wavelengths) MapWlBox.Items.Add($"{w:0.#} nm");
                MapWlBox.SelectedIndex = Math.Clamp(o.MapWavelengthIndex, 0, Math.Max(0, map.Wavelengths.Length - 1));
                MapWlBox.Visibility = Visibility.Visible;
                for (int i = 0; i < map.Points.Count; i++)
                    PointBox.Items.Add($"{i + 1}   ({map.Points[i].X:0.##}, {map.Points[i].Y:0.##}) mm");
                PointBox.SelectedIndex = o.PointIndex;
                PointBox.Visibility = Visibility.Visible;
                QuantityExpander.Header = map.IsLineScan ? "Results along the scan" : "Results across the map";
                TxtCheck.Visibility = Visibility.Visible;
                break;
            }

            case ReportKind.Dynamic when _s.CurrentDynamic is { DynamicTimes: { } times } dyn:
            {
                KindText.Text = $"Dynamic data, {times.Length} time points";
                RawBox.Header = "Raw data vs time";
                OverviewCheck.Content = "Raw data vs time";
                OverviewCheck.Visibility = Visibility.Visible;
                for (int i = 0; i < times.Length; i++)
                    PointBox.Items.Add($"{i + 1}   t = {times[i]:0.##} s");
                PointBox.SelectedIndex = o.PointIndex;
                PointBox.Visibility = Visibility.Visible;
                QuantityExpander.Header = "Results vs time";
                TimeWlExpander.Visibility = Visibility.Visible;
                _timeWlIndices = Enumerable.Range(0, dyn.Wavelengths.Length).ToList();
                foreach (double w in dyn.Wavelengths) TimeWlList.Items.Add($"{w:0.#} nm");
                foreach (int i in o.TimeWavelengths) TimeWlList.SelectedItems.Add(TimeWlList.Items[i]);
                TxtCheck.Visibility = _s.DynamicFitResults != null ? Visibility.Visible : Visibility.Collapsed;
                break;
            }
        }

        var quantities = ReportDataBuilder.AvailableQuantities(_s, _mapVm, o.Kind);
        foreach (var (key, label, def) in quantities)
        {
            var box = new CheckBox { Content = label, IsChecked = def };
            box.Click += Option_Click;
            QuantityPanel.Children.Add(box);
            _quantityBoxes.Add((box, key));
        }

        QuantityExpander.Visibility = quantities.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var (index, label, def) in ReportDataBuilder.AvailableLayers(_s))
        {
            var box = new CheckBox { Content = label, IsChecked = def };
            box.Click += Option_Click;
            LayerPanel.Children.Add(box);
            _layerBoxes.Add((box, index));
        }
    }

    private ReportOptions ReadOptions()
    {
        var o = new ReportOptions
        {
            Kind = _defaults.Kind,
            Title = TitleBox.Text,
            Notes = NotesBox.Text,
            IncludeModel = ModelCheck.IsChecked == true,
            IncludeParameters = ParamsCheck.IsChecked == true,
            IncludeSpectrum = SpectrumCheck.IsChecked == true,
            IncludeOptical = OpticalCheck.IsChecked == true,
            IncludeRawOverview = OverviewCheck.IsChecked == true,
            IncludeMsa = MsaCheck.IsChecked == true,
            Raw = RawBox.SelectedIndex >= 0 ? (RawChannel)RawBox.SelectedIndex : _defaults.Raw,
            PointIndex = PointBox.SelectedIndex >= 0 ? PointBox.SelectedIndex : _defaults.PointIndex,
            MapWavelengthIndex = MapWlBox.SelectedIndex >= 0 ? MapWlBox.SelectedIndex : _defaults.MapWavelengthIndex,
            A4 = PageBox.SelectedIndex == 1,
        };
        o.OpticalLayers.AddRange(_layerBoxes.Where(b => b.Box.IsChecked == true).Select(b => b.Index));
        o.Quantities.AddRange(_quantityBoxes.Where(b => b.Box.IsChecked == true).Select(b => b.Key));
        foreach (var item in TimeWlList.SelectedItems)
        {
            int i = TimeWlList.Items.IndexOf(item);
            if (i >= 0 && i < _timeWlIndices.Count) o.TimeWavelengths.Add(_timeWlIndices[i]);
        }

        o.TimeWavelengths.Sort();
        return o;
    }

    private void Option_Click(object sender, RoutedEventArgs e) => ScheduleRefresh();

    private void Option_TextChanged(object sender, TextChangedEventArgs e) => ScheduleRefresh();

    private void Option_SelectionChanged(object sender, SelectionChangedEventArgs e) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        if (!_uiReady) return;
        _debounce.Stop();
        _debounce.Start();
    }

    // ---- Preview ------------------------------------------------------------------

    private async Task RefreshAsync()
    {
        int seq = ++_seq;
        var o = ReadOptions();
        SetStatus("Building the report...", busy: true);
        try
        {
            var build = await ReportDataBuilder.BuildAsync(_s, _mapVm, o);
            if (seq != _seq) return;

            for (int i = 0; i < build.Plots.Count; i++)
            {
                var (block, request) = build.Plots[i];
                block.Svg = await ScatterPlot.RenderSvgAsync(RenderHost, request);
                if (seq != _seq) return;
            }

            string html = ReportExporter.Html(build.Document);
            if (_webOk) await ReportExporter.ShowAsync(Preview, html);
            if (seq != _seq) return;

            _html = html;
            _builtOptions = o;
            SetStatus(null, busy: false);
        }
        catch (Exception ex)
        {
            if (seq != _seq) return;
            _html = null;
            _builtOptions = null;
            AppLog.Info($"Analysis Report: build failed: {ex}");
            SetStatus($"The report could not be built: {ex.Message}", busy: false);
        }
    }

    private void SetStatus(string? text, bool busy)
    {
        StatusText.Text = text ?? string.Empty;
        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyPanel.Visibility = busy || !string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
        IsPrimaryButtonEnabled = !busy;
        IsSecondaryButtonEnabled = !busy;
    }

    /// <summary>Waits for a pending (debounced or running) rebuild so Save writes what the options say.</summary>
    private async Task EnsureCurrentAsync()
    {
        if (_debounce.IsRunning)
        {
            _debounce.Stop();
            _refresh = RefreshAsync();
        }

        if (_refresh != null) await _refresh;
    }

    // ---- Save / open ------------------------------------------------------------------

    private async void OnSave(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // Saving keeps the dialog open (save another format, or adjust and save again).
        args.Cancel = true;
        var deferral = args.GetDeferral();
        try
        {
            bool pdf = PdfCheck.IsChecked == true && _webOk;
            bool html = HtmlCheck.IsChecked == true;
            bool txt = TxtCheck.IsChecked == true && TxtCheck.Visibility == Visibility.Visible;
            if (!pdf && !html && !txt)
            {
                SaveStatusText.Text = "Choose PDF, HTML or the per-point results.";
                return;
            }

            await EnsureCurrentAsync();
            if (_html == null || _builtOptions == null)
            {
                SaveStatusText.Text = "The report could not be built; see the message in the preview.";
                return;
            }

            IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            string start = LastFolder.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string stem = SafeFileName(string.IsNullOrWhiteSpace(_builtOptions.Title) ? "Analysis Report" : _builtOptions.Title);
            var filter = pdf ? ("PDF document", ".pdf") : html ? ("Web page", ".html") : ("Tab-separated text", ".txt");
            string? path = Tutorial.NativeOpenFileDialog.PickSaveFile(hwnd, start, "Save Analysis Report", stem, filter);
            if (path is null) return;
            LastFolder.Note(path);

            string basePath = Path.Combine(Path.GetDirectoryName(path) ?? start, Path.GetFileNameWithoutExtension(path));
            var saved = new List<string>();
            SetStatus("Saving...", busy: true);

            if (pdf)
            {
                string pdfPath = basePath + ".pdf";
                if (await ReportExporter.SavePdfAsync(Preview, pdfPath, _builtOptions.Title, _builtOptions.A4)) saved.Add(pdfPath);
                else SaveStatusText.Text = "The PDF could not be written (is it open in another program?).";
            }

            if (html)
            {
                string htmlPath = basePath + ".html";
                await File.WriteAllTextAsync(htmlPath, _html, new System.Text.UTF8Encoding(false));
                saved.Add(htmlPath);
            }

            if (txt && await ReportDataBuilder.BuildPerPointAsync(_s, _mapVm, _builtOptions.Kind) is { } table)
            {
                string txtPath = basePath + "_results.txt";
                PerPointResultsWriter.Save(txtPath, table);
                saved.Add(txtPath);
            }

            SaveSetting(A4Key, _builtOptions.A4);
            SaveSetting(FormatsKey, string.Join(",", new[] { pdf ? "pdf" : null, html ? "html" : null, TxtCheck.IsChecked == true ? "txt" : null }.Where(x => x != null)));
            if (saved.Count > 0)
                SaveStatusText.Text = "Saved " + string.Join(", ", saved.Select(Path.GetFileName)) + $" in {Path.GetDirectoryName(path)}";
        }
        catch (Exception ex)
        {
            SaveStatusText.Text = $"Saving failed: {ex.Message}";
        }
        finally
        {
            SetStatus(null, busy: false);
            deferral.Complete();
        }
    }

    private async void OnOpenInBrowser(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var deferral = args.GetDeferral();
        try
        {
            await EnsureCurrentAsync();
            if (_html == null) return;
            string dir = Path.Combine(Path.GetTempPath(), "FilmSenseStudio", "Report");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, SafeFileName(_builtOptions?.Title ?? "Analysis Report") + ".html");
            await File.WriteAllTextAsync(path, _html, new System.Text.UTF8Encoding(false));
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SaveStatusText.Text = $"Could not open the browser: {ex.Message}";
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static string SafeFileName(string s)
    {
        var name = string.Join("_", s.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        return name.Length > 0 ? name : "Analysis Report";
    }

    private static T LoadSetting<T>(string key, T fallback)
    {
        try
        {
            return Windows.Storage.ApplicationData.Current.LocalSettings.Values[key] is T v ? v : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static void SaveSetting(string key, object value)
    {
        try
        {
            Windows.Storage.ApplicationData.Current.LocalSettings.Values[key] = value;
        }
        catch
        {
            // Best effort.
        }
    }
}
