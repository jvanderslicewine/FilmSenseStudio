#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FilmSenseStudio.Calibration;

/// <summary>
/// Settings of the factory Wavelength Calibration procedure: the wavelength-cal model file, the pads' starting
/// thicknesses, and which LED lineshape values the wavelength-cal fit varies (per instrument type). Production
/// policy, so an edit applies for this session only; <see cref="Save"/> makes it the default that every restart
/// returns to. (The Fit Diff limits and σ tolerances are the Production History's alarm settings.)
/// </summary>
public static class WvlCalProcedureSettings
{
    public static event Action? Changed;

    private const string ModelKey = "WvlCalProcedure.ModelPath";
    private const string PadsKey = "WvlCalProcedure.PadStartNm";
    private static string TermsKey(int ledCount) => $"WvlCalProcedure.Terms{ledCount}";

    private static string? _modelPath;
    private static double[]? _pads;
    private static readonly Dictionary<int, List<LineshapeTerm>> _terms = new();

    /// <summary>The wavelength-cal model file in use (default: the converted FS-1 model in the Wavelength Cal folder).</summary>
    public static string ModelPath
    {
        get => _modelPath ?? SavedModelPath;
        set
        {
            string v = string.IsNullOrWhiteSpace(value) ? WvlCalModel.DefaultPath : value;
            if (v == ModelPath) return;
            _modelPath = v;
            Changed?.Invoke();
        }
    }

    public static string SavedModelPath => Read(ModelKey) is { Length: > 0 } s ? s : WvlCalModel.DefaultPath;

    /// <summary>Starting thickness of each pad (nm), in <see cref="WvlCalModel.PadNames"/> order.</summary>
    public static double[] PadStartNm
    {
        get => (double[])(_pads ?? SavedPadStartNm).Clone();
        set
        {
            if (value.Length != WvlCalModel.PadNames.Length || value.Any(v => !(v > 0))) return;
            if (value.SequenceEqual(PadStartNm)) return;
            _pads = (double[])value.Clone();
            Changed?.Invoke();
        }
    }

    public static double[] SavedPadStartNm
    {
        get
        {
            var parts = (Read(PadsKey) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN)
                .ToArray();
            return parts.Length == WvlCalModel.PadNames.Length && parts.All(v => v > 0)
                ? parts : (double[])WvlCalModel.DefaultPadStartNm.Clone();
        }
    }

    /// <summary>The lineshape values the wavelength-cal fit varies on a system with <paramref name="ledCount"/> LEDs.</summary>
    public static List<LineshapeTerm> Terms(int ledCount) =>
        (_terms.TryGetValue(ledCount, out var t) ? t : SavedTerms(ledCount)).ToList();

    public static void SetTerms(int ledCount, IEnumerable<LineshapeTerm> terms)
    {
        var list = terms.Distinct().OrderBy(x => x.Led).ThenBy(x => x.Field).ToList();
        if (list.SequenceEqual(Terms(ledCount))) return;
        _terms[ledCount] = list;
        Changed?.Invoke();
    }

    public static List<LineshapeTerm> SavedTerms(int ledCount)
    {
        string? s = Read(TermsKey(ledCount));
        if (s == null) return WvlCalFit.DefaultTerms(ledCount);
        var list = new List<LineshapeTerm>();
        foreach (var tok in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = tok.Split(':');
            if (p.Length == 2 && int.TryParse(p[0], out int led) && int.TryParse(p[1], out int field) && led >= 0 && led < ledCount)
                list.Add(new LineshapeTerm(led, field));
        }
        return list;
    }

    /// <summary>True when anything in use differs from the saved defaults (it reverts on restart).</summary>
    public static bool Unsaved =>
        ModelPath != SavedModelPath || !PadStartNm.SequenceEqual(SavedPadStartNm)
        || new[] { 4, 8 }.Any(n => !Terms(n).SequenceEqual(SavedTerms(n)));

    public static void Save()
    {
        try
        {
            var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            values[ModelKey] = ModelPath;
            values[PadsKey] = string.Join(";", PadStartNm.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
            foreach (int n in new[] { 4, 8 })
                values[TermsKey(n)] = string.Join(";", Terms(n).Select(t => $"{t.Led}:{t.Field}"));
        }
        catch (Exception ex) { Services.AppLog.Error("Wavelength Calibration: saving the procedure settings failed", ex); }
        Changed?.Invoke();
    }

    private static string? Read(string key)
    {
        try { return Windows.Storage.ApplicationData.Current.LocalSettings.Values[key] as string; }
        catch { return null; }
    }
}
