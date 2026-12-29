using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace FilmSenseStudio.Views.Panels;

public sealed partial class ResultsPanel : UserControl
{
    public ResultsPanel()
    {
        InitializeComponent();
    }

    private static Microsoft.UI.Xaml.Media.Brush _poorBrush;
    private static Microsoft.UI.Xaml.Media.Brush _derivedBrush;

    /// <summary>Row foreground: red for a poorly determined parameter (1-sigma &gt; |value|/10),
    /// slate for Additional Parameters (derived from the model, not fitted). Colors are mid-tones
    /// readable on BOTH themes, and the normal brush is resolved per call (a statically cached
    /// theme brush froze the dark theme's white text — invisible in light mode).</summary>
    public static Microsoft.UI.Xaml.Media.Brush RowBrush(bool poor, bool derived)
    {
        if (poor)
            return _poorBrush ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 229, 72, 77));
        if (derived)
            return _derivedBrush ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 110, 135, 168));   // mid slate blue: derived, not fitted
        return Application.Current.Resources["TextFillColorPrimaryBrush"] as Microsoft.UI.Xaml.Media.Brush
            ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    /// <summary>The remove (X) button shows only on real Additional Parameter rows — not on fitted
    /// parameters and not on the blank spacer row.</summary>
    public static Visibility RemoveVisibility(bool derived, string name)
        => derived && !string.IsNullOrEmpty(name) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Builds the Add menu on open: global kinds directly, layer-dependent kinds as a
    /// submenu listing the CURRENT model's layers (so the user dictates which layer). Kinds that
    /// need a reference wavelength ask for it right after the pick.</summary>
    private void AddDerivedFlyout_Opening(object sender, object e)
    {
        if (sender is not MenuFlyout menu || DataContext is not ResultsViewModel vm) return;
        menu.Items.Clear();

        string Label(FilmSenseStudio.Analysis.AdditionalParamKind k)
            => FilmSenseStudio.Analysis.DerivedQuantities.KindLabel(k)
               + (FilmSenseStudio.Analysis.DerivedQuantities.NeedsWavelength(k) ? "..." : string.Empty);

        void Global(FilmSenseStudio.Analysis.AdditionalParamKind k)
        {
            var it = new MenuFlyoutItem { Text = Label(k) };
            it.Click += async (_, _) => await AddWithWavelengthAsync(vm, k, -1);
            menu.Items.Add(it);
        }

        // A retarder or polarizer model: its own quantities, each at a wavelength (from its continuous functions).
        if (FilmSenseStudio.Services.AppServices.Analysis.Element is { } element)
        {
            bool retarder = element.Kind == FilmSenseStudio.Model.Elements.ElementKind.Retarder;
            var kinds = retarder
                ? new[]
                {
                    FilmSenseStudio.Analysis.AdditionalParamKind.RetardanceAtWavelength,
                    FilmSenseStudio.Analysis.AdditionalParamKind.RetardationAtWavelength,
                    FilmSenseStudio.Analysis.AdditionalParamKind.FastAxisAtWavelength,
                    FilmSenseStudio.Analysis.AdditionalParamKind.RotaryPowerAtWavelength,
                    FilmSenseStudio.Analysis.AdditionalParamKind.DiattenuationAtWavelength,
                }
                : PolarizerKinds(element.Concept);
            foreach (var k in kinds) Global(k);
            return;
        }

        Global(FilmSenseStudio.Analysis.AdditionalParamKind.TotalThickness);
        Global(FilmSenseStudio.Analysis.AdditionalParamKind.TotalOpticalThickness);
        Global(FilmSenseStudio.Analysis.AdditionalParamKind.RAtWavelength);
        Global(FilmSenseStudio.Analysis.AdditionalParamKind.TAtWavelength);
        Global(FilmSenseStudio.Analysis.AdditionalParamKind.AvgPolarization);
        menu.Items.Add(new MenuFlyoutSeparator());

        var model = FilmSenseStudio.Services.AppServices.Analysis.Model;
        foreach (var k in new[]
        {
            FilmSenseStudio.Analysis.AdditionalParamKind.OpticalThickness,
            FilmSenseStudio.Analysis.AdditionalParamKind.NAtWavelength,
            FilmSenseStudio.Analysis.AdditionalParamKind.KAtWavelength,
            FilmSenseStudio.Analysis.AdditionalParamKind.Resistivity,
            FilmSenseStudio.Analysis.AdditionalParamKind.SheetResistance,
        })
        {
            var sub = new MenuFlyoutSubItem { Text = Label(k) };
            if (model?.Layers is { Count: > 0 })
            {
                for (int li = 0; li < model.Layers.Count; li++)
                {
                    int idx = li;
                    // the layer number tells two layers of the same name apart
                    var itL = new MenuFlyoutItem
                    {
                        Text = $"{model.Layers[li].Name} (L{FilmSenseStudio.Analysis.LayerFactory.DisplayNumber(model, li)})",
                    };
                    itL.Click += async (_, _) => await AddWithWavelengthAsync(vm, k, idx);
                    sub.Items.Add(itL);
                }
            }
            else
            {
                sub.Items.Add(new MenuFlyoutItem { Text = "(no layers)", IsEnabled = false });
            }

            menu.Items.Add(sub);
        }
    }

    /// <summary>The quantities a polarizer model of <paramref name="concept"/> has: a single retarder's retardance with the
    /// retarder-before/after concepts, the face retarders' where there are such, Kleim's entrance and exit γ, an extinction
    /// ratio only where the polarizer leaks (the retarder concepts' polarizer is ideal).</summary>
    private static FilmSenseStudio.Analysis.AdditionalParamKind[] PolarizerKinds(FilmSenseStudio.Model.Elements.PolarizerConcept concept)
    {
        bool before = concept == FilmSenseStudio.Model.Elements.PolarizerConcept.RetarderBefore;
        bool after = concept == FilmSenseStudio.Model.Elements.PolarizerConcept.RetarderAfter;
        bool both = concept == FilmSenseStudio.Model.Elements.PolarizerConcept.RetarderBoth;
        bool kleim = concept == FilmSenseStudio.Model.Elements.PolarizerConcept.KleimGamma;
        var kinds = new List<FilmSenseStudio.Analysis.AdditionalParamKind>
        {
            FilmSenseStudio.Analysis.AdditionalParamKind.PolarizerAxisAtWavelength,
            FilmSenseStudio.Analysis.AdditionalParamKind.DiattenuationAtWavelength,
        };
        if (kleim)
        {
            kinds.Add(FilmSenseStudio.Analysis.AdditionalParamKind.EntranceGammaAtWavelength);
            kinds.Add(FilmSenseStudio.Analysis.AdditionalParamKind.ExitGammaAtWavelength);
        }
        if (!before && !after && !both) kinds.Add(FilmSenseStudio.Analysis.AdditionalParamKind.ExtinctionRatioAtWavelength);
        if (before || after)
        {
            kinds.Add(FilmSenseStudio.Analysis.AdditionalParamKind.RetardanceAtWavelength);
            kinds.Add(FilmSenseStudio.Analysis.AdditionalParamKind.RetardationAtWavelength);
        }
        if (before || both) kinds.Add(FilmSenseStudio.Analysis.AdditionalParamKind.EntranceRetardanceAtWavelength);
        if (after || both) kinds.Add(FilmSenseStudio.Analysis.AdditionalParamKind.ExitRetardanceAtWavelength);
        return kinds.ToArray();
    }

    /// <summary>Wavelength-dependent kinds ask for their reference wavelength here (prefilled with
    /// the last one used); each entry keeps its own, so "n at 633 nm" and "n at 1550 nm" coexist.</summary>
    private async System.Threading.Tasks.Task AddWithWavelengthAsync(
        ResultsViewModel vm, FilmSenseStudio.Analysis.AdditionalParamKind k, int layerIndex)
    {
        double wl = double.NaN;
        if (FilmSenseStudio.Analysis.DerivedQuantities.NeedsWavelength(k))
        {
            var box = new NumberBox
            {
                Header = "Wavelength (nm)",
                Value = vm.DerivedWavelength,
                Minimum = 1,
                SmallChange = 1,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                MinWidth = 200,
            };
            var dialog = new ContentDialog
            {
                Title = FilmSenseStudio.Analysis.DerivedQuantities.KindLabel(k),
                Content = box,
                PrimaryButtonText = "Add",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            SelectAllOnFocus.Attach(box);
            dialog.PrimaryButtonClick += (_, _) => NumberBoxCommit.Commit(box);   // Enter fires before NumberBox publishes its text
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            wl = double.IsFinite(box.Value) && box.Value > 0 ? box.Value : vm.DerivedWavelength;
            vm.DerivedWavelength = wl;   // remembered as the prefill for the next Add
        }

        vm.AddAdditional(new FilmSenseStudio.Analysis.AdditionalParamDef(k, layerIndex, Wavelength: wl));
    }

    private void RemoveDerived_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ResultRow row } && row.Def is not null
            && DataContext is ResultsViewModel vm)
        {
            vm.RemoveAdditional(row.Def);
        }
    }

    /// <summary>Copies the fit results in TWO clipboard formats: an HTML TABLE (Word / Outlook /
    /// OneNote paste it with real Parameter | Value | Error | Description columns) and
    /// tab-separated text (Excel and plain editors). Derived rows keep their slate-blue tint,
    /// poorly determined rows their red.</summary>
    public void CopyResults()
    {
        if (DataContext is not ResultsViewModel vm || vm.Results.Count == 0) return;

        // The tightest useful table: Parameter | Value ± Error, no descriptions, no widths
        // anywhere so Word autofits each column to its content.
        const string cell = "padding:1pt 12pt 1pt 0;vertical-align:top;white-space:nowrap;";
        const string cellEnd = "padding:1pt 0 1pt 0;vertical-align:top;white-space:nowrap;";
        static string Esc(string? s) => (s ?? string.Empty)
            .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        var tsv = new StringBuilder();
        tsv.AppendLine("Parameter\tValue");

        var html = new StringBuilder();
        html.Append("<table style=\"border-collapse:collapse;font-family:'Segoe UI',Arial,sans-serif;font-size:10pt;\">");
        html.Append("<tr style=\"font-weight:600;border-bottom:1pt solid #999;\">")
            .Append($"<td style=\"{cell}\">Parameter</td>")
            .Append($"<td style=\"{cellEnd}text-align:right;\">Value &#177; Error</td></tr>");

        foreach (var r in vm.Results)
        {
            if (r.Derived && string.IsNullOrEmpty(r.Name))
            {
                // The spacer between fitted and additional parameters.
                tsv.AppendLine();
                html.Append("<tr><td colspan=\"2\" style=\"height:6pt;\"></td></tr>");
                continue;
            }

            tsv.Append(r.Name).Append('\t').AppendLine(r.ValueWithError);

            string color = r.Poor ? "#C00000" : r.Derived ? "#4A6486" : "#1A1A1A";
            html.Append($"<tr style=\"color:{color};\">")
                .Append($"<td style=\"{cell}\">{Esc(r.Name)}</td>")
                .Append($"<td style=\"{cellEnd}text-align:right;\">{Esc(r.ValueWithError)}</td></tr>");
        }

        html.Append("</table>");

        var data = new DataPackage();
        data.SetText(tsv.ToString());
        data.SetHtmlFormat(HtmlFormatHelper.CreateHtmlFormat(html.ToString()));
        Clipboard.SetContent(data);
    }

    // ---- Model validation: Model Report ---------------------------------

    /// <summary>One-click model assessment: runs the full validation pipeline on clones (never
    /// the live model) and renders the 0-100 score, category bars, and findings with per-finding
    /// Apply buttons. No Apply-All: the findings share one converged context — applying one
    /// invalidates the others, so the flow is apply → re-fit → re-run.</summary>
    private async void ModelReport_Click(object sender, RoutedEventArgs e)
    {
        // The validation judges a layer model (thicknesses, n,k, the structure): a retarder or polarizer model has none.
        if (FilmSenseStudio.Services.AppServices.Analysis.IsElementMode)
        {
            await new ContentDialog
            {
                Title = "Model Validation",
                Content = new TextBlock
                {
                    Text = "Model validation checks layer models. A retarder or polarizer model is judged by its fit: " +
                           "the RMSE and the error bars in Results.",
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "OK",
                XamlRoot = XamlRoot,
            }.ShowAsync();
            return;
        }

        await ShowModelReportDialogAsync(autoRun: true);
    }

    /// <summary>The Model report dialog. autoRun starts the assessment as soon as the dialog opens.</summary>
    internal async Task ShowModelReportDialogAsync(bool autoRun)
    {
        var session = FilmSenseStudio.Services.AppServices.Analysis;

        var progressText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        // the progress line takes no room when it is empty (the plots sit at the top of the window)
        progressText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            progressText.Visibility = string.IsNullOrEmpty(progressText.Text) ? Visibility.Collapsed : Visibility.Visible);
        var progressBar = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var content = new StackPanel { Spacing = 10, MinWidth = 1080 };
        content.Children.Add(progressBar);
        content.Children.Add(progressText);

        var resultHost = new StackPanel { Spacing = 10 };
        content.Children.Add(resultHost);

        // The other validation tools open after this dialog closes (one ContentDialog at a time).
        Func<Task> afterClose = null;
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var dialog = new ContentDialog
        {
            Title = "Model Validation",
            Content = new ScrollViewer
            {
                Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                // as tall as the window allows (title, buttons and margins aside): the report fits without scrolling
                MaxHeight = Math.Max(600, (XamlRoot?.Size.Height ?? 1000) - 150),
            },
            DefaultButton = ContentDialogButton.None,
            XamlRoot = XamlRoot,
        };
        dialog.Resources["ContentDialogMaxWidth"] = Math.Max(1500.0, (XamlRoot?.Size.Width ?? 1500) - 60);
        dialog.Resources["ContentDialogMaxHeight"] = Math.Max(980.0, (XamlRoot?.Size.Height ?? 1000) - 30);
        foreach (var (label, tip, open) in new (string, string, Func<Task>)[]
        {
            ("Parameter sensitivity…", "Sweep one parameter and plot the RMSE at each value.", async () => ParamSensitivity_Click(null, null)),
            ("Correlation matrix…", "How strongly each pair of fit parameters trades off.", async () => CorrelationMatrix_Click(null, null)),
        })
        {
            var btn = new Button { Content = label };
            ToolTipService.SetToolTip(btn, tip);
            btn.Click += (_, _) => { afterClose = open; dialog.Hide(); };
            tools.Children.Add(btn);
        }

        // Close: red, on the same row as the tool buttons (always visible, even while the report runs).
        var close = new Button
        {
            Content = "Close",
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 43, 28)),
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
            MinWidth = 80,
        };
        close.Click += (_, _) => dialog.Hide();
        var bottom = new Grid();
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottom.Children.Add(tools);
        Grid.SetColumn(close, 1);
        bottom.Children.Add(close);

        // Not disposed with the dialog: a run started here (Add data's Auto MSA, the report after it) still reads its
        // token after the dialog is closed, and the close cancels it.
        var cts = new CancellationTokenSource();
        dialog.Closed += (_, _) => { try { cts.Cancel(); } catch { } };
        bool running = false;
        // the tool buttons wait while an Apply or Refit runs
        void ToolsEnabled(bool on) { foreach (var b in tools.Children.OfType<Button>()) b.IsEnabled = on; }

        async Task RunAsync(ContentDialog d, bool autoCorrect)
        {
            if (running) return;
            if (session.IsBusy)
            {
                // the clones would be taken from a model a fit is still changing
                progressText.Text = "A fit is running. Open the report again when it has finished.";
                return;
            }
            running = true;
            d.IsPrimaryButtonEnabled = false;
            d.IsSecondaryButtonEnabled = false;
            resultHost.Children.Clear();
            tools.Visibility = Visibility.Collapsed;
            progressBar.Visibility = Visibility.Visible;

            try
            {
                var dq = DispatcherQueue;
                void Progress(string s) => dq.TryEnqueue(() => progressText.Text = s);

                if (autoCorrect)
                {
                    var result = await session.AutoCorrectModelAsync(Progress, cts.Token);
                    progressText.Text = "";
                    if (result == null)
                    {
                        progressText.Text = "No data/model to assess — load data and build a model first.";
                        return;
                    }

                    RenderCorrectionSummary(resultHost, result);
                    RenderReportWithSamples(resultHost, result.FinalReport, session, ToolsEnabled);
                }
                else
                {
                    var report = await session.RunModelReportAsync(Progress, cts.Token);
                    progressText.Text = "";
                    if (report == null)
                    {
                        progressText.Text = "No data/model to assess — load data and build a model first.";
                        return;
                    }

                    RenderReportWithSamples(resultHost, report, session, ToolsEnabled);
                }
            }
            catch (OperationCanceledException)
            {
                // the dialog closed mid-run, or the session stopped the run because new data arrived
                if (!cts.IsCancellationRequested) progressText.Text = NewDataStoppedText;
            }
            catch (System.Exception ex)
            {
                FilmSenseStudio.Services.AppLog.Error("Model report failed", ex);
                progressText.Text = $"The report failed: {ex.Message}";
            }
            finally
            {
                running = false;
                tools.Visibility = Visibility.Visible;
                progressBar.Visibility = Visibility.Collapsed;
                d.IsPrimaryButtonEnabled = true;
                d.IsSecondaryButtonEnabled = true;
            }
        }

        // Add data (from a correlation finding): set up the multi-sample fit here, then re-run the report in place.
        _addDataInReport = async added =>
        {
            if (running) return;
            running = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;
            resultHost.Children.Clear();
            tools.Visibility = Visibility.Collapsed;
            progressBar.Visibility = Visibility.Visible;
            string note;
            try
            {
                var dq = DispatcherQueue;
                var r = await session.AutoMsaAsync(t => dq.TryEnqueue(() => progressText.Text = t), cts.Token);
                string head = added > 0 ? $"Added {added} dataset(s)." : "Auto MSA:";
                note = r == null
                    ? $"{head} Load data from two or more samples first (Append FS Data)."
                    : $"{head} Fit per sample: thickness{(r.Added.Count > 0 ? ", " + string.Join(", ", r.Added) : "")}. " +
                      $"RMSE {r.MseBefore:F2} → {r.MseAfter:F2}.";
            }
            catch (OperationCanceledException)
            {
                if (cts.IsCancellationRequested) return;   // the dialog is closing
                // The session stopped Auto MSA because new data arrived: give the dialog back, saying why.
                tools.Visibility = Visibility.Visible;
                progressBar.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = true;
                dialog.IsSecondaryButtonEnabled = true;
                progressText.Text = NewDataStoppedText;
                return;
            }
            catch (System.Exception ex)
            {
                FilmSenseStudio.Services.AppLog.Error("Multi-sample setup failed", ex);
                note = $"Multi-sample setup failed: {ex.Message}";
            }
            finally
            {
                running = false;
            }

            await RunAsync(dialog, autoCorrect: false);
            resultHost.Children.Insert(0, new TextBlock
            {
                Text = note, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            });
        };

        content.Children.Add(bottom);
        if (autoRun)
            dialog.Opened += async (_, _) => await RunAsync(dialog, autoCorrect: false);

        try { await dialog.ShowAsync(); }
        finally { _addDataInReport = null; }
        if (afterClose != null) await afterClose();
    }

    /// <summary>The open Model report's Add-data handler (sets up the multi-sample fit and re-runs the report in
    /// place). Null when no report is open.</summary>
    private Func<int, Task> _addDataInReport;

    /// <summary>Shown when the session stops the report's run because new data arrived (a measurement or a file).</summary>
    private const string NewDataStoppedText = "Stopped: new data arrived. Run the report again for the current data.";

    /// <summary>What auto-correct changed, round by round, above the final report.</summary>
    private static void RenderCorrectionSummary(StackPanel host, FilmSenseStudio.Analysis.ModelCorrectionResult result)
    {
        var box = new StackPanel { Spacing = 3 };
        int kept = result.Rounds.Count(r => r.Kept);
        box.Children.Add(new TextBlock
        {
            Text = result.Rounds.Count == 0 ? "Auto-correct: nothing to fix."
                : kept == 0 ? "Auto-correct: no change improved the model."
                : $"Auto-correct: {kept} change(s) kept.",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 540,
        });

        foreach (var r in result.Rounds)
        {
            box.Children.Add(new TextBlock
            {
                Text = $"  {(r.Kept ? "Kept" : "Rolled back")}: {r.AppliedTitle} — RMSE {r.MseBefore:F2} → {r.MseAfter:F2}, " +
                       $"{r.ParamsBefore} → {r.ParamsAfter} fit parameters",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 540,
                Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush,
            });
        }

        host.Children.Add(box);
    }

    /// <summary>The report, with a sample picker for a multi-sample analysis: the joint fit first, then each sample
    /// evaluated on its own. <paramref name="toolsEnabled"/> turns the dialog's tool buttons off while an Apply runs.</summary>
    private void RenderReportWithSamples(StackPanel host, FilmSenseStudio.Analysis.ModelReport report,
        FilmSenseStudio.Analysis.AnalysisSession session, Action<bool>? toolsEnabled = null)
    {
        var applies = new ReportApplies { ToolsEnabled = toolsEnabled };
        if (report.PerSample is not { Count: > 0 } per)
        {
            RenderModelReport(host, report, session, target: new ApplyTarget(report, null, applies));
            return;
        }

        // Each sample within the multi-sample fit (shared parameters fixed); the combined fit's own thickness and index
        // ranges are not meaningful, so it is not shown — the first sample is.
        // The picker sits at the top of the LEFT column (above the grade), so the plots start at the top of the window. It is
        // rebuilt with each render (never moved: re-parenting the ComboBox that fired the change left the view empty —
        // "Element is already the child of another element").
        // The overall grade first (user): the joint fit's RMSE and error bars, no plots; then each sample (a film
        // whose optics are all shared shows the joint index band there).
        // each with the sample its Apply buttons act on (none for the joint fit: the active sample's model)
        var reports = new[] { ($"Overall ({per.Count} samples): grade {report.Grade}", report, (FilmSenseStudio.Data.SampleEntry?)null) }
            .Concat(per.Select(smp => ($"{smp.Label}: grade {smp.Report.Grade}", smp.Report, smp.Source))).ToList();
        var view = new StackPanel { Spacing = 10 };
        host.Children.Add(view);

        FrameworkElement Picker(int selected)
        {
            var bar = new StackPanel { Spacing = 2 };
            var pickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var pick = new ComboBox { MinWidth = 380, VerticalAlignment = VerticalAlignment.Center };
            foreach (var (label, _, _) in reports) pick.Items.Add(label);
            pick.SelectedIndex = selected;
            pick.SelectionChanged += (_, _) =>
            {
                int i = pick.SelectedIndex;
                if (i >= 0 && i != selected) DispatcherQueue.TryEnqueue(() => Show(i));   // after the event completes
            };
            pickRow.Children.Add(new TextBlock { Text = "Sample", VerticalAlignment = VerticalAlignment.Center });
            pickRow.Children.Add(pick);
            bar.Children.Add(pickRow);
            bar.Children.Add(new TextBlock
            {
                Text = $"Multi-sample fit of {per.Count} samples: RMSE {report.ConvergedMse:F2}",
                FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush,
            });
            return bar;
        }

        void Show(int i)
        {
            view.Children.Clear();
            try
            {
                RenderModelReport(view, reports[i].Item2, session, Picker(i), plots: i > 0,
                    target: new ApplyTarget(reports[i].Item2, reports[i].Item3, applies));
            }
            catch (System.Exception ex)
            {
                FilmSenseStudio.Services.AppLog.Error("Model validation: showing a sample failed", ex);
                view.Children.Clear();
                view.Children.Add(Picker(i));
                view.Children.Add(new TextBlock { Text = $"This sample's report could not be shown: {ex.Message}", TextWrapping = TextWrapping.Wrap });
            }
        }

        Show(0);
    }

    private void RenderModelReport(StackPanel host, FilmSenseStudio.Analysis.ModelReport report,
        FilmSenseStudio.Analysis.AnalysisSession session, FrameworkElement leftHeader = null, bool plots = true,
        ApplyTarget? target = null)
    {
        target ??= new ApplyTarget(report, null, new ReportApplies());
        // Wide layout: the verdict and its reasons on the left, the n,k range and thickness uniqueness on the right,
        // the details underneath.
        var columns = new Grid { ColumnSpacing = 24 };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(480) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Spacing = 10 };
        var right = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(right, 1);
        columns.Children.Add(left);
        columns.Children.Add(right);
        host.Children.Add(columns);
        if (leftHeader != null) left.Children.Add(leftHeader);   // the multi-sample picker, above the grade
        var outer = host;
        host = left;

        static Windows.UI.Color BandColor(int score) => score >= 85 ? FsBlue : score >= 65 ? FsGold
            : Windows.UI.Color.FromArgb(255, 229, 72, 77);

        // ---- grade header: the letter, the verdict, and which criteria set the grade ----
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(report.Grade) ? report.Score.ToString() : report.Grade,
            FontSize = 48,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(string.IsNullOrEmpty(report.Grade) ? BandColor(report.Score) : GradeColor(report.Grade)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var headText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        bool concise = report.Checks is { Count: > 0 };
        if (concise)
        {
            // "Conditionally qualified" in bold, the advice under it; which criteria set the grade is the next section
            string rec = report.Recommendation ?? "";
            int dot = rec.IndexOf(". ", StringComparison.Ordinal);
            string status = dot > 0 ? rec[..dot] : rec.TrimEnd('.');
            string advice = dot > 0 ? rec[(dot + 2)..] : "";
            headText.Children.Add(new TextBlock
            {
                Text = (report.NewModelAdvised ? "New model advised · " : "") + status,
                FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 400,
            });
            if (advice.Length > 0)
                headText.Children.Add(new TextBlock
                {
                    Text = advice, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 400,
                    Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush,
                });
            if (!string.IsNullOrEmpty(report.GradeBasis)) ToolTipService.SetToolTip(header, report.GradeBasis);
        }
        else
        {
            headText.Children.Add(new TextBlock
            {
                Text = report.Verdict,
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 400,
            });
        }

        header.Children.Add(headText);
        host.Children.Add(header);

        // ---- recommendation: do they need a new model? (the concise header already says it) ----
        if (!concise && !string.IsNullOrEmpty(report.Recommendation))
        {
            var recColor = report.NewModelAdvised ? Windows.UI.Color.FromArgb(255, 229, 72, 77)
                : string.IsNullOrEmpty(report.Grade) ? BandColor(report.Score) : GradeColor(report.Grade);
            host.Children.Add(new Border
            {
                BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(recColor),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 6, 10, 6),
                Child = new TextBlock
                {
                    Text = (report.NewModelAdvised ? "New model advised. " : "") + report.Recommendation,
                    FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 450,
                },
            });
        }

        // ---- the result and the grading criteria (older reports: the summary bullets) ----
        if (report.Checks is { Count: > 0 })
            RenderGradeCriteria(host, report, session, target);
        else
        foreach (var b in report.Summary ?? Array.Empty<FilmSenseStudio.Analysis.ReportBullet>())
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var glyph = SeverityGlyph(b.Severity);
            Grid.SetColumn(glyph, 0);
            row.Children.Add(glyph);
            var body = new StackPanel { Spacing = 2 };
            var lines = b.Text.Split('\n');
            var first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            first.Children.Add(new TextBlock { Text = lines[0], FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 330 });
            if (b.Info != null)
            {
                var info = new Button
                {
                    Content = new FontIcon { Glyph = "\uE946", FontSize = 11 },
                    Padding = new Thickness(3, 1, 3, 1), VerticalAlignment = VerticalAlignment.Center,
                    Flyout = new Flyout { Content = new TextBlock { Text = b.Info, TextWrapping = TextWrapping.Wrap, MaxWidth = 320, FontSize = 12 } },
                };
                ToolTipService.SetToolTip(info, b.Info);
                first.Children.Add(info);
            }

            body.Children.Add(first);
            foreach (var extra in lines.Skip(1))
            {
                // "summary<TAB>value": one row, the summary left and the value right-aligned (the alternatives list)
                var cells = extra.Split('\t');
                if (cells.Length == 2)
                {
                    var row2 = new Grid { MaxWidth = 400, ColumnSpacing = 12 };
                    row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row2.Children.Add(new TextBlock { Text = cells[0], FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                    var val = new TextBlock { Text = cells[1], FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
                    Grid.SetColumn(val, 1);
                    row2.Children.Add(val);
                    ToolTipService.SetToolTip(row2, $"{cells[0]}: RMSE {cells[1]}");
                    body.Children.Add(row2);
                    continue;
                }

                body.Children.Add(new TextBlock
                {
                    Text = extra, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 360,
                    FontFamily = Services.AppFonts.Mono,
                });
            }
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            if (b.Action != null)
            {
                var btn = MakeApplyButton(b.Action, body, session, target);
                Grid.SetColumn(btn, 2);
                row.Children.Add(btn);
            }

            host.Children.Add(row);
        }

        // ---- plots: the n,k range the error bars allow, and thickness uniqueness (none for the overall MSA grade) ----
        if (plots)
        {
        // No negative top margin: this column starts at the top edge of the dialog's ScrollViewer, which clips whatever
        // is drawn above it (at -10 the upper part of the heading was cut off).
        right.Children.Add(new TextBlock
        {
            Text = "Model Sensitivity", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, -4),
        });
        foreach (var b in report.NkBands ?? Array.Empty<FilmSenseStudio.Analysis.NkBand>())
            right.Children.Add(NkBandPlot(b));
        foreach (var t in report.ThicknessScans ?? Array.Empty<FilmSenseStudio.Analysis.ThicknessScan>())
            right.Children.Add(ThicknessScanPlot(t));
        if (right.Children.Count == 1)
            right.Children.Add(new TextBlock { Text = "No fitted film thickness or optical constants to plot.", FontSize = 12 });
        }

        host = outer;
        var details = new StackPanel { Spacing = 10 };
        host.Children.Add(new Expander
        {
            Header = "Details",
            Content = details,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        });
        host = details;
        host.Children.Add(new TextBlock
        {
            Text = $"RMSE {report.ConvergedMse:F2} · noise floor {report.EffectiveFloorMse:F2}" +
                   (report.NoiseFloorFromData ? " (measured)" : " (assumed)"),
            FontSize = 11,
            Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush,
        });

        // (The old 0–100 category bars are gone: the grade comes from the criteria above, and the score only places the
        // model within its grade.)

        // ---- findings ----
        if (report.Findings.Count == 0)
        {
            host.Children.Add(new TextBlock
            {
                Text = "No findings — the model passes every check.",
                FontSize = 12,
            });
        }

        foreach (var f in report.Findings)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var glyph = SeverityGlyph(f.Severity);
            Grid.SetColumn(glyph, 0);
            row.Children.Add(glyph);

            var body = new StackPanel { Spacing = 2 };
            body.Children.Add(new TextBlock { Text = f.Title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock
            {
                Text = f.Detail, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxWidth = 430,
                Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush,
            });
            Grid.SetColumn(body, 1);
            row.Children.Add(body);

            if (f.Action != null)
            {
                var apply = MakeApplyButton(f.Action, body, session, target);
                Grid.SetColumn(apply, 2);
                row.Children.Add(apply);
            }

            host.Children.Add(row);
        }

        // ---- copy ----
        var copy = new Button { Content = "Copy report" };
        copy.Click += (_, _) =>
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Model Validation — grade {report.Grade}");
            sb.AppendLine(report.Verdict);
            if (!string.IsNullOrEmpty(report.GradeBasis)) sb.AppendLine(report.GradeBasis);
            if (!string.IsNullOrEmpty(report.Recommendation)) sb.AppendLine(report.Recommendation);
            sb.AppendLine();
            if (!string.IsNullOrEmpty(report.ResultTable))
            {
                sb.AppendLine(report.ResultTable.Replace("\t", "   "));
                sb.AppendLine();
            }

            if (report.Checks is { Count: > 0 } checks)
            {
                sb.AppendLine("Grading criteria (the grade is the lowest grade any criterion allows):");
                foreach (var c in checks)
                {
                    string mark = c.NotApplicable ? "–" : c.Passed ? "✓" : c.Cap;
                    sb.AppendLine($"[{mark}] {c.Criterion}: {c.Measured}");
                    if (!string.IsNullOrEmpty(c.Requirement)) sb.AppendLine($"      limits: {c.Requirement}");
                    foreach (var n in c.Notes ?? Array.Empty<string>()) sb.AppendLine($"      {n}");
                }
            }
            else
            {
                foreach (var b in report.Summary ?? Array.Empty<FilmSenseStudio.Analysis.ReportBullet>())
                    sb.AppendLine($"• {b.Text.Replace("\t", ": RMSE ")}");
            }

            sb.AppendLine($"RMSE {report.ConvergedMse:F3} (started {report.StartMse:F3}) · " +
                          $"noise floor {report.EffectiveFloorMse:F3} ({(report.NoiseFloorFromData ? "measured" : "assumed")})");
            sb.AppendLine();
            foreach (var f in report.Findings)
                sb.AppendLine($"[{(f.Severity == 2 ? "SEVERE" : f.Severity == 1 ? "warn" : "info")}] {f.Title} — {f.Detail}");
            sb.AppendLine();
            sb.AppendLine("Parameter\tValue\tError (90%)\tSensitivity(FitDiff)\tSens/Noise\tWorst |rho|\tPartner");
            foreach (var p in report.Parameters)
                sb.AppendLine($"{p.Name}\t{p.Value:G6}\t{p.Sigma:G4}\t{p.SensitivityMse:G4}\t{p.SensitivityRatio:G4}\t{p.WorstAbsRho:F3}\t{p.WorstRhoPartner}");

            sb.AppendLine();
            sb.AppendLine("How the grade is determined");
            foreach (var (title, text) in FilmSenseStudio.Analysis.ModelReportMath.GradingMethod)
            {
                sb.AppendLine();
                sb.AppendLine(title);
                sb.AppendLine(text);
            }

            var pkg = new DataPackage();
            pkg.SetText(sb.ToString());
            Clipboard.SetContent(pkg);
        };
        host.Children.Add(copy);
    }

    /// <summary>
    /// The result (each film's thickness and index with its 90 % range) and the grading criteria, concisely: one line
    /// per criterion that lowers the grade (worst first: badge, criterion, value, limits), the criteria met folded into
    /// one line, and the method behind the info button. Each row's tooltip explains it.
    /// </summary>
    private void RenderGradeCriteria(StackPanel host, FilmSenseStudio.Analysis.ModelReport report,
        FilmSenseStudio.Analysis.AnalysisSession session, ApplyTarget target)
    {
        var secondary = Application.Current.Resources["TextFillColorSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush;
        var semi = Microsoft.UI.Text.FontWeights.SemiBold;
        TextBlock Heading(string text) => new() { Text = text, FontSize = 13, FontWeight = semi, Margin = new Thickness(0, 6, 0, 0) };

        // ---- the result: thickness and index of each film ----
        if (!string.IsNullOrEmpty(report.ResultTable))
        {
            var box = new StackPanel { Spacing = 2 };
            box.Children.Add(Heading("Result (90 % range)"));
            foreach (var line in report.ResultTable.Split('\n').Skip(1))
            {
                var cells = line.Split('\t');
                var row = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Left };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = cells[0], FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                if (cells.Length > 1)
                {
                    var val = new TextBlock { Text = cells[1].Trim(), FontSize = 12, FontFamily = Services.AppFonts.Mono };
                    Grid.SetColumn(val, 1);
                    row.Children.Add(val);
                }

                ToolTipService.SetToolTip(row, line.Replace("\t", "  "));
                box.Children.Add(row);
            }

            host.Children.Add(box);
        }

        // ---- the criteria that lower the grade ----
        var checks = report.Checks!;
        var failed = checks.Where(c => !c.Passed).OrderByDescending(c => c.Cap, StringComparer.Ordinal).ToList();
        var met = checks.Where(c => c.Passed).ToList();

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleRow.Children.Add(Heading(failed.Count == 0 ? "All criteria met" : $"Why {report.Grade}"));
        var how = new Button
        {
            Content = new FontIcon { Glyph = ((char)0xE946).ToString(), FontSize = 11 },
            Padding = new Thickness(3, 1, 3, 1), VerticalAlignment = VerticalAlignment.Bottom,
            Flyout = new Flyout { Content = MethodView() },
        };
        ToolTipService.SetToolTip(how, "How the grade is determined");
        titleRow.Children.Add(how);
        host.Children.Add(titleRow);

        var table = new StackPanel { Spacing = 4 };
        foreach (var c in failed) table.Children.Add(CheckRowView(c, c.Cap == report.Grade, session, secondary, target));
        host.Children.Add(table);

        // ---- the criteria met, folded ----
        if (met.Count > 0)
        {
            var list = new StackPanel { Spacing = 4 };
            foreach (var c in met) list.Children.Add(CheckRowView(c, false, session, secondary, target));
            int applicable = met.Count(c => !c.NotApplicable);
            var fold = new Expander
            {
                Header = failed.Count == 0 ? $"{applicable} criteria" : $"{applicable} criteria met",
                Content = list,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false,
            };
            bool folded = false;   // folded once when shown (Uno opens a fresh Expander expanded)
            fold.Loaded += (_, _) => { if (!folded) { folded = true; fold.IsExpanded = false; } };
            host.Children.Add(fold);
        }
    }

    /// <summary>How the grade is determined (ModelReportMath.GradingMethod), scrollable, for the info button.</summary>
    private static FrameworkElement MethodView()
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 460 };
        foreach (var (title, text) in FilmSenseStudio.Analysis.ModelReportMath.GradingMethod)
        {
            panel.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Margin = new Thickness(0, -6, 0, 0) });
        }

        return new ScrollViewer { Content = panel, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0) };
    }

    /// <summary>One criterion on one line: the badge (the grade it allows, ✓ met, – not checked), the criterion, its value
    /// and its limits; a failed criterion's fix on the right; notes (the other structures) on a second line. The
    /// explanation is the row's tooltip.</summary>
    private FrameworkElement CheckRowView(FilmSenseStudio.Analysis.GradeCheck c, bool emphasized,
        FilmSenseStudio.Analysis.AnalysisSession session, Microsoft.UI.Xaml.Media.Brush secondary, ApplyTarget target)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        FrameworkElement badge;
        if (c.Passed)
        {
            badge = new FontIcon
            {
                Glyph = ((char)(c.NotApplicable ? 0xE738 : 0xE73E)).ToString(), FontSize = 13,   // dash / check
                Foreground = c.NotApplicable ? secondary : new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 76, 160, 110)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            badge = new Border
            {
                Width = 22, Height = 20, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(GradeColor(c.Cap)),
                Child = new TextBlock
                {
                    Text = c.Cap, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(c.Cap == "B" ? Windows.UI.Color.FromArgb(255, 30, 30, 30) : Microsoft.UI.Colors.White),
                },
            };
        }

        row.Children.Add(badge);

        // (Foreground is only ever set to a real brush: a null brush hides the text.)
        var name = new TextBlock
        {
            Text = c.Criterion, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = emphasized ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };
        var value = new TextBlock { Text = c.Measured, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (c.NotApplicable) { name.Foreground = secondary; value.Foreground = secondary; }
        var limits = new TextBlock { Text = c.Requirement, FontSize = 11, Foreground = secondary, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(name, 1);
        Grid.SetColumn(value, 2);
        Grid.SetColumn(limits, 3);
        row.Children.Add(name);
        row.Children.Add(value);
        row.Children.Add(limits);

        var notes = c.Notes ?? Array.Empty<string>();
        if (notes.Count > 0)
        {
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var noteLine = new TextBlock
            {
                Text = string.Join(" · ", notes), FontSize = 11, Foreground = secondary, TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetRow(noteLine, 1);
            Grid.SetColumn(noteLine, 1);
            Grid.SetColumnSpan(noteLine, 3);
            row.Children.Add(noteLine);
        }

        if (!string.IsNullOrEmpty(c.Info))
            ToolTipService.SetToolTip(row, new TextBlock { Text = c.Info, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 });

        if (!c.Passed && c.Action != null)
        {
            // the Apply button reports back under the row
            var feedback = new StackPanel();
            Grid.SetRow(feedback, row.RowDefinitions.Count);
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(feedback, 1);
            Grid.SetColumnSpan(feedback, 3);
            row.Children.Add(feedback);
            var btn = MakeApplyButton(c.Action, feedback, session, target);
            btn.MinWidth = 0;
            btn.Padding = new Thickness(8, 2, 8, 2);
            btn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(btn, 4);
            row.Children.Add(btn);
        }

        return row;
    }

    /// <summary>The grade's color: A blue, B gold, C amber, D and F red (the letter and the criteria badges).</summary>
    private static Windows.UI.Color GradeColor(string grade) => grade switch
    {
        "A" => FsBlue,
        "B" => FsGold,
        "C" => Windows.UI.Color.FromArgb(255, 0xE0, 0x8A, 0x2E),
        _ => Windows.UI.Color.FromArgb(255, 229, 72, 77),
    };

    /// <summary>A film's n (left axis) and k (right axis), each with its Monte Carlo 90 % range as a lighter shaded band.</summary>
    private static FrameworkElement NkBandPlot(FilmSenseStudio.Analysis.NkBand b)
    {
        var kColor = Windows.UI.Color.FromArgb(255, 0xC0, 0x62, 0x2B);
        bool hasK = b.KHi.Max() > 1e-4;
        // the bands first, so the n and k lines draw over them; a band is a fill only (no outline), out of the legend
        var series = new List<Controls.PlotSeries>
        {
            new() { X = b.Wavelengths, Y = b.NHi, FillToY = b.NLo, FillOpacity = BandOpacity, Thickness = 0, Name = "/n range", Color = FsBlue, YAxisId = "Primary", YAxisLabel = "n" },
        };
        if (hasK)
            series.Add(new() { X = b.Wavelengths, Y = b.KHi, FillToY = b.KLo, FillOpacity = BandOpacity, Thickness = 0, Name = "/k range", Color = kColor, YAxisId = "Secondary", YAxisLabel = "k" });
        series.Add(new() { X = b.Wavelengths, Y = b.N, Name = "n", Color = FsBlue, Thickness = 2.2, YAxisId = "Primary", YAxisLabel = "n" });
        if (hasK)
            series.Add(new() { X = b.Wavelengths, Y = b.K, Name = "k", Color = kColor, Thickness = 2.2, YAxisId = "Secondary", YAxisLabel = "k" });

        var plot = new Controls.ScatterPlot { Height = 240, MinWidth = 560, ShowLegend = true, ShowSecondaryAxis = hasK };
        plot.SetSeriesAndRedraw(series, "Wavelength [nm]", $"Index Range: {b.Layer}");
        plot.EnableSmartLegend();

        // Max and min of the 90 % range at the wavelength under the cursor, in a box beside it.
        return WithInfo("Index Range",
            "The film's n (and k) with its 90 % confidence range at each wavelength (shaded): the spread of n and k over the " +
            "parameter sets the data supports. A Markov chain starts at the fit and steps through parameter space along the " +
            "fit's covariance (every fitted parameter, thickness included, with their correlations), accepting each set by how " +
            "well it fits: sets that fit badly are improbable, impossible ones (out of bounds, k < 0) are never taken. Where the " +
            $"model is linear in its parameters this is exactly the covariance result. {b.Draws} effective samples. This is the " +
            "precision within the chosen model. Hover to read the range at any wavelength.",
            IndexHoverTable(plot, b, hasK));
    }

    /// <summary>Opacity of the index plot's range bands (light enough that the line and the grid show through).</summary>
    private const double BandOpacity = 0.30;

    /// <summary>The index plot's hover box: a small table at the wavelength under the cursor — min, max and range across
    /// the top, n (and k) down the side.</summary>
    private static FrameworkElement IndexHoverTable(Controls.ScatterPlot plot, FilmSenseStudio.Analysis.NkBand b, bool hasK)
    {
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 1 };
        for (int c = 0; c < 4; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        int rows = hasK ? 3 : 2;
        for (int r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var mono = Services.AppFonts.Mono;
        TextBlock Cell(int r, int c, string text, bool bold = false)
        {
            var tb = new TextBlock
            {
                Text = text, FontSize = 12, FontFamily = mono,
                FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                HorizontalAlignment = c == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            };
            Grid.SetRow(tb, r);
            Grid.SetColumn(tb, c);
            grid.Children.Add(tb);
            return tb;
        }

        var wlCell = Cell(0, 0, "", bold: true);
        Cell(0, 1, "min", bold: true);
        Cell(0, 2, "max", bold: true);
        Cell(0, 3, "range", bold: true);
        Cell(1, 0, "n", bold: true);
        var n = new[] { Cell(1, 1, ""), Cell(1, 2, ""), Cell(1, 3, "") };
        TextBlock[] k = null;
        if (hasK)
        {
            Cell(2, 0, "k", bold: true);
            k = new[] { Cell(2, 1, ""), Cell(2, 2, ""), Cell(2, 3, "") };
        }

        return WithHoverBox(plot, grid, wl =>
        {
            double I(double[] y) => Interp(b.Wavelengths, y, wl);
            wlCell.Text = $"{wl:F0} nm";
            double nLo = I(b.NLo), nHi = I(b.NHi);
            (n[0].Text, n[1].Text, n[2].Text) = (nLo.ToString("F4"), nHi.ToString("F4"), (nHi - nLo).ToString("F4"));
            if (k != null)
            {
                double kLo = I(b.KLo), kHi = I(b.KHi);
                (k[0].Text, k[1].Text, k[2].Text) = (kLo.ToString("G3"), kHi.ToString("G3"), (kHi - kLo).ToString("G3"));
            }
        });
    }

    /// <summary>A plot with a small info button in its top-right corner (over the plot, no extra row) whose flyout explains
    /// what the plot shows and how it is determined.</summary>
    private static FrameworkElement WithInfo(string title, string text, FrameworkElement plot)
    {
        var info = new Button
        {
            Content = new FontIcon { Glyph = "\uE946", FontSize = 13 },
            Padding = new Thickness(4, 2, 4, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Flyout = new Flyout
            {
                Content = new StackPanel
                {
                    MaxWidth = 380, Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                        new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                    },
                },
            },
        };
        ToolTipService.SetToolTip(info, $"What is the {title} plot?");
        var panel = new Grid();
        panel.Children.Add(plot);
        panel.Children.Add(info);
        return panel;
    }

    /// <summary>Linear interpolation of y(x) at <paramref name="at"/>, held flat beyond the ends (x ascending).</summary>
    private static double Interp(double[] x, double[] y, double at)
    {
        if (at <= x[0]) return y[0];
        if (at >= x[^1]) return y[^1];
        int j = 1;
        while (x[j] < at) j++;
        double t = (at - x[j - 1]) / (x[j] - x[j - 1]);
        return y[j - 1] + t * (y[j] - y[j - 1]);
    }

    /// <summary>Wraps a plot so a small box next to the mouse shows <paramref name="text"/> for the data X under it
    /// (hidden off the plot area). Replaces the plot's own dwell readout.</summary>
    private static FrameworkElement WithHoverBox(Controls.ScatterPlot plot, Func<double, string> text)
    {
        var label = new TextBlock { FontSize = 12, FontFamily = Services.AppFonts.Mono };
        return WithHoverBox(plot, label, x => label.Text = text(x));
    }

    /// <summary>Hover box with any content, refreshed by <paramref name="update"/> for the data X under the mouse.</summary>
    private static FrameworkElement WithHoverBox(Controls.ScatterPlot plot, FrameworkElement content, Action<double> update)
    {
        plot.HoverDwellEnabled = false;
        var box = new Border
        {
            Child = content,
            Padding = new Thickness(8, 5, 8, 5),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = Application.Current.Resources["ControlStrokeColorDefaultBrush"] as Microsoft.UI.Xaml.Media.Brush,
            Background = Application.Current.Resources["AcrylicInAppFillColorDefaultBrush"] as Microsoft.UI.Xaml.Media.Brush
                         ?? Application.Current.Resources["SolidBackgroundFillColorBaseBrush"] as Microsoft.UI.Xaml.Media.Brush,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        var overlay = new Canvas { IsHitTestVisible = false };
        overlay.Children.Add(box);
        var host = new Grid();
        host.Children.Add(plot);
        host.Children.Add(overlay);

        // The plot raises the data X first; the move then bubbles here with the pixel position.
        plot.PointerDataXChanged += (_, x) =>
        {
            box.Visibility = double.IsFinite(x) ? Visibility.Visible : Visibility.Collapsed;
            if (double.IsFinite(x)) update(x);
        };
        host.PointerMoved += (_, e) =>
        {
            if (box.Visibility != Visibility.Visible) return;
            var p = e.GetCurrentPoint(host).Position;
            box.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = box.DesiredSize.Width, h = box.DesiredSize.Height;
            double left = p.X + 14 + w > host.ActualWidth ? p.X - 14 - w : p.X + 14;
            Canvas.SetLeft(box, Math.Max(0, left));
            Canvas.SetTop(box, Math.Clamp(p.Y - h / 2, 0, Math.Max(0, host.ActualHeight - h)));
        };
        host.PointerExited += (_, _) => box.Visibility = Visibility.Collapsed;
        return host;
    }

    /// <summary>RMSE vs thickness (everything else refit), the thickness range (RMSE within 10 % of its minimum)
    /// shaded.</summary>
    private static FrameworkElement ThicknessScanPlot(FilmSenseStudio.Analysis.ThicknessScan t)
    {
        var series = new List<Controls.PlotSeries>
        {
            new() { X = t.Thickness, Y = t.Mse, Name = "RMSE", Color = FsBlue, Thickness = 2, YAxisId = "Primary", YAxisLabel = "RMSE" },
            new() { X = t.Thickness, Y = t.Mse, Name = "/points", Color = FsBlue, IsScatter = true, MarkerSize = 5 },
        };
        var plot = new Controls.ScatterPlot { Height = 220, MinWidth = 560, ShowLegend = false };
        double lo = t.RangeLo, hi = t.RangeHi;
        bool open = t.RangeOpenLo || t.RangeOpenHi;
        string half = FormatRange((hi - lo) / 2);
        plot.ShadedRegions.Add(new Controls.PlotShadedRegion { X0 = lo, X1 = hi, Hatched = true });

        // Zoomed on the range: the plot spans about twice the range (half its width on each side), within the scan.
        double x0 = t.Thickness.Min(), x1 = t.Thickness.Max();
        double w = hi - lo;
        if (w > 0)
        {
            x0 = Math.Max(x0, lo - w / 2);
            x1 = Math.Min(x1, hi + w / 2);
        }

        var inView = Enumerable.Range(0, t.Thickness.Length).Where(i => t.Thickness[i] >= x0 && t.Thickness[i] <= x1).Select(i => t.Mse[i]).ToList();
        double y0 = inView.Count > 0 ? inView.Min() : t.Mse.Min(), y1 = inView.Count > 0 ? inView.Max() : t.Mse.Max();

        // The label sits at the top left of the visible view, off the hatch, as a draggable text annotation.
        double fx0 = t.Thickness.Min(), fx1 = t.Thickness.Max(), fy0 = t.Mse.Min(), fy1 = t.Mse.Max();
        var ann = new Controls.PlotTextAnnotation
        {
            Text = open ? $"Range ±{half}+ nm (open)" : $"Range ±{half} nm",
            X = fx0 + 0.02 * (fx1 - fx0),
            Y = fy0 + 0.95 * (fy1 - fy0),
        };
        plot.TextAnnotations.Add(ann);
        plot.XReferenceLines.Add((t.BestThickness, "", null));
        plot.SetSeriesAndRedraw(series, "Thickness [nm]", $"Thickness Range: {t.Layer}");
        // Starts zoomed out (the whole scan); double-click toggles between that and the range zoom.
        if (w > 0 && x1 > x0)
        {
            bool zoomed = false;
            plot.DoubleTapOverride = () =>
            {
                zoomed = !zoomed;
                (ann.X, ann.Y) = zoomed
                    ? (x0 + 0.02 * (x1 - x0), y0 + 0.95 * (y1 - y0))
                    : (fx0 + 0.02 * (fx1 - fx0), fy0 + 0.95 * (fy1 - fy0));
                if (zoomed) plot.SetVisibleXRange(x0, x1);
                else plot.ZoomExtents();
            };
        }

        return WithInfo("Thickness Range",
            "RMSE against the film's thickness. At each thickness the thickness is held and every other fit parameter " +
            "is refit, so the curve shows how well the data pins the thickness down. The hatched band is the thickness " +
            "range: the thicknesses whose RMSE stays within 10 % of the minimum. A narrow, deep minimum means a " +
            "well-determined thickness; a flat curve or a second dip means it is not. Double-click the plot to zoom in on " +
            "the range, and again to zoom back out.",
            WithHoverBox(plot, x =>
                $"{x:F1} nm\nRMSE {Interp(t.Thickness, t.Mse, x):F2}\n" +
                $"range {(t.RangeOpenLo ? "<" : "")}{lo:F1} – {hi:F1}{(t.RangeOpenHi ? "+" : "")} nm"));
    }

    /// <summary>A ± half-width with about 2 significant figures (0.15, 1.4, 15).</summary>
    private static string FormatRange(double v) =>
        v >= 10 ? v.ToString("F0") : v >= 1 ? v.ToString("F1") : v >= 0.1 ? v.ToString("F2") : v.ToString("G2");

    private static FontIcon SeverityGlyph(int severity) => new()
    {
        FontSize = 14,
        Glyph = severity switch { 2 => "\uE783", 1 => "\uE7BA", _ => "\uE73E" },   // error / warning / check
        Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(severity switch
        {
            2 => Windows.UI.Color.FromArgb(255, 229, 72, 77),
            1 => FsGold,
            _ => Windows.UI.Color.FromArgb(255, 76, 160, 110),
        }),
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, 2, 0, 0),
    };

    /// <summary>
    /// The Apply buttons of one rendered report. One runs at a time. Once one has changed the model, the others refer to
    /// layer positions and parameter keys of a model that is gone, so they wait for the report to run again; Refit and Add
    /// data stay, as they act on the model as it is now.
    /// </summary>
    private sealed class ReportApplies
    {
        private readonly List<(Button Button, bool KeepWhenStale)> _buttons = new();
        private readonly HashSet<Button> _done = new();

        /// <summary>Turns the dialog's tool buttons on and off around a run (null: none).</summary>
        public Action<bool>? ToolsEnabled { get; init; }

        public bool Running { get; private set; }

        public void Add(Button b, bool keepWhenStale)
        {
            _buttons.Add((b, keepWhenStale));
            Show(b, keepWhenStale);
        }

        public void Begin()
        {
            Running = true;
            ToolsEnabled?.Invoke(false);
            foreach (var (b, keep) in _buttons) Show(b, keep);
        }

        /// <summary>The run of <paramref name="b"/> ended: it is used up when <paramref name="done"/>, and the other buttons
        /// go stale when it changed the model.</summary>
        public void End(Button b, bool done, bool changedModel)
        {
            Running = false;
            if (done) _done.Add(b);
            if (changedModel) _stale = true;
            ToolsEnabled?.Invoke(true);
            foreach (var (x, keep) in _buttons) Show(x, keep);
        }

        private bool _stale;

        private void Show(Button b, bool keepWhenStale)
        {
            bool stale = _stale && !keepWhenStale && !_done.Contains(b);
            b.IsEnabled = !Running && !stale && !_done.Contains(b);
            if (stale) ToolTipService.SetToolTip(b, "The model has changed: run the report again.");
        }
    }

    /// <summary>What an Apply button of a rendered report acts on: the report (the model structure its actions refer to),
    /// the sample whose report it is (null: the active sample's model) and the buttons it runs one at a time with.</summary>
    private sealed record ApplyTarget(FilmSenseStudio.Analysis.ModelReport Report, FilmSenseStudio.Data.SampleEntry? Source,
        ReportApplies Applies);

    /// <summary>The one-click fix of a finding or summary line. Refit runs the fit; Add data appends datasets and makes
    /// film thickness per-sample, then fits; anything else changes the model of the sample the report is of (all samples'
    /// for a structure change) and asks for a refit.</summary>
    private Button MakeApplyButton(FilmSenseStudio.Analysis.ReportAction action, StackPanel body,
        FilmSenseStudio.Analysis.AnalysisSession session, ApplyTarget target)
    {
        bool addData = action.Kind == FilmSenseStudio.Analysis.ReportActionKind.AddDataForMsa;
        bool refit = action.Kind == FilmSenseStudio.Analysis.ReportActionKind.RefitModel;
        var apply = new Button { Content = addData ? "Add data…" : "Apply", MinWidth = 68, VerticalAlignment = VerticalAlignment.Top };
        var applies = target.Applies;
        applies.Add(apply, keepWhenStale: addData || refit);
        void Note(string text) => body.Children.Add(new TextBlock
        {
            Text = text, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        });

        apply.Click += async (_, _) =>
        {
            if (applies.Running) return;
            // One change at a time: a fit (this report's Refit, Auto MSA) or an extraction is still changing the model.
            if (session.IsBusy) { Note(FilmSenseStudio.Analysis.AnalysisSession.BusyMessage); return; }
            if (addData)
            {
                applies.Begin();
                bool appended = false;
                try
                {
                    var paths = await PickDataFilesAsync();
                    if (paths.Count == 0) return;
                    if (session.IsBusy) { Note(FilmSenseStudio.Analysis.AnalysisSession.BusyMessage); return; }   // started while picking
                    int added;
                    try { added = session.AppendFsData(paths); }
                    catch (System.Exception ex) { Note(ex.Message); return; }
                    if (added == 0) { Note("No data could be read from the selected file(s)."); return; }
                    appended = true;
                    applies.End(apply, done: true, changedModel: true);
                    if (_addDataInReport is { } run) await run(added);   // sets up the multi-sample fit and runs the report again
                }
                finally
                {
                    if (!appended) applies.End(apply, done: false, changedModel: false);
                }
                return;
            }

            // Every other action refers to the model the report was made on, and to the sample whose report it is.
            var source = refit ? null : target.Source;
            if (!refit && !session.IsReportCurrent(target.Report))
            {
                Note("The model has changed since this report. Run the report again.");
                return;
            }

            int sampleIndex = source == null ? -1 : session.Store.Samples.IndexOf(source);
            if (source != null && sampleIndex < 0)
            {
                Note("This sample is no longer in the analysis.");
                return;
            }

            bool ok = false, cancelled = false;
            applies.Begin();
            try
            {
                if (refit)
                {
                    // The analysis window and unticked LEDs, as the Fit button fits (FitAsync's default).
                    var fitted = await session.FitAsync();
                    (ok, cancelled) = (fitted.Succeeded, fitted.Cancelled);   // cancelled (Esc): the model is where the fit stopped, or as it was
                }
                else
                {
                    if (source != null && !ReferenceEquals(source, session.Store.ActiveSample)) session.SwitchActiveSample(sampleIndex);
                    ok = session.ApplyReportAction(action, target.Report);
                }
            }
            catch (System.Exception ex)
            {
                FilmSenseStudio.Services.AppLog.Error(refit ? "Report refit failed" : "Report action failed", ex);
                Note(ex.Message);
            }
            finally
            {
                applies.End(apply, done: true, changedModel: ok && !refit);
            }

            apply.Content = ok ? "Applied" : cancelled ? "Cancelled" : "Failed";
            if (ok && !refit)
            {
                string? name = source == null ? null : string.IsNullOrEmpty(source.Label) ? source.FileName : source.Label;
                Note(name == null ? "Applied. Fit, then run the report again." : $"Applied to {name}. Fit, then run the report again.");
            }
        };
        return apply;
    }

    /// <summary>Data files to append (same formats as Append FS Data).</summary>
    private static async Task<List<string>> PickDataFilesAsync()
    {
        string[] extensions = { ".fs", ".txt", ".dat", ".bin" };
        if (FilmSenseStudio.Tutorial.NativeOpenFileDialog.StartFolder(FilmSenseStudio.Services.LastFolder.Path) is { } start)
        {
            IntPtr hwnd = App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var picked = FilmSenseStudio.Tutorial.NativeOpenFileDialog.PickFiles(hwnd, start, "Add data", extensions);
            if (picked.Length > 0) FilmSenseStudio.Services.LastFolder.Note(picked[0]);
            return picked.ToList();
        }

        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            ViewMode = Windows.Storage.Pickers.PickerViewMode.List,
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
        };
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        if (App.MainWindow is not null)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var files = await picker.PickMultipleFilesAsync();
        var list = files.Select(f => f.Path).ToList();
        if (list.Count > 0) FilmSenseStudio.Services.LastFolder.Note(list[0]);
        return list;
    }

    // ---- Model validation: Parameter Sensitivity ------------------------

    private static readonly Windows.UI.Color FsRed = Windows.UI.Color.FromArgb(255, 0xA6, 0x19, 0x2E);
    private static readonly Windows.UI.Color FsBlue = Windows.UI.Color.FromArgb(255, 0x1F, 0x4E, 0x79);
    private static readonly Windows.UI.Color FsGold = Windows.UI.Color.FromArgb(255, 0xD4, 0xAF, 0x37);

    /// <summary>Fit-enabled, uncoupled parameters of the current model (raw key + friendly label).</summary>
    private static List<(string Raw, string Label)> FitEnabledParams()
    {
        var session = FilmSenseStudio.Services.AppServices.Analysis;
        var list = new List<(string, string)>();
        if (session.Model == null) return list;
        foreach (var kv in FilmSenseStudio.Optimization.Optimize.CollectAllParamsForModel(session.Model))
            if (kv.Value.Ref is { Fit: true } p && string.IsNullOrEmpty(p.CoupledTo))
                list.Add((kv.Key, session.FriendlyParameterName(kv.Key)));
        return list;
    }

    private async Task ShowSimpleMessageAsync(string title, string text)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
            CloseButtonText = "OK",
            XamlRoot = XamlRoot,
        };
        await dlg.ShowAsync();
    }

    private async void ParamSensitivity_Click(object sender, RoutedEventArgs e)
    {
        var session = FilmSenseStudio.Services.AppServices.Analysis;
        var fitParams = FitEnabledParams();
        if (fitParams.Count == 0)
        {
            await ShowSimpleMessageAsync("Parameter sensitivity",
                "No fit-enabled parameters. Check the Fit box on at least one parameter first — the sweep varies one parameter while (optionally) re-fitting the others.");
            return;
        }

        var allParams = FilmSenseStudio.Optimization.Optimize.CollectAllParamsForModel(session.Model);

        var paramCombo = new ComboBox { MinWidth = 260, Header = "Parameter" };
        foreach (var (raw, label) in fitParams)
            paramCombo.Items.Add(new ComboBoxItem { Content = label, Tag = raw });

        var minBox = new NumberBox { Header = "From", MinWidth = 110, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var maxBox = new NumberBox { Header = "To", MinWidth = 110, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
        var pointsBox = new NumberBox { Header = "Points", MinWidth = 90, Value = 60, Minimum = 5, Maximum = 1000, SmallChange = 10, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var refitCheck = new CheckBox
        {
            Content = "Re-fit the other parameters at each step",
            IsChecked = true,
        };
        ToolTipService.SetToolTip(refitCheck,
            "Checked: at every swept value the remaining fit parameters are re-optimized (the true uniqueness test — slower). Unchecked: the model is only re-evaluated.");

        void SeedRange()
        {
            if (paramCombo.SelectedItem is not ComboBoxItem { Tag: string raw }
                || !allParams.TryGetValue(raw, out var fp)) return;
            double v = fp.Ref.Value;
            if (Math.Abs(v) > 1e-9)
            {
                minBox.Value = Math.Min(0.5 * v, 1.5 * v);
                maxBox.Value = Math.Max(0.5 * v, 1.5 * v);
            }
            else
            {
                minBox.Value = fp.Ref.Min;
                maxBox.Value = fp.Ref.Max;
            }
        }
        paramCombo.SelectionChanged += (_, _) => SeedRange();
        paramCombo.SelectedIndex = 0;

        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
        var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, FontSize = 12 };
        var plot = new Controls.ScatterPlot { Width = 620, Height = 340, Visibility = Visibility.Collapsed };
        var copyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
        var copyGraph = new Button { Content = "Copy Graph" };
        var copyData = new Button { Content = "Copy Data" };
        copyRow.Children.Add(copyGraph);
        copyRow.Children.Add(copyData);
        copyGraph.Click += async (_, _) => await plot.CopyImageAsync();

        // Latest completed scan (Copy Data reads it; ONE handler regardless of how many runs).
        FilmSenseStudio.Analysis.AnalysisSession.SensitivityResult lastResult = null;
        string lastFriendly = null;
        copyData.Click += (_, _) =>
        {
            if (lastResult == null) return;
            var tsvOut = new StringBuilder();
            tsvOut.Append(lastFriendly ?? lastResult.ParamName).Append('\t').AppendLine("RMSE");
            for (int i = 0; i < lastResult.Values.Length; i++)
                tsvOut.Append(lastResult.Values[i].ToString("G9")).Append('\t').AppendLine(lastResult.FitDiff[i].ToString("G9"));
            var pkg = new DataPackage();
            pkg.SetText(tsvOut.ToString());
            Clipboard.SetContent(pkg);
        };

        var inputRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        inputRow.Children.Add(minBox);
        inputRow.Children.Add(maxBox);
        inputRow.Children.Add(pointsBox);

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(paramCombo);
        content.Children.Add(inputRow);
        content.Children.Add(refitCheck);
        content.Children.Add(progress);
        content.Children.Add(statusText);
        content.Children.Add(plot);
        content.Children.Add(copyRow);

        var dialog = new ContentDialog
        {
            Title = "Parameter sensitivity",
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 640 },
            PrimaryButtonText = "Run",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        using var cts = new CancellationTokenSource();
        dialog.Closed += (_, _) => { try { cts.Cancel(); } catch { } };
        bool running = false;

        dialog.PrimaryButtonClick += async (d, args) =>
        {
            args.Cancel = true;   // keep the dialog open; results render inside it
            if (running) return;
            if (session.IsBusy)
            {
                statusText.Text = FilmSenseStudio.Analysis.AnalysisSession.BusyMessage;
                statusText.Visibility = Visibility.Visible;
                return;
            }

            NumberBoxCommit.CommitAll(d.Content as DependencyObject);   // Enter fires before NumberBox publishes its text
            if (paramCombo.SelectedItem is not ComboBoxItem { Tag: string raw }) return;
            double lo = minBox.Value, hi = maxBox.Value;
            int pts = (int)Math.Round(pointsBox.Value);
            if (!double.IsFinite(lo) || !double.IsFinite(hi) || !(hi > lo))
            {
                statusText.Text = "The sweep range must have From < To.";
                statusText.Visibility = Visibility.Visible;
                return;
            }

            running = true;
            d.IsPrimaryButtonEnabled = false;
            paramCombo.IsEnabled = minBox.IsEnabled = maxBox.IsEnabled = pointsBox.IsEnabled = refitCheck.IsEnabled = false;
            progress.Value = 0;
            progress.IsIndeterminate = true;   // phase 1: convergence fit that establishes the minimum
            progress.Visibility = Visibility.Visible;
            statusText.Visibility = Visibility.Collapsed;
            plot.Visibility = Visibility.Collapsed;
            copyRow.Visibility = Visibility.Collapsed;

            try
            {
                var dq = DispatcherQueue;
                var result = await session.RunSensitivityScanAsync(raw, lo, hi, pts,
                    refitCheck.IsChecked == true,
                    p => dq.TryEnqueue(() =>
                    {
                        progress.IsIndeterminate = false;   // phase 2: the sweep itself
                        progress.Value = p * 100;
                    }),
                    cts.Token);

                if (result == null)
                {
                    statusText.Text = "The scan could not run (no data loaded, or the parameter was not found).";
                    statusText.Visibility = Visibility.Visible;
                    return;
                }

                string friendly = session.FriendlyParameterName(result.ParamName);
                var series = new List<Controls.PlotSeries>
                {
                    new()
                    {
                        X = result.Values, Y = result.FitDiff, Name = "RMSE",
                        Color = FsRed, Thickness = 2.2,
                        YAxisId = "Primary", YAxisLabel = "RMSE",
                    },
                };
                if (double.IsFinite(result.BestFitValue) && double.IsFinite(result.MinFitDiff))
                {
                    series.Add(new Controls.PlotSeries
                    {
                        X = new[] { result.BestFitValue }, Y = new[] { result.MinFitDiff },
                        Name = "Best fit", Color = FsBlue, IsScatter = true, MarkerSize = 10,
                        YAxisId = "Primary", YAxisLabel = "RMSE",
                    });
                }
                // Dashed line at 10% above the lowest RMSE on the plot (the sweep or the established fit).
                double minRmse = double.PositiveInfinity;
                foreach (double v in result.FitDiff)
                    if (double.IsFinite(v) && v < minRmse) minRmse = v;
                if (double.IsFinite(result.MinFitDiff) && result.MinFitDiff < minRmse) minRmse = result.MinFitDiff;
                plot.YReferenceLines.Clear();
                if (double.IsFinite(minRmse))
                    plot.YReferenceLines.Add((minRmse * 1.1, $"min × 1.1 = {minRmse * 1.1:G4}", null));

                plot.SetSeriesAndRedraw(series, friendly, "RMSE sensitivity");
                plot.Visibility = Visibility.Visible;

                int iMin = 0;
                for (int i = 1; i < result.FitDiff.Length; i++)
                    if (result.FitDiff[i] < result.FitDiff[iMin]) iMin = i;
                statusText.Text =
                    $"Established minimum (fit before the sweep): RMSE {result.MinFitDiff:G4} at {result.BestFitValue:G5}.   " +
                    $"Sweep minimum: RMSE {result.FitDiff[iMin]:G4} at {result.Values[iMin]:G5}. " +
                    "A single sharp valley at the established minimum means the parameter is uniquely determined; " +
                    "several similar valleys or a flat curve mean the data cannot pin it down.";
                statusText.Visibility = Visibility.Visible;

                lastResult = result;
                lastFriendly = friendly;
                copyRow.Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException)
            {
                // dialog closed mid-scan
            }
            finally
            {
                running = false;
                progress.IsIndeterminate = false;
                progress.Visibility = Visibility.Collapsed;
                d.IsPrimaryButtonEnabled = true;
                paramCombo.IsEnabled = minBox.IsEnabled = maxBox.IsEnabled = pointsBox.IsEnabled = refitCheck.IsEnabled = true;
            }
        };

        await dialog.ShowAsync();
    }

    // ---- Model validation: Correlation Matrix ---------------------------

    private async void CorrelationMatrix_Click(object sender, RoutedEventArgs e)
    {
        var session = FilmSenseStudio.Services.AppServices.Analysis;
        if (session.IsBusy)
        {
            await ShowSimpleMessageAsync("Correlation matrix", FilmSenseStudio.Analysis.AnalysisSession.BusyMessage);
            return;
        }

        // The dialog opens at once with a progress ring (the Jacobian takes a moment, and the dialog keeps the model from
        // being edited meanwhile); the matrix fills in when it is ready.
        string? copyText = null;
        var dialog = new ContentDialog
        {
            Title = "Correlation matrix",
            Content = new ProgressRing { IsActive = true, Width = 48, Height = 48, Margin = new Thickness(80) },
            PrimaryButtonText = "Copy Data",
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;   // stay open after copying
            if (copyText == null) return;
            var pkg = new DataPackage();
            pkg.SetText(copyText);
            Clipboard.SetContent(pkg);
        };
        var shown = dialog.ShowAsync();

        (string[] Names, double[,] Rho)? corr = null;
        string? failure = null;
        try
        {
            corr = await session.ComputeFitCorrelationAsync();   // the clones are taken here, only the Jacobian on a worker
        }
        catch (Exception ex)
        {
            FilmSenseStudio.Services.AppLog.Error("Correlation matrix failed", ex);
            failure = ex.Message;
        }

        if (corr == null)
        {
            dialog.Content = new TextBlock
            {
                Text = failure != null
                    ? $"The correlation matrix could not be computed: {failure}"
                    : "Needs data and at least TWO fit-enabled parameters (check their Fit boxes). The matrix shows how strongly each pair of parameters trades against the other in the fit.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 640,
            };
            await shown;
            return;
        }

        var (names, rho) = corr.Value;
        int n = names.Length;
        string[] compact = names.Select(session.CompactParameterName).ToArray();
        string[] friendly = names.Select(session.FriendlyParameterName).ToArray();

        // ---- heatmap grid: numbered rows/columns, |rho| tints toward FS red ----
        var grid = new Grid { ColumnSpacing = 2, RowSpacing = 2 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int j = 0; j < n; j++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i <= n; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        static FrameworkElement HeaderCell(string text, string tip)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 2, 4, 2),
            };
            if (!string.IsNullOrEmpty(tip)) ToolTipService.SetToolTip(tb, tip);
            return tb;
        }

        for (int j = 0; j < n; j++)
        {
            var h = HeaderCell((j + 1).ToString(), $"{j + 1}: {friendly[j]}");
            Grid.SetRow(h, 0);
            Grid.SetColumn(h, j + 1);
            grid.Children.Add(h);
        }

        bool showNumbers = n <= 14;
        for (int i = 0; i < n; i++)
        {
            var rowLabel = HeaderCell($"{i + 1}. {compact[i]}", friendly[i]);
            rowLabel.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetRow(rowLabel, i + 1);
            Grid.SetColumn(rowLabel, 0);
            grid.Children.Add(rowLabel);

            for (int j = 0; j < n; j++)
            {
                double r = rho[i, j];
                double t = i == j ? 0 : Math.Min(1, Math.Abs(r));
                var bg = i == j
                    ? Windows.UI.Color.FromArgb(28, 128, 128, 128)
                    : Windows.UI.Color.FromArgb((byte)(18 + 217 * t), FsRed.R, FsRed.G, FsRed.B);

                var cell = new Border
                {
                    Width = showNumbers ? 34 : 16,
                    Height = showNumbers ? 24 : 16,
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(bg),
                    CornerRadius = new CornerRadius(2),
                    BorderThickness = new Thickness(t >= 0.9 ? 1.5 : 0),
                    BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(FsGold),
                };
                if (showNumbers && i != j)
                {
                    cell.Child = new TextBlock
                    {
                        Text = Math.Round(100 * r).ToString("0"),
                        FontSize = 10,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                            t > 0.55 ? Microsoft.UI.Colors.White
                            : (Application.Current.Resources["TextFillColorPrimaryBrush"]
                                as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Gray),
                    };
                }
                ToolTipService.SetToolTip(cell,
                    i == j ? friendly[i] : $"{friendly[i]}  ↔  {friendly[j]}\nρ = {r:+0.000;-0.000}");
                Grid.SetRow(cell, i + 1);
                Grid.SetColumn(cell, j + 1);
                grid.Children.Add(cell);
            }
        }

        // ---- strongly correlated pairs + what to do about them ----
        var pairs = new List<(int I, int J, double R)>();
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
                if (Math.Abs(rho[i, j]) >= 0.9) pairs.Add((i, j, rho[i, j]));
        pairs.Sort((a, b) => Math.Abs(b.R).CompareTo(Math.Abs(a.R)));

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = "ρ × 100 for each parameter pair; deeper red = more strongly correlated (the pair trades against each other in the fit). Hover any cell for the full names.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            MaxWidth = 640,
        });
        content.Children.Add(new ScrollViewer
        {
            Content = grid,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 380,
            MaxWidth = 660,
        });

        if (pairs.Count > 0)
        {
            var warn = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, MaxWidth = 640 };
            var sb = new StringBuilder("Strongly correlated (|ρ| ≥ 0.90):\n");
            foreach (var (i, j, r) in pairs.Take(8))
                sb.AppendLine($"   • {friendly[i]}  ↔  {friendly[j]}   (ρ = {r:+0.00;-0.00})");
            if (pairs.Count > 8) sb.AppendLine($"   … and {pairs.Count - 8} more pairs");
            warn.Text = sb.ToString().TrimEnd();
            warn.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 229, 72, 77));
            content.Children.Add(warn);

            content.Children.Add(new TextBlock
            {
                Text = "These pairs produce nearly interchangeable changes to the modeled data, so the fit cannot determine both. " +
                       "Fix one of the two at a known value, couple one to the other (type '=' in its value box), " +
                       "or add data that separates them — another angle of incidence, a wider wavelength range, or reflection/transmission intensity.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                MaxWidth = 640,
            });
        }
        else
        {
            content.Children.Add(new TextBlock
            {
                Text = "No strongly correlated pairs (all |ρ| < 0.90) — the enabled parameters are independently determined by the data.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                MaxWidth = 640,
            });
        }

        var tsvOut = new StringBuilder();
        tsvOut.Append("Parameter");
        for (int j = 0; j < n; j++) tsvOut.Append('\t').Append(compact[j]);
        tsvOut.AppendLine();
        for (int i = 0; i < n; i++)
        {
            tsvOut.Append(compact[i]);
            for (int j = 0; j < n; j++) tsvOut.Append('\t').Append(rho[i, j].ToString("0.000"));
            tsvOut.AppendLine();
        }
        copyText = tsvOut.ToString();

        dialog.Content = content;
        dialog.IsPrimaryButtonEnabled = true;
        await shown;
    }
}
