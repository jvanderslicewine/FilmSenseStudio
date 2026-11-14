#nullable enable
using System;
using System.Collections.Generic;

namespace FilmSenseStudio.Services;

/// <summary>
/// Application-wide chronological undo/redo (Ctrl+Z / Ctrl+Y). Any domain (the analysis model,
/// Plot Studio, ...) participates by pushing an entry BEFORE it mutates state, carrying:
/// a snapshot of the state as it was (<c>beforeState</c>), a <c>capture</c> delegate that reads
/// the domain's CURRENT state, and a <c>restore</c> delegate that applies a snapshot. Undo then
/// captures "now" for redo, restores "before", and moves the entry to the redo stack (redo is
/// symmetric) — so one uniform mechanism serves fits, parameter edits, and plot-styling moves.
///
/// UI-thread only (all mutations originate there). Rapid repeats of the same gesture (wheel
/// nudges, slider drags) coalesce by key so one Ctrl+Z undoes the whole burst.
/// </summary>
public sealed class UndoService
{
    public static UndoService Instance { get; } = new();

    private const int MaxDepth = 50;
    private static readonly TimeSpan CoalesceWindow = TimeSpan.FromSeconds(1.5);

    private sealed class Entry
    {
        public string Description = string.Empty;
        public string? CoalesceKey;
        public DateTime Time;
        public Func<object?> Capture = null!;
        public Action<object?> Restore = null!;
        public object? State;   // the snapshot this entry restores when invoked
    }

    private readonly List<Entry> _undo = new();
    private readonly List<Entry> _redo = new();

    /// <summary>Raised whenever the stacks change (for menu enablement / status text).</summary>
    public event Action? Changed;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Description of what Ctrl+Z would undo next (null when nothing).</summary>
    public string? NextUndoDescription => _undo.Count > 0 ? _undo[^1].Description : null;

    /// <summary>
    /// Records that <paramref name="description"/> is ABOUT to mutate a domain whose state was
    /// <paramref name="beforeState"/>. A non-null <paramref name="coalesceKey"/> merges rapid
    /// repeats (same key within 1.5 s) into the FIRST entry, keeping its original before-state.
    /// </summary>
    public void Push(string description, object? beforeState, Func<object?> capture, Action<object?> restore, string? coalesceKey = null)
    {
        var now = DateTime.UtcNow;
        if (coalesceKey != null && _undo.Count > 0)
        {
            var top = _undo[^1];
            if (top.CoalesceKey == coalesceKey && now - top.Time < CoalesceWindow)
            {
                top.Time = now;          // extend the burst; keep the ORIGINAL before-state
                _redo.Clear();
                Changed?.Invoke();
                return;
            }
        }

        _undo.Add(new Entry
        {
            Description = description,
            CoalesceKey = coalesceKey,
            Time = now,
            Capture = capture,
            Restore = restore,
            State = beforeState,
        });
        while (_undo.Count > MaxDepth) _undo.RemoveAt(0);
        _redo.Clear();
        Changed?.Invoke();
    }

    public bool Undo() => Move(_undo, _redo);

    public bool Redo() => Move(_redo, _undo);

    private bool Move(List<Entry> from, List<Entry> to)
    {
        while (from.Count > 0)
        {
            var e = from[^1];
            from.RemoveAt(from.Count - 1);
            try
            {
                object? current = e.Capture();
                e.Restore(e.State);
                e.State = current;       // the entry now REDOES (or re-undoes) to where we were
                e.CoalesceKey = null;    // never merge into an already-travelled entry
                to.Add(e);
                Changed?.Invoke();
                return true;
            }
            catch
            {
                // A broken entry (e.g. its context is gone) must never wedge Ctrl+Z: drop it
                // and try the next one.
            }
        }

        Changed?.Invoke();
        return false;
    }

    /// <summary>Drops entries whose context has been torn down (e.g. on project close).</summary>
    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        Changed?.Invoke();
    }
}
