using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;

namespace FilmSenseStudio.Tutorial;

/// <summary>Maps stable <see cref="TutorialTargetIds"/> to live FrameworkElements for TeachingTip targeting.</summary>
public sealed class TutorialTargetRegistry
{
    public static TutorialTargetRegistry Current { get; } = new();

    private readonly Dictionary<string, WeakReference<FrameworkElement>> _targets =
        new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler? Changed;

    public void Register(string targetId, FrameworkElement element)
    {
        if (string.IsNullOrWhiteSpace(targetId) || element is null) return;
        _targets[targetId] = new WeakReference<FrameworkElement>(element);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Unregister(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return;
        if (_targets.Remove(targetId))
            Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Unregisters only if <paramref name="element"/> is still the registered target. Use from
    /// Unloaded handlers of elements that SHARE a key (e.g. per-row registrations): a stale row
    /// unloading must not clobber the registration a newer element has since taken over.
    /// </summary>
    public void Unregister(string targetId, FrameworkElement element)
    {
        if (string.IsNullOrWhiteSpace(targetId) || element is null) return;
        if (_targets.TryGetValue(targetId, out var weak)
            && weak.TryGetTarget(out var current)
            && !ReferenceEquals(current, element))
            return;   // someone else owns the key now
        Unregister(targetId);
    }

    /// <summary>All currently-live registrations (dead weak references skipped). For the Tutorial
    /// Builder's capture mode, which highlights every targetable control on screen.</summary>
    public IReadOnlyList<KeyValuePair<string, FrameworkElement>> Snapshot()
    {
        var list = new List<KeyValuePair<string, FrameworkElement>>();
        foreach (var kv in _targets)
            if (kv.Value.TryGetTarget(out var el) && el is not null)
                list.Add(new(kv.Key, el));
        return list;
    }

    public FrameworkElement? Resolve(string? targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return null;
        if (!_targets.TryGetValue(targetId, out var weak)) return null;
        if (weak.TryGetTarget(out var el) && el is not null)
            return el;
        _targets.Remove(targetId);
        return null;
    }
}
