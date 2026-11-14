#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Analysis;

/// <summary>One fitted parameter of a multi-sample analysis.</summary>
public sealed class MsaParam
{
    /// <summary>The parameter's key in a sample model ("n633.Layer1"), as <c>Optimize.CollectAllParamsForModel</c> names it.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The MSA fit's result name ("G.n633.Layer1", "Thickness.Layer1 [sample]").</summary>
    public string ResultName { get; set; } = string.Empty;

    /// <summary>The parameter's own name ("n633"): a stack edit that moves a layer changes the key's index but rarely
    /// leaves a same-named parameter at the old index, so key + name together identify the parameter.</summary>
    public string ParamName { get; set; } = string.Empty;

    /// <summary>Friendly name when recorded ("SiO2 — n633 (L1)").</summary>
    public string Display { get; set; } = string.Empty;

    public double Value { get; set; }

    /// <summary>90 % confidence limit (1.65 sigma), NaN when unavailable.</summary>
    public double Error { get; set; } = double.NaN;
}

/// <summary>
/// A completed multi-sample analysis (two or more samples fit together): when, which samples, the Fit Diffs, and the
/// values it found. Kept in the session's history (and saved with the project) so a later report can say which fixed
/// parameters — typically optical constants held for a map or dynamic fit — came from it.
/// </summary>
public sealed class MsaRecord
{
    public DateTime Time { get; set; }

    public List<string> Samples { get; set; } = new();

    public double FitDiff { get; set; } = double.NaN;

    public Dictionary<string, double> PerSampleFitDiff { get; set; } = new();

    /// <summary>Parameters shared by all samples (one value): the ones a later analysis can hold fixed.</summary>
    public List<MsaParam> Shared { get; set; } = new();

    /// <summary>Parameters fit per sample (key carries the " [sample]" suffix); listed for reference only.</summary>
    public List<MsaParam> PerSample { get; set; } = new();

    /// <summary>True when <paramref name="other"/> fit the same samples with the same shared parameters, i.e. it is a
    /// re-run of the same analysis that should replace this one rather than add to the history.</summary>
    public bool SameAnalysis(MsaRecord other) =>
        Samples.SequenceEqual(other.Samples, StringComparer.Ordinal)
        && Shared.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal)
            .SequenceEqual(other.Shared.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal), StringComparer.Ordinal);
}

/// <summary>Which fixed parameters of a reported analysis carry a value found by an earlier multi-sample analysis.</summary>
public static class MsaProvenance
{
    public sealed record Match(MsaRecord Record, MsaParam Param);

    /// <summary>One parameter of the reported model: its key, own name, value, and whether the reported fit varied it
    /// or it is coupled (derived from another parameter).</summary>
    public readonly record struct Candidate(string Key, string ParamName, double Value, bool Fit, bool Coupled);

    /// <summary>
    /// For each candidate held fixed (not fit, not coupled), the newest record holding the same key and parameter
    /// name decides: the parameter is marked when its value equals that record's value (relative 1e-9). An edited or
    /// refitted value therefore drops the mark; an older record never overrides a newer one.
    /// </summary>
    public static Dictionary<string, Match> Find(IReadOnlyList<MsaRecord> history, IEnumerable<Candidate> candidates)
    {
        var result = new Dictionary<string, Match>(StringComparer.Ordinal);
        if (history == null || history.Count == 0) return result;

        foreach (var c in candidates)
        {
            if (c.Fit || c.Coupled || !double.IsFinite(c.Value)) continue;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                var hit = history[i].Shared.FirstOrDefault(p => p.Key == c.Key && p.ParamName == c.ParamName);
                if (hit == null) continue;
                if (Same(hit.Value, c.Value)) result[c.Key] = new Match(history[i], hit);
                break;
            }
        }

        return result;
    }

    private static bool Same(double a, double b) =>
        a == b || Math.Abs(a - b) <= 1e-9 * Math.Max(Math.Abs(a), Math.Abs(b));
}
