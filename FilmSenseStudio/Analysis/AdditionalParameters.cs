#nullable enable
using System;
using System.Collections.Generic;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// The user's Additional Parameters list (derived results such as "n at 633 nm"), shared by the Results panel,
/// which shows them for the current point, and the map, which offers each of them as a map quantity.
/// The list belongs to the model it was made for: a new model (<see cref="AnalysisSession.NewModelLoaded"/>) and a
/// restart start it over at the default. Only the last wavelength used (the Add prefill) is kept in local settings.
/// </summary>
public static class AdditionalParameters
{
    private const string LastWlKey = "Results.AdditionalParams.LastWl";
    private const double DefaultWavelength = 633.0;

    private static List<AdditionalParamDef>? _defs;
    private static double? _lastWavelength;

    /// <summary>Raised when an entry is added or removed, or the list starts over.</summary>
    public static event EventHandler? Changed;

    public static IReadOnlyList<AdditionalParamDef> Definitions => _defs ??= DefaultDefs();

    public static void Add(AdditionalParamDef def)
    {
        (_defs ??= DefaultDefs()).Add(def with { UserAdded = true });
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Remove(AdditionalParamDef def)
    {
        if ((_defs ??= DefaultDefs()).Remove(def)) Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Back to the default list: a new model was loaded.</summary>
    public static void Reset()
    {
        _defs = DefaultDefs();
        Changed?.Invoke(null, EventArgs.Empty);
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

    /// <summary>The default: n of the current model's top layer.</summary>
    private static List<AdditionalParamDef> DefaultDefs() => new()
    {
        new(AdditionalParamKind.NAtWavelength, AdditionalParamDef.TopLayer, UserAdded: true, Wavelength: DefaultWavelength),
    };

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
