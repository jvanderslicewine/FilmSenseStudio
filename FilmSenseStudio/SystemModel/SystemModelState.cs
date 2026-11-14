#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.SystemModel;

/// <summary>
/// Everything a System Model analysis holds: the instrument-matrix data and the selected record, the system
/// parameters, the four beam-splitter chips, which LEDs take part, and the latest fit results.
/// </summary>
public sealed class SystemModelState
{
    public InstrumentMatrixData Data { get; set; } = new();
    public int RecordIndex { get; set; }
    public SystemParameters Parameters { get; set; } = SystemParameters.CreateDefault(0);
    public List<BeamSplitterChip> BeamSplitters { get; set; } = new();
    public bool[] IncludedLeds { get; set; } = Array.Empty<bool>();

    public SystemFitResult? LastFit { get; set; }
    public SystemBatchResult? LastBatch { get; set; }

    public InstrumentMatrixRecord Record => Data.Records[Math.Clamp(RecordIndex, 0, Data.Records.Count - 1)];
    public int LedCount => Data.Wavelengths.Length;
    public int[] FitLeds => Enumerable.Range(0, LedCount).Where(i => i < IncludedLeds.Length && IncludedLeds[i]).ToArray();

    public static SystemModelState Create(InstrumentMatrixData data)
    {
        int n = data.Wavelengths.Length;
        var s = new SystemModelState
        {
            Data = data,
            Parameters = SystemParameters.CreateDefault(n),
            IncludedLeds = Enumerable.Repeat(true, n).ToArray(),
        };
        for (int k = 1; k <= 4; k++) s.BeamSplitters.Add(new BeamSplitterChip { Name = $"BS{k}" });
        return s;
    }

    /// <summary>The selected record's measured matrices for <paramref name="leds"/>, 16 values each (row-major).</summary>
    public double[] MeasuredVector(int[] leds)
    {
        var v = new double[16 * leds.Length];
        for (int k = 0; k < leds.Length; k++)
        {
            var a = Record.Matrices[leds[k]];
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++) v[16 * k + 4 * i + j] = a[i, j];
        }
        return v;
    }
}

/// <summary>Result of one System Model fit.</summary>
public sealed class SystemFitResult
{
    /// <summary>Fit Diff over all fitted LEDs (FS-1 definition: sqrt(Σr²/n) over the 16 matrix elements per LED).</summary>
    public double FitDiff { get; init; }

    /// <summary>Fit Diff per LED (NaN where the LED was not fitted).</summary>
    public double[] LedFitDiff { get; init; } = Array.Empty<double>();

    public List<SystemFitValue> Values { get; init; } = new();
    public double[,]? Correlation { get; init; }
    public bool Cancelled { get; init; }

    /// <summary>"Joint fit" or "FS-1 fit sequence".</summary>
    public string Method { get; init; } = "";

    /// <summary>Why the fit could not run (empty when it ran).</summary>
    public string Error { get; init; } = "";
}

/// <summary>One fitted quantity: display name, value, 90 % error bar (NaN when unavailable) and LED (-1 = all LEDs).</summary>
public sealed record SystemFitValue(string Key, string Name, double Value, double Error, int Led);

/// <summary>The keys fitted values are reported under: "Key@led" (per LED), "Key" (same for all LEDs), "Key.ck"
/// (λ-series coefficient), "BSn.key" (beam-splitter chip), and "FitDiff@led".</summary>
public static class SystemKeys
{
    /// <summary>The key without its "@led" suffix.</summary>
    public static string Base(string key)
    {
        int at = key.LastIndexOf('@');
        return at > 0 ? key[..at] : key;
    }

    /// <summary>The LED of a per-LED key, or -1.</summary>
    public static int Led(string key)
    {
        int at = key.LastIndexOf('@');
        return at > 0 && int.TryParse(key[(at + 1)..], out int led) ? led : -1;
    }

    /// <summary>Display name of a base key ("RotDet" → "Detector rotation", "RotDet.c1" → "Detector rotation c1").</summary>
    public static string Label(SystemParameters p, string baseKey)
    {
        if (baseKey == "FitDiff") return "Fit Diff";
        foreach (var sp in p.All)
        {
            if (baseKey == sp.Key) return sp.Label;
            if (baseKey.StartsWith(sp.Key + ".c", StringComparison.Ordinal)) return $"{sp.Label} {baseKey[(sp.Key.Length + 1)..]}";
        }
        return baseKey;   // beam-splitter chip parameters: "BS1.Thickness.Layer1"
    }
}

/// <summary>Fits of every record (STcal_auto): per record time, temperatures, Fit Diff and each fitted value, plus
/// FS-1's logged values for comparison.</summary>
public sealed class SystemBatchResult
{
    public double[] TimeHours { get; init; } = Array.Empty<double>();
    public double[] Temperature { get; init; } = Array.Empty<double>();
    public double[] SourceTemperature { get; init; } = Array.Empty<double>();
    public double[] FitDiff { get; init; } = Array.Empty<double>();
    public Dictionary<string, double[]> Series { get; init; } = new();
    public Dictionary<string, double[]> Fs1Series { get; init; } = new();
    public string Method { get; init; } = "";
    public int Completed { get; init; }
}
