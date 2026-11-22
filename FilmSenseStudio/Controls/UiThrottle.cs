using System;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace FilmSenseStudio.Controls;

/// <summary>
/// Runs an action on the UI thread at most once per interval, however often it is requested and from whatever thread.
/// A fast Real Time stream asks for a redraw on every point; one full redraw per point, each over the whole series, queued
/// up faster than the UI could draw them and kept it busy long after Stop. Requests made while one is pending join it.
/// </summary>
internal sealed class UiThrottle
{
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly Action _action;
    private int _pending;

    public UiThrottle(DispatcherQueue dispatcher, Action action, int intervalMs = 250)
    {
        _dispatcher = dispatcher;
        _action = action;
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        _timer.Tick += (_, _) =>
        {
            Interlocked.Exchange(ref _pending, 0);   // first: a request during the action schedules the next run
            _action();
        };
    }

    /// <summary>Asks for the action; it runs within the interval, once for every request made until then.</summary>
    public void Request()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;
        if (_dispatcher.HasThreadAccess) _timer.Start();
        else _dispatcher.TryEnqueue(() => _timer.Start());
    }
}
