using System;
using System.Collections.Generic;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Measurement;

/// <summary>Running statistics for a single tracked parameter in a dynamic acquisition.</summary>
public sealed class DynamicParameterStats
{
    public string Name { get; init; } = string.Empty;
    public IReadOnlyList<double> Values => _values;
    private readonly List<double> _values = new();

    public double Last { get; private set; }
    public double Min { get; private set; } = double.NaN;
    public double Max { get; private set; } = double.NaN;
    public double Mean { get; private set; }
    public double StdDev { get; private set; }

    internal void Add(double value)
    {
        _values.Add(value);
        Last = value;
        Min = double.IsNaN(Min) ? value : Math.Min(Min, value);
        Max = double.IsNaN(Max) ? value : Math.Max(Max, value);

        // Incremental mean/variance (Welford).
        int n = _values.Count;
        double delta = value - Mean;
        Mean += delta / n;
        double delta2 = value - Mean;
        _m2 += delta * delta2;
        StdDev = n > 1 ? Math.Sqrt(_m2 / (n - 1)) : 0.0;
    }

    private double _m2;
}

/// <summary>Immutable summary of one tracked parameter (snapshot for the UI thread).</summary>
public sealed record DynamicStatSnapshot(string Name, double Last, double Mean, double StdDev, double Min, double Max);

/// <summary>
/// Accumulates dynamic measurement points (time-series) for live plotting and running statistics.
/// All state is guarded by an internal lock and exposed only via thread-safe snapshots, so the
/// producing instrument thread and the consuming UI thread never touch shared collections directly.
/// </summary>
public sealed class DynamicSeries
{
    private readonly object _gate = new();
    private readonly List<double> _times = new();
    private readonly List<string> _names = new();
    private readonly Dictionary<string, DynamicParameterStats> _parameters = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Diagnostics.Stopwatch _clock = new();   // arrival time, for a stream without the instrument's Time
    private double _timeOffset;   // added to the instrument's Time once it went backwards

    /// <summary>Raised after a point is added or the series is cleared. Fires on the calling thread; marshal to UI yourself.</summary>
    public event EventHandler? Updated;

    public int Count
    {
        get { lock (_gate) return _times.Count; }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _clock.Reset();
            _timeOffset = 0;
            _times.Clear();
            _names.Clear();
            _parameters.Clear();
        }
        Updated?.Invoke(this, EventArgs.Empty);   // the views drop the old points now, not at the next point
    }

    /// <summary>Adds a point at the instrument's own time for it (its streamed "Time": seconds from Start Dynamic on its
    /// measurement clock, as its copy of the run has them), or, without one, when it arrived (points come in bunches).</summary>
    public void Add(FsDynamicPoint point)
    {
        double instrumentTime = double.NaN;
        foreach (var p in point.Parameters)
            if (string.Equals(p.Name, "Time", StringComparison.OrdinalIgnoreCase)) instrumentTime = p.Value;
        lock (_gate)
        {
            if (_times.Count == 0) _clock.Restart();
            double t = _clock.Elapsed.TotalSeconds;
            if (double.IsFinite(instrumentTime))
            {
                // A clock that went backwards (a restarted acquisition) carries on from the last point.
                if (_times.Count > 0 && instrumentTime + _timeOffset < _times[^1]) _timeOffset = _times[^1] - instrumentTime;
                t = instrumentTime + _timeOffset;
            }
            _times.Add(t);

            foreach (var p in point.Parameters)
            {
                if (!_parameters.TryGetValue(p.Name, out var stats))
                {
                    stats = new DynamicParameterStats { Name = p.Name };
                    _parameters[p.Name] = stats;
                    _names.Add(p.Name);
                }

                stats.Add(p.Value);
            }
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Thread-safe snapshot of the tracked parameter names (insertion order).</summary>
    public IReadOnlyList<string> GetNames()
    {
        lock (_gate) return new List<string>(_names);
    }

    /// <summary>Thread-safe snapshot of a parameter's running statistics, or null if unknown.</summary>
    public DynamicStatSnapshot? GetStats(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        lock (_gate)
        {
            if (!_parameters.TryGetValue(name, out var s)) return null;
            return new DynamicStatSnapshot(s.Name, s.Last, s.Mean, s.StdDev, s.Min, s.Max);
        }
    }

    /// <summary>Thread-safe snapshot of the time/value arrays for a parameter (for plotting).</summary>
    public (double[] X, double[] Y) GetSeries(string name)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(name) || !_parameters.TryGetValue(name, out var s))
                return (Array.Empty<double>(), Array.Empty<double>());

            var values = s.Values;
            int n = Math.Min(_times.Count, values.Count);
            var x = new double[n];
            var y = new double[n];
            for (int i = 0; i < n; i++)
            {
                x[i] = _times[i];
                y[i] = values[i];
            }

            return (x, y);
        }
    }

    /// <summary>
    /// Thread-safe snapshot of EVERY tracked parameter at once: the time array plus each parameter's
    /// value array, both truncated to the common length min(times, values). Used to rebuild the
    /// dynamic dataset in memory (so the Analysis window never depends on the instrument's binary save).
    /// </summary>
    public (double[] Times, Dictionary<string, double[]> Values) GetSnapshot()
    {
        lock (_gate)
        {
            var values = new Dictionary<string, double[]>(_names.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var name in _names)
            {
                var s = _parameters[name];
                int n = Math.Min(_times.Count, s.Values.Count);
                var y = new double[n];
                for (int i = 0; i < n; i++) y[i] = s.Values[i];
                values[name] = y;
            }

            var times = new double[_times.Count];
            _times.CopyTo(times);
            return (times, values);
        }
    }

    /// <summary><see cref="GetSnapshot"/> of the latest point only (its time, and each parameter's value then: NaN when it
    /// had none), for the live current-point spectrum without copying the whole run.</summary>
    public (double[] Times, Dictionary<string, double[]> Values) GetLatest()
    {
        lock (_gate)
        {
            var values = new Dictionary<string, double[]>(_names.Count, StringComparer.OrdinalIgnoreCase);
            int n = _times.Count;
            if (n == 0) return (Array.Empty<double>(), values);
            foreach (var name in _names)
            {
                var s = _parameters[name];
                values[name] = new[] { s.Values.Count >= n ? s.Values[n - 1] : double.NaN };
            }
            return (new[] { _times[n - 1] }, values);
        }
    }

    /// <summary>Thread-safe copy of one parameter's value array (truncated to the time count); false if unknown.</summary>
    public bool TryGetValues(string name, out double[] values)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(name) || !_parameters.TryGetValue(name, out var s))
            {
                values = Array.Empty<double>();
                return false;
            }

            int n = Math.Min(_times.Count, s.Values.Count);
            values = new double[n];
            for (int i = 0; i < n; i++) values[i] = s.Values[i];
            return true;
        }
    }
}
