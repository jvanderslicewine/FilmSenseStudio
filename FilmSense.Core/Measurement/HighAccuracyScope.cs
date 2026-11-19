#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Measurement;

/// <summary>
/// High accuracy = the FS-1's Zone Average (v2 cmd 133): each measurement averages the two polarizer zones.
/// FS Studio sets it for one measurement, run or map, and puts the instrument's own setting back afterwards.
/// </summary>
public sealed class HighAccuracyScope
{
    private readonly IFsApiService _api;
    private readonly int? _before;

    private HighAccuracyScope(IFsApiService api, int? before, int? during)
    {
        _api = api;
        _before = before;
        During = during;
    }

    /// <summary>The instrument can do it: firmware 9.02 (cmd 133) and a polarizer motor.</summary>
    public static bool IsAvailable(IFsApiService api) => api.Api2Info is { HasPolarizerMotor: true } info && info.Supports(133);

    /// <summary>The instrument's Zone Average while the scope is open (0 none, 1 single, 2 single and dynamic); null without one.</summary>
    public int? During { get; }

    /// <summary>The instrument has no Zone Average (older firmware, no polarizer motor).</summary>
    public bool Unavailable => _before is null;

    /// <summary>Single measurements are zone averaged.</summary>
    public bool Single => During >= 1;

    /// <summary>Real-time (dynamic) measurements are zone averaged.</summary>
    public bool Dynamic => During >= 2;

    /// <param name="dynamic">For a real-time run (2); otherwise single measurements (at least 1).</param>
    public static async Task<HighAccuracyScope> BeginAsync(IFsApiService api, bool on, bool dynamic)
    {
        // Instrument calls never take a token: cancelling one mid-reply would desynchronize the socket.
        var none = CancellationToken.None;
        int? before = await api.ZoneAverageAsync(null, none);
        int? during = before;
        if (before is int z0)
        {
            int want = !on ? 0 : dynamic ? 2 : Math.Max(z0, 1);
            if (want != z0) during = await api.ZoneAverageAsync(want, none);
        }
        return new HighAccuracyScope(api, before, during);
    }

    /// <summary>Puts the instrument's own setting back.</summary>
    public async Task EndAsync()
    {
        if (_before is not int z || During == z) return;
        try { await _api.ZoneAverageAsync(z, CancellationToken.None); }
        catch { /* the instrument keeps this setting until it restarts */ }
    }
}
