using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Storage;

namespace FilmSenseStudio.Tutorial;

/// <summary>Persists which tutorials the user has completed (LocalSettings).</summary>
public sealed class TutorialProgressStore
{
    public static TutorialProgressStore Current { get; } = new();

    private const string KeyCompleted = "Tutorial.CompletedIds";

    private readonly HashSet<string> _completed = new(StringComparer.OrdinalIgnoreCase);

    private TutorialProgressStore() => Load();

    public event EventHandler? Changed;

    public bool IsCompleted(string tutorialId)
        => !string.IsNullOrWhiteSpace(tutorialId) && _completed.Contains(tutorialId);

    public void MarkCompleted(string tutorialId)
    {
        if (string.IsNullOrWhiteSpace(tutorialId)) return;
        if (!_completed.Add(tutorialId)) return;
        Persist();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ClearCompleted(string tutorialId)
    {
        if (string.IsNullOrWhiteSpace(tutorialId)) return;
        if (!_completed.Remove(tutorialId)) return;
        Persist();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Load()
    {
        try
        {
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(KeyCompleted, out var v)
                && v is string s
                && !string.IsNullOrWhiteSpace(s))
            {
                foreach (var id in s.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    _completed.Add(id);
            }
        }
        catch
        {
            // Unpackaged / no storage: in-memory only.
        }
    }

    private void Persist()
    {
        try
        {
            ApplicationData.Current.LocalSettings.Values[KeyCompleted] =
                string.Join('|', _completed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        }
        catch
        {
            // Ignore persistence failures.
        }
    }
}
