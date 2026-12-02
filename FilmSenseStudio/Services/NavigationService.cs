using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace FilmSenseStudio.Services;

/// <summary>
/// Thin wrapper around a <see cref="Frame"/> that the shell uses to navigate between
/// the dashboard and secondary pages (Settings, etc.).
/// </summary>
public sealed class NavigationService
{
    private readonly Frame _frame;

    public NavigationService(Frame frame)
    {
        _frame = frame;
    }

    public bool CanGoBack => _frame.CanGoBack;

    public bool Navigate(Type pageType, object? parameter = null)
    {
        // Skip only when already on the page AND no fresh parameter is being delivered.
        if (_frame.Content?.GetType() == pageType && parameter is null)
        {
            return false;
        }

        try
        {
            return _frame.Navigate(pageType, parameter, new EntranceNavigationTransitionInfo());
        }
        catch (Exception ex)
        {
            // The page couldn't be created: the one showing stays (the frame's NavigationFailed has the cause too).
            AppLog.Error($"Navigation to {pageType.FullName} failed", ex);
            return false;
        }
    }

    public void GoBack()
    {
        if (_frame.CanGoBack)
        {
            _frame.GoBack();
        }
    }
}
