using System;
using Windows.Storage;

namespace FilmSenseStudio.Services;

/// <summary>
/// Persisted analysis preferences shown under "Analysis Settings" in Options. Currently exposes
/// Auto-Fit: when enabled, the model in the Analysis window is fit to the data automatically after
/// a measurement completes.
/// </summary>
public sealed class AnalysisSettings
{
    public static AnalysisSettings Current { get; } = new();

    private const string KeyAutoFit = "Analysis.AutoFit";
    private const string KeyLedQuadrature = "Analysis.LedQuadrature";
    private const string KeyOfferFormatUpgrade = "Analysis.OfferFormatUpgrade";
    private const string KeyRoughnessStealing = "Analysis.RoughnessStealing";
    private const string KeyRoughStealDefault = "Analysis.RoughStealDefault";
    private const string KeyShowMsaTable = "Analysis.ShowMsaTable";

    private bool _autoFit = true;
    private bool _offerFormatUpgrade = true;
    private bool _roughnessStealing = true;
    private bool _showMsaTable;
    private string _roughnessStealingUserDefault = string.Empty;
    private Data.LedQuadratureDensity _ledQuadrature = Data.LedQuadratureDensity.FilmSense;

    private AnalysisSettings() => Load();

    public event EventHandler? Changed;

    public bool AutoFit
    {
        get => _autoFit;
        set => SetValue(ref _autoFit, value, KeyAutoFit);
    }

    /// <summary>The Analysis panel's MSA table (its Options menu): every multi-sample parameter, per sample.</summary>
    public bool ShowMsaTable
    {
        get => _showMsaTable;
        set => SetValue(ref _showMsaTable, value, KeyShowMsaTable);
    }

    /// <summary>When true (default), opening a file with an old/non-compliant extension offers to
    /// rename it to the app's format (.fs data, .nk layer, .mod model, .proj project).</summary>
    public bool OfferFormatUpgrade
    {
        get => _offerFormatUpgrade;
        set => SetValue(ref _offerFormatUpgrade, value, KeyOfferFormatUpgrade);
    }

    /// <summary>
    /// LEGACY FALLBACK only: models now carry their own <c>RoughnessStealingEnabled</c> (stored in
    /// projects/models); this global applies solely to legacy files saved before the per-model
    /// flag existed, preserving whatever behavior they had. No UI edits it anymore.
    /// </summary>
    public bool RoughnessStealing
    {
        get => _roughnessStealing;
        set => SetValue(ref _roughnessStealing, value, KeyRoughnessStealing);
    }

    /// <summary>
    /// The user's saved thickness-approach preference: "" (choose automatically per dataset),
    /// "Standard", or "Stealing". Set when the user changes the roughness layer's Thickness
    /// Approach dropdown and confirms "Make default".
    /// </summary>
    public string RoughnessStealingUserDefault
    {
        get => _roughnessStealingUserDefault;
        set => SetValue(ref _roughnessStealingUserDefault, value ?? string.Empty, KeyRoughStealDefault);
    }

    /// <summary>
    /// Chooses the roughness thickness approach for freshly opened data (applied to the MODEL —
    /// saved projects keep their own stored approach): an explicit user default wins; otherwise
    /// LED-instrument data (FS-4/FS-8, a handful of wavelengths) uses the classic Standard
    /// convention and full-spectrum data uses Stealing.
    /// </summary>
    public bool ResolveRoughnessApproachForData(int wavelengthCount)
        => RoughnessStealingUserDefault switch
        {
            "Stealing" => true,
            "Standard" => false,
            _ => wavelengthCount > 12,
        };

    /// <summary>
    /// LED-lineshape integration in the forward model. FilmSense (FS-1's own adaptive integration)
    /// is the default so Fit Diff / results / error bars match FS-1; High accuracy is FS Studio's
    /// original sampling, and Average/Sparse trade resolution for roughly 2x/4x faster evaluations.
    /// </summary>
    public Data.LedQuadratureDensity LedQuadrature
    {
        get => _ledQuadrature;
        set
        {
            if (_ledQuadrature == value) return;
            _ledQuadrature = value;
            TryPersist(KeyLedQuadrature, (int)value);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SetValue<T>(ref T field, T value, string key)
    {
        if (Equals(field, value)) return;
        field = value;
        TryPersist(key, value);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Load()
    {
        try
        {
            var v = ApplicationData.Current.LocalSettings.Values;
            if (v.TryGetValue(KeyAutoFit, out var a) && a is bool av) _autoFit = av;
            if (v.TryGetValue(KeyOfferFormatUpgrade, out var f) && f is bool fv) _offerFormatUpgrade = fv;
            if (v.TryGetValue(KeyRoughnessStealing, out var r) && r is bool rv) _roughnessStealing = rv;
            if (v.TryGetValue(KeyRoughStealDefault, out var rd) && rd is string rds) _roughnessStealingUserDefault = rds;
            if (v.TryGetValue(KeyShowMsaTable, out var mt) && mt is bool mtv) _showMsaTable = mtv;
            if (v.TryGetValue(KeyLedQuadrature, out var q) && q is int qv
                && Enum.IsDefined(typeof(Data.LedQuadratureDensity), qv))
                _ledQuadrature = (Data.LedQuadratureDensity)qv;
        }
        catch
        {
            // Unpackaged / no storage: use defaults.
        }
    }

    private static void TryPersist(string key, object? value)
    {
        if (value is null) return;
        try
        {
            ApplicationData.Current.LocalSettings.Values[key] = value;
        }
        catch
        {
            // Ignore persistence failures.
        }
    }
}
