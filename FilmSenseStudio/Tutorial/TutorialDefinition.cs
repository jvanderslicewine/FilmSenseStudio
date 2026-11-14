using System.Collections.Generic;

namespace FilmSenseStudio.Tutorial;

/// <summary>Declarative tutorial: metadata + ordered steps. New tutorials are additive registry entries.</summary>
public sealed class TutorialDefinition
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }

    /// <summary>Relative path under Assets/Tutorials (e.g. TransparentFilm/SiO2_on_Si.fs).</summary>
    public string? SampleAssetRelativePath { get; init; }

    /// <summary>File name the user should pick in the Tutorials folder.</summary>
    public string? SampleFileName { get; init; }

    /// <summary>Optional version marker for a future What's New filter (e.g. "1.0.11").</summary>
    public string? IntroducedInVersion { get; init; }

    public required IReadOnlyList<TutorialStep> Steps { get; init; }
}
