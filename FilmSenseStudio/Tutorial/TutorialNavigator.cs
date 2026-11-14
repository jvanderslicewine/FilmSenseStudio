using System;

namespace FilmSenseStudio.Tutorial;

/// <summary>Routes tutorial start requests from Options to the Dashboard coach host.</summary>
public static class TutorialNavigator
{
    public static event Action<string>? TutorialRequested;

    public static void RequestTutorial(string tutorialId)
    {
        if (string.IsNullOrWhiteSpace(tutorialId)) return;
        TutorialRequested?.Invoke(tutorialId);
    }
}
