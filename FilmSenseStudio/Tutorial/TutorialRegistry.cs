using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmSenseStudio.Tutorial;

/// <summary>
/// All in-app tutorials: the built-in catalog plus user-authored ones from
/// <see cref="CustomTutorialStore"/> (created with the Tutorial Builder). Call
/// <see cref="Reload"/> after saving/deleting a custom tutorial.
/// </summary>
public static class TutorialRegistry
{
    private static readonly IReadOnlyList<TutorialDefinition> BuiltIn =
    [
        TransparentFilmTutorial.Create(),
    ];

    private static IReadOnlyList<TutorialDefinition> _custom = CustomTutorialStore.LoadAll();

    /// <summary>Raised when the custom set is reloaded (lists showing tutorials should refresh).</summary>
    public static event EventHandler? Changed;

    public static IReadOnlyList<TutorialDefinition> Tutorials
        => [.. BuiltIn, .. _custom.Where(c => !BuiltIn.Any(b => Same(b.Id, c.Id)))];

    public static IReadOnlyList<TutorialDefinition> BuiltInTutorials => BuiltIn;
    public static IReadOnlyList<TutorialDefinition> CustomTutorials => _custom;

    public static bool IsBuiltIn(string? id) => BuiltIn.Any(t => Same(t.Id, id));

    public static void Reload()
    {
        _custom = CustomTutorialStore.LoadAll();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static TutorialDefinition? Find(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : Tutorials.FirstOrDefault(t => Same(t.Id, id));

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
