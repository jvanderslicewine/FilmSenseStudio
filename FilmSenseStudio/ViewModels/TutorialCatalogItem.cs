using FilmSenseStudio.Tutorial;
using Microsoft.UI.Xaml;

namespace FilmSenseStudio.ViewModels;

/// <summary>One row in the Options → Tutorials catalog.</summary>
public sealed class TutorialCatalogItem
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public bool IsCompleted { get; init; }

    public string StartLabel => "Start";
    public Visibility CompletedVisibility => IsCompleted ? Visibility.Visible : Visibility.Collapsed;

    public static TutorialCatalogItem From(TutorialDefinition def)
        => new()
        {
            Id = def.Id,
            Title = def.Title,
            Description = def.Description,
            IsCompleted = TutorialProgressStore.Current.IsCompleted(def.Id),
        };
}
