#nullable enable
using System;
using System.Collections.Generic;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// The user's Additional Parameters list (derived results such as "n at 633 nm"), shared by the Results panel,
/// which shows them for the current point, and the map, which offers each of them as a map quantity.
/// Persisted in local settings.
/// </summary>
public static class AdditionalParameters
{
    // ".v2": lists saved under the old key are dropped, so everyone starts from the new default.
    private const string DefsKey = "Results.AdditionalParams.v2";
    private const string LastWlKey = "Results.AdditionalParams.LastWl";
    private const double DefaultWavelength = 633.0;

    private static List<AdditionalParamDef>? _defs;
    private static double? _lastWavelength;

    /// <summary>Raised when an entry is added or removed.</summary>
    public static event EventHandler? Changed;

    public static IReadOnlyList<AdditionalParamDef> Definitions => _defs ??= LoadDefs();

    public static void Add(AdditionalParamDef def)
    {
        (_defs ??= LoadDefs()).Add(def with { UserAdded = true });
        SaveDefs();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Remove(AdditionalParamDef def)
    {
        if ((_defs ??= LoadDefs()).Remove(def))
        {
            SaveDefs();
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>The wavelength most recently used when adding a parameter: the prefill for the next Add, and the
    /// wavelength of entries saved before each entry carried its own.</summary>
    public static double LastWavelength
    {
        get => _lastWavelength ??= LoadLastWavelength();
        set
        {
            if (!double.IsFinite(value) || value <= 0 || Math.Abs(LastWavelength - value) <= 1e-12) return;
            _lastWavelength = value;
            try
            {
                Windows.Storage.ApplicationData.Current.LocalSettings.Values[LastWlKey] = value;
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private static List<AdditionalParamDef> LoadDefs()
    {
        try
        {
            // Once the user adds or removes anything, their list is kept (an empty list stays empty).
            if (Windows.Storage.ApplicationData.Current.LocalSettings.Values[DefsKey] is string text)
                return DerivedQuantities.Parse(text);
        }
        catch
        {
            // Settings unavailable - use the default.
        }

        // Default: n of the current model's top layer.
        return new List<AdditionalParamDef>
        {
            new(AdditionalParamKind.NAtWavelength, AdditionalParamDef.TopLayer, UserAdded: true, Wavelength: DefaultWavelength),
        };
    }

    private static void SaveDefs()
    {
        try
        {
            Windows.Storage.ApplicationData.Current.LocalSettings.Values[DefsKey] = DerivedQuantities.Serialize(_defs!);
        }
        catch
        {
            // Best effort.
        }
    }

    private static double LoadLastWavelength()
    {
        try
        {
            if (Windows.Storage.ApplicationData.Current.LocalSettings.Values[LastWlKey] is double d && d > 0)
                return d;
        }
        catch
        {
            // Best effort.
        }

        return DefaultWavelength;
    }
}
