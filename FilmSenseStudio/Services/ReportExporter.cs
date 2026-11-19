#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis.Reporting;
using Microsoft.UI.Xaml.Controls;
#if !HAS_UNO
using Microsoft.Web.WebView2.Core;
#endif

namespace FilmSenseStudio.Services;

/// <summary>
/// Turns a <see cref="ReportDocument"/> into files: the self-contained HTML page (fonts and logo embedded), shown in a
/// WebView2 for the preview, and printed to PDF by that same WebView2 (Chromium's PDF printer — vector text and plots,
/// embedded fonts). The WebView2 runtime ships with Windows 11; without it the HTML export still works.
/// </summary>
public static class ReportExporter
{
    private static byte[]? _headingFont, _bodyFont, _logo;
    private static int _navigation;

    public static string Html(ReportDocument doc)
    {
        _headingFont ??= ReadAsset("Fonts", "FilmSense-LightStandard.ttf");
        _bodyFont ??= ReadAsset("Fonts", "GoogleSansFlex_24pt-Regular.ttf");
        _logo ??= ReadAsset("FS-Monogram_black.png");
        return ReportHtmlWriter.Write(doc, _headingFont, _bodyFont, _logo);
    }

    private static byte[]? ReadAsset(params string[] parts)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", Path.Combine(parts));
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

#if !HAS_UNO
    /// <summary>True when the WebView2 runtime is installed (preview and PDF available).</summary>
    public static bool RuntimeAvailable
    {
        get
        {
            try
            {
                return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>Shows <paramref name="html"/> in <paramref name="view"/> (through a temp file: NavigateToString is
    /// limited to 2 MB) and waits until the page and its fonts have loaded. Returns the temp file's path.</summary>
    public static async Task<string> ShowAsync(WebView2 view, string html)
    {
        string dir = Path.Combine(Path.GetTempPath(), "FilmSenseStudio", "Report");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "AnalysisReport.html");
        await File.WriteAllTextAsync(path, html, new System.Text.UTF8Encoding(false));

        await view.EnsureCoreWebView2Async();
        var core = view.CoreWebView2;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // A unique query per navigation: a superseded navigation's completion must not count as this one's.
        string tag = $"?v={++_navigation}";
        string uri = new Uri(path).AbsoluteUri + tag;
        void OnCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (sender.Source?.EndsWith(tag, StringComparison.Ordinal) == true) done.TrySetResult(e.IsSuccess);
        }

        core.NavigationCompleted += OnCompleted;
        try
        {
            core.Navigate(uri);
            await Task.WhenAny(done.Task, Task.Delay(15000));
        }
        finally
        {
            core.NavigationCompleted -= OnCompleted;
        }

        // The embedded fonts decode asynchronously; the PDF must not catch the fallback font.
        for (int i = 0; i < 40; i++)
        {
            string status = await core.ExecuteScriptAsync("document.fonts.status");
            if (status.Contains("loaded", StringComparison.Ordinal)) break;
            await Task.Delay(50);
        }

        return path;
    }

    /// <summary>Prints the page shown in <paramref name="view"/> to a PDF: Letter or A4, 0.5 in margins, backgrounds,
    /// page numbers in the footer (no file path).</summary>
    public static async Task<bool> SavePdfAsync(WebView2 view, string path, string title, bool a4)
    {
        var core = view.CoreWebView2;
        if (core == null) return false;
        var settings = core.Environment.CreatePrintSettings();
        settings.Orientation = CoreWebView2PrintOrientation.Portrait;
        settings.PageWidth = a4 ? 8.27 : 8.5;
        settings.PageHeight = a4 ? 11.69 : 11.0;
        settings.MarginTop = settings.MarginBottom = settings.MarginLeft = settings.MarginRight = 0.5;
        settings.ShouldPrintBackgrounds = true;
        settings.ShouldPrintHeaderAndFooter = true;
        settings.HeaderTitle = title;
        settings.FooterUri = string.Empty;
        return await core.PrintToPdfAsync(path, settings);
    }
#else
    // macOS: the report page is exported as HTML; the in-app preview and PDF printing use Edge's WebView2 (Windows).
    public static bool RuntimeAvailable => false;

    public static async Task<string> ShowAsync(Microsoft.UI.Xaml.Controls.WebView2 view, string html)
    {
        string dir = Path.Combine(Path.GetTempPath(), "FilmSenseStudio", "Report");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "AnalysisReport.html");
        await File.WriteAllTextAsync(path, html, new System.Text.UTF8Encoding(false));
        return path;
    }

    public static Task<bool> SavePdfAsync(Microsoft.UI.Xaml.Controls.WebView2 view, string path, string title, bool a4) =>
        Task.FromResult(false);
#endif
}
