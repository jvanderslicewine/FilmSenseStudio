using System;

namespace FilmSenseStudio.Services;

/// <summary>Routes navigation requests to the setup wizard from Options and other pages.</summary>
public static class SetupNavigator
{
    public static event Action? WizardRequested;

    public static void RequestWizard() => WizardRequested?.Invoke();
}
