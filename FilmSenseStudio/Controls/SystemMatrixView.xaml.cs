#nullable enable
using System;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.Services;
using FilmSenseStudio.SystemModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Controls;

/// <summary>
/// The Matrix tab of System Model mode: the model system matrix of one LED (rows = detectors 1-4, columns = Stokes
/// S0..S3, normalized to M11, as <see cref="Analysis.AnalysisSession.SystemGenerated"/>) and its inverse (rows =
/// Stokes, columns = detectors: Stokes = inverse · detector signals). Refreshed on every generate while shown.
/// Store keeps every LED's current matrices; Difference then shows current − stored, so a parameter being scrolled
/// shows how far each element has moved from the stored state.
/// </summary>
public sealed partial class SystemMatrixView : UserControl
{
    private const double CellWidth = 104, HeaderWidth = 40;
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    // The chosen LED, the stored matrices and the difference switch, kept across rebuilds of the panel. The stored
    // matrices belong to one System Model analysis (another file or simulation drops them).
    private static int s_led;
    private static SystemModelState? s_storedFor;
    private static double[]?[] s_storedMatrix = Array.Empty<double[]?>();
    private static double[]?[] s_storedInverse = Array.Empty<double[]?>();
    private static DateTime s_storedAt;
    private static bool s_difference;

    private readonly TextBlock[] _matrix = new TextBlock[16];
    private readonly TextBlock[] _inverse = new TextBlock[16];
    private TextBlock _matrixTitle = null!, _inverseTitle = null!, _inverseNote = null!;
    private bool _syncingLeds;

    public SystemMatrixView()
    {
        InitializeComponent();
        Cards.Children.Add(Card("System matrix", "Rows: detectors 1–4 · columns: Stokes S0–S3 · normalized to M11",
            new[] { "D1", "D2", "D3", "D4" }, new[] { "S0", "S1", "S2", "S3" }, _matrix, out _matrixTitle, out _));
        Cards.Children.Add(Card("Inverse system matrix", "Rows: Stokes S0–S3 · columns: detectors 1–4",
            new[] { "S0", "S1", "S2", "S3" }, new[] { "D1", "D2", "D3", "D4" }, _inverse, out _inverseTitle, out _inverseNote));

        var session = AppServices.Analysis;
        EventHandler onChange = (_, _) => RunOnUi(RefreshIfShown);
        Loaded += (_, _) =>
        {
            session.GeneratedChanged += onChange;
            session.SystemModelChanged += onChange;
            RefreshIfShown();
        };
        Unloaded += (_, _) =>
        {
            session.GeneratedChanged -= onChange;
            session.SystemModelChanged -= onChange;
        };
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => RefreshIfShown());
    }

    private void RefreshIfShown()
    {
        if (Visibility == Visibility.Visible) Refresh();
    }

    /// <summary>Re-reads the selected LED's model matrix and recomputes the inverse.</summary>
    public void Refresh()
    {
        var session = AppServices.Analysis;
        var s = session.CurrentSystemModel;
        if (s == null) return;
        if (!ReferenceEquals(s, s_storedFor) || s_storedMatrix.Length != s.LedCount) ClearStored();
        SyncLeds(s);

        bool stored = s_storedFor != null;
        bool diff = stored && s_difference;
        DifferenceToggle.IsEnabled = stored;
        DifferenceToggle.IsChecked = diff;
        HintText.Text = stored ? $"Stored {s_storedAt:HH:mm:ss}" : string.Empty;
        _matrixTitle.Text = diff ? "System matrix − stored" : "System matrix";
        _inverseTitle.Text = diff ? "Inverse system matrix − stored" : "Inverse system matrix";

        int led = Math.Clamp(s_led, 0, Math.Max(0, s.LedCount - 1));
        var gen = session.SystemGenerated;
        double[]? a = led < gen.Length ? gen[led] : null;
        double[]? inv = a != null ? Matrix4.Invert(a) : null;
        double[]? refA = diff ? s_storedMatrix[led] : null, refInv = diff ? s_storedInverse[led] : null;
        for (int k = 0; k < 16; k++)
        {
            _matrix[k].Text = a == null || (diff && refA == null) ? "—" : diff ? FormatDifference(a[k] - refA![k]) : Format(a[k]);
            _inverse[k].Text = inv == null || (diff && refInv == null) ? "—" : diff ? FormatDifference(inv[k] - refInv![k]) : Format(inv[k]);
        }
        _inverseNote.Text = a == null ? "No model matrix (check the beam-splitter plates)."
            : inv == null ? "The matrix is singular: it has no inverse."
            : diff && refInv == null ? "The stored matrix had no inverse."
            : "Rows: Stokes S0–S3 · columns: detectors 1–4";
    }

    /// <summary>Keeps every LED's current matrix and inverse, and shows the difference from them.</summary>
    private void Store_Click(object sender, RoutedEventArgs e)
    {
        var session = AppServices.Analysis;
        var s = session.CurrentSystemModel;
        if (s == null) return;
        var gen = session.SystemGenerated;
        s_storedMatrix = new double[]?[s.LedCount];
        s_storedInverse = new double[]?[s.LedCount];
        for (int i = 0; i < s.LedCount; i++)
        {
            var a = i < gen.Length ? gen[i] : null;
            s_storedMatrix[i] = (double[]?)a?.Clone();
            s_storedInverse[i] = a != null ? Matrix4.Invert(a) : null;
        }
        s_storedFor = s;
        s_storedAt = DateTime.Now;
        s_difference = true;
        Refresh();
    }

    private void DifferenceToggle_Click(object sender, RoutedEventArgs e)
    {
        s_difference = DifferenceToggle.IsChecked == true;
        Refresh();
    }

    private static void ClearStored()
    {
        s_storedFor = null;
        s_storedMatrix = Array.Empty<double[]?>();
        s_storedInverse = Array.Empty<double[]?>();
        s_difference = false;
    }

    private void SyncLeds(SystemModelState s)
    {
        var labels = s.Data.Wavelengths.Select(w => $"{w:0.#} nm").ToList();
        _syncingLeds = true;
        try
        {
            if (!labels.SequenceEqual(LedCombo.Items.OfType<string>()))
            {
                LedCombo.Items.Clear();
                foreach (var l in labels) LedCombo.Items.Add(l);
            }
            LedCombo.SelectedIndex = labels.Count == 0 ? -1 : Math.Clamp(s_led, 0, labels.Count - 1);
        }
        finally { _syncingLeds = false; }
    }

    private void LedCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLeds || LedCombo.SelectedIndex < 0) return;
        s_led = LedCombo.SelectedIndex;
        Refresh();
    }

    /// <summary>Side by side when both fit, else stacked.</summary>
    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double card = HeaderWidth + 4 * CellWidth + 16;
        Cards.Orientation = e.NewSize.Width >= 2 * card + Cards.Spacing + 24 ? Orientation.Horizontal : Orientation.Vertical;
    }

    private static string Format(double v) => !double.IsFinite(v) ? "—"
        : Math.Abs(v) >= 1000 ? v.ToString("0.0000E+0", Ci)
        : v.ToString("0.000000", Ci);

    /// <summary>A signed difference: 0 when unchanged, small ones in E-notation so a 1e-7 change still shows.</summary>
    private static string FormatDifference(double d) => !double.IsFinite(d) ? "—"
        : d == 0 ? "0"
        : Math.Abs(d) < 1e-3 || Math.Abs(d) >= 1000 ? d.ToString("+0.000E+0;-0.000E+0", Ci)
        : d.ToString("+0.000000;-0.000000", Ci);

    /// <summary>A titled 4×4 grid with row and column headers; its value cells go into <paramref name="cells"/>.</summary>
    private static StackPanel Card(string title, string note, string[] rows, string[] cols, TextBlock[] cells,
        out TextBlock titleText, out TextBlock noteText)
    {
        Brush Res(string key) => (Brush)Application.Current.Resources[key];
        var panel = new StackPanel { Spacing = 4 };
        titleText = new TextBlock { Text = title, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        panel.Children.Add(titleText);
        noteText = new TextBlock { Text = note, FontSize = 12, Foreground = Res("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap,
            MaxWidth = HeaderWidth + 4 * CellWidth };
        panel.Children.Add(noteText);

        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4, Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(HeaderWidth) });
        for (int c = 0; c < 4; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CellWidth) });
        for (int r = 0; r < 5; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBlock Header(string text) => new()
        {
            Text = text, FontSize = 12, Foreground = Res("TextFillColorSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        for (int c = 0; c < 4; c++)
        {
            var h = Header(cols[c]);
            Grid.SetColumn(h, c + 1);
            grid.Children.Add(h);
        }
        for (int r = 0; r < 4; r++)
        {
            var h = Header(rows[r]);
            Grid.SetRow(h, r + 1);
            grid.Children.Add(h);
            for (int c = 0; c < 4; c++)
            {
                var text = new TextBlock
                {
                    Text = "—", FontFamily = new FontFamily("Consolas"), FontSize = 15,
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                };
                var cell = new Border
                {
                    Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(3),
                    Background = Res("CardBackgroundFillColorDefaultBrush"),
                    BorderBrush = Res("CardStrokeColorDefaultBrush"), BorderThickness = new Thickness(1),
                    Child = text,
                };
                Grid.SetRow(cell, r + 1);
                Grid.SetColumn(cell, c + 1);
                grid.Children.Add(cell);
                cells[4 * r + c] = text;
            }
        }
        panel.Children.Add(grid);
        return panel;
    }

    private void RunOnUi(Action action)
    {
        if (DispatcherQueue is null || DispatcherQueue.HasThreadAccess) action();
        else DispatcherQueue.TryEnqueue(() => action());
    }
}
