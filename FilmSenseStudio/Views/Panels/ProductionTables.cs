#nullable enable
using System;
using System.Linq;
using FilmSenseStudio.Production;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views.Panels;

/// <summary>
/// Table builders shared by the spectrometer calibration's Results, the Production History and the
/// Wavelength Calibration procedure: the per-LED lineshape table and the step-value table, each value
/// marked against the production check (bold red when outside the limits; hover shows the production
/// average and range).
/// </summary>
internal static class ProductionTables
{
    public static Microsoft.UI.Xaml.Media.Brush ThemeBrush(string key) =>
        (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[key];

    public static TextBlock Cell(string text, int col, int row, bool header = false)
    {
        var t = new TextBlock
        {
            Text = text,
            FontSize = header ? 11 : 12,
            FontWeight = header ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };
        if (!header) t.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
        Grid.SetColumn(t, col);
        Grid.SetRow(t, row);
        return t;
    }

    // ---- the LED table ----------------------------------------------------------------------------------

    public static readonly double[] LedTableWidths = { 52, 66, 52, 48, 48, 52, 52, 56, 56 };

    /// <summary>Display format per field — S signed, the mixing terms to 3 decimals, the rest 2.</summary>
    public static string FieldFormat(int f) => f == ProductionCheck.FAsym ? "+0.000;-0.000"
        : f is ProductionCheck.FMixL or ProductionCheck.FMixR ? "F3" : "F2";

    /// <summary>The fit error is shown as Fit Diff (×1000), like the Results tab.</summary>
    public static double FieldScale(int f) => f == ProductionCheck.FErr ? 1000.0 : 1.0;

    public static string FieldText(int f, double v) => (v * FieldScale(f)).ToString(FieldFormat(f));

    public static string FieldHeader(int f) => f == ProductionCheck.FEn ? "P (nm)" : ProductionCheck.FieldName(f);

    /// <summary>Header cell for a field (Fit Diff explains itself on hover).</summary>
    public static TextBlock FieldHeaderCell(int f, int col)
    {
        var h = Cell(FieldHeader(f), col, 0, header: true);
        if (f == ProductionCheck.FErr)
            ToolTipService.SetToolTip(h, "Fit quality: RMS residual of the lineshape fit over its window ÷ fitted amplitude, " +
                                         "×1000 (same scale as the analysis Fit Diff). Lower is better.");
        return h;
    }

    /// <summary>The Results-style table: LED | P (nm) | W | E_L | E_R | E_L2 | E_R2 | S [| Fit Diff], one row
    /// per LED, each value marked against <paramref name="check"/>. <paramref name="fields"/> defaults to
    /// <see cref="ProductionCheck.CheckedFields"/>.</summary>
    public static Grid LedTable(int ledCount, Func<int, int, string> text, ProductionCheck.CheckResult? check, int[]? fields = null)
    {
        fields ??= ProductionCheck.CheckedFields;
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 2 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LedTableWidths[0]) });
        for (int k = 0; k < fields.Length; k++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LedTableWidths[Math.Min(k + 1, LedTableWidths.Length - 1)]) });
        for (int r = 0; r <= ledCount; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        grid.Children.Add(Cell("LED", 0, 0, header: true));
        for (int k = 0; k < fields.Length; k++) grid.Children.Add(FieldHeaderCell(fields[k], k + 1));
        for (int i = 0; i < ledCount; i++)
        {
            grid.Children.Add(Cell($"LED {i + 1}", 0, i + 1));
            for (int k = 0; k < fields.Length; k++)
            {
                var tb = Cell(text(i, k), k + 1, i + 1);
                MarkCheck(tb, check, i, fields[k]);
                grid.Children.Add(tb);
            }
        }
        return grid;
    }

    /// <summary>Marks a value against the production check: bold red when outside the limits; hover shows
    /// the production average and range.</summary>
    public static void MarkCheck(TextBlock tb, ProductionCheck.CheckResult? check, int led, int field)
    {
        if (check?.Cells.FirstOrDefault(c => c.Led == led && c.Field == field) is not { } c) return;
        MarkOutside(tb, c.State == ProductionCheck.CheckState.Outside);
        ToolTipService.SetToolTip(tb, CheckTip(c));
    }

    /// <summary>Hover text for a checked LED value: the production average and allowed range.</summary>
    public static string CheckTip(ProductionCheck.CheckCell c)
    {
        bool err = c.Field == ProductionCheck.FErr;
        double scale = FieldScale(c.Field);
        string fmt = FieldFormat(c.Field);
        return c.State switch
        {
            ProductionCheck.CheckState.Within or ProductionCheck.CheckState.Outside =>
                $"Production History ({c.N} Units)\n" +
                $"Average: {(c.Mean * scale).ToString(fmt)}\n" +
                $"{c.K:0.##}σ Range: " + (err
                    ? $"≤ {(c.Hi * scale).ToString(fmt)}"
                    : $"{(c.Lo * scale).ToString(fmt)} – {(c.Hi * scale).ToString(fmt)}"),
            ProductionCheck.CheckState.NotEnoughData => $"Production History: only {c.N} unit(s) — at least 3 needed",
            _ => "Not compared — the mixing terms are not held at one value on every LED",
        };
    }

    public static void MarkOutside(TextBlock tb, bool outside)
    {
        if (!outside) return;
        tb.Foreground = ThemeBrush("SystemFillColorCriticalBrush");
        tb.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
    }

    // ---- step values ------------------------------------------------------------------------------------

    /// <summary>Hover text for a checked step value: the production average and allowed range.</summary>
    public static string ValueTip(ProductionCheck.ValueCheck c)
    {
        string F(double v) => CalStageKind.Format(c.Name, v);
        bool fitDiff = CalStageKind.IsFitDiff(c.Name);
        return c.State switch
        {
            ProductionCheck.CheckState.Within or ProductionCheck.CheckState.Outside =>
                $"Production History ({c.N} Units)\nAverage: {F(c.Mean)}\n{c.K:0.##}σ Range: " +
                (fitDiff ? $"≤ {F(c.Hi)}" : $"{F(c.Lo)} – {F(c.Hi)}") + (fitDiff ? "\n(Fit Diff ×1000)" : ""),
            _ => $"Production History: only {c.N} unit(s) — at least 3 needed",
        };
    }

    /// <summary>A step's values as a two-row table (names, then values), each value marked against the
    /// production check; a Fit Diff over the step's fixed limit is bold red with the limit on hover.</summary>
    public static Grid StageTable(CalStage stage, System.Collections.Generic.IReadOnlyList<ProductionCheck.ValueCheck>? checks)
    {
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 1 };
        var names = stage.Values.Keys.ToList();
        for (int c = 0; c < names.Count; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < names.Count; c++)
        {
            string name = names[c];
            grid.Children.Add(Cell(CalStageKind.IsFitDiff(name) ? name + " ×1000" : name, c, 0, header: true));
            grid.Children.Add(StageValueCell(stage, name, checks, c, 1));
        }
        return grid;
    }

    /// <summary>One step value, marked against the production check and (for the limited Fit Diff) the
    /// step's fixed limit; hover explains both.</summary>
    public static TextBlock StageValueCell(CalStage stage, string name, System.Collections.Generic.IReadOnlyList<ProductionCheck.ValueCheck>? checks,
        int col, int row)
    {
        var v = Cell(CalStageKind.Format(name, stage.Values[name]), col, row);
        string? tip = null;
        if (checks?.FirstOrDefault(x => x.Name == name) is { } check)
        {
            MarkOutside(v, check.State == ProductionCheck.CheckState.Outside);
            tip = ValueTip(check);
        }
        if (name == LimitedValue(stage) && stage.Limit is { } limit)
        {
            bool over = stage.Values[name] > limit;
            MarkOutside(v, over);
            tip = $"Limit: ≤ {limit * 1000:0.###} (×1000) — {(over ? "OVER the limit" : "within")}" + (tip != null ? "\n\n" + tip : "");
        }
        if (tip != null) ToolTipService.SetToolTip(v, tip);
        return v;
    }

    /// <summary>The value a step's fixed limit applies to: the Fit Diff (the lineshape fit's for the
    /// wavelength-cal fit), or null.</summary>
    public static string? LimitedValue(CalStage stage) =>
        stage.Kind == CalStageKind.WvlModelFit ? CalStageKind.LineshapeFitDiff : CalStageKind.FitDiff;
}
