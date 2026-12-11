using FilmSenseStudio.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace FilmSenseStudio;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon("Assets/AppIcon.ico");

        // Apply the persisted (default Dark) theme to the whole window subtree.
        ThemeService.Initialize(RootGrid);

        // The shell, or (only while the build switch is on, for a computer not licensed at start) the activation screen
        // (licensing spec §8.12a). A successful activation, load or check then opens the shell without a restart.
        var licensing = LicensingService.Current;
        ContentHost.Child = licensing is null || licensing.ShellShown ? new Views.ShellPage() : new Views.ActivationPage();
        if (licensing != null) licensing.ShellRequested += OnShellRequested;

        // The caption buttons (minimize / maximize / close) are drawn by Windows and follow the WINDOWS
        // light/dark setting, not the app theme: on a PC left in light mode they were black glyphs on the
        // app's dark backdrop. Color them from the app's actual theme, and again whenever it changes.
        ApplyCaptionButtonColors();
        RootGrid.ActualThemeChanged += (_, _) => ApplyCaptionButtonColors();
#if HAS_UNO
        // macOS: no Mica (Uno's stand-in tints by the wallpaper, far bluer than Windows'): paint the window with Mica's
        // own fallback color (what Windows shows with Mica off), from the app's theme. The Mac keeps its native title
        // bar (traffic-light buttons), so the in-window title row is not shown.
        SystemBackdrop = null;
        ApplyMacBackground();
        RootGrid.ActualThemeChanged += (_, _) => ApplyMacBackground();
        AppTitleBar.Visibility = Visibility.Collapsed;
        RootGrid.RowDefinitions[0].Height = new GridLength(0);
        Activated += MaximizeOnFirstActivation;
#endif

        // App-wide shortcuts. Undo/redo skip when a text box has focus (it keeps its NATIVE
        // Ctrl+Z / Ctrl+Y text editing); the others fire everywhere.
        //   Ctrl+Z undo · Ctrl+Shift+Z redo · Ctrl+G generate · Ctrl+F fit · Esc cancel the running fit ·
        //   Ctrl+P Psi ⇄ both · Ctrl+D Delta ⇄ both · Ctrl+Y double-Y toggle ·
        //   Ctrl+W nm ⇄ eV · Ctrl+O n,k ⇄ e1,e2
        // Flush any pending (debounced) model edit into its own undo entry first, so Ctrl+Z
        // pressed right after an edit undoes THAT edit, not the one before it.
        // Not while a fit runs: the session refuses the restore, so the step would be used up for nothing.
        AddAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control, () =>
        {
            if (AppServices.Analysis.IsBusy) return true;
            AppServices.Analysis.RecordUndoPoint();
            return UndoService.Instance.Undo();
        }, skipWhenTyping: true);
        AddAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift,
            () => AppServices.Analysis.IsBusy || UndoService.Instance.Redo(), skipWhenTyping: true);
        AddAccelerator(VirtualKey.G, VirtualKeyModifiers.Control, () => { _ = AppServices.Analysis.GenerateAsync(); return true; });
        AddAccelerator(VirtualKey.F, VirtualKeyModifiers.Control, () => Run(AppShortcuts.FitRequested));
        // Esc cancels the running fit. Taken only while one runs; never from a text box (Esc ends its edit).
        AddAccelerator(VirtualKey.Escape, VirtualKeyModifiers.None, () => AppShortcuts.CancelFitRequested?.Invoke() == true, skipWhenTyping: true);
        AddAccelerator(VirtualKey.P, VirtualKeyModifiers.Control, () =>
        {
            AppShortcuts.ShowSpectralTab?.Invoke();
            return Run(AppShortcuts.TogglePsiOnly);
        });
        AddAccelerator(VirtualKey.D, VirtualKeyModifiers.Control, () =>
        {
            AppShortcuts.ShowSpectralTab?.Invoke();
            return Run(AppShortcuts.ToggleDeltaOnly);
        });
        AddAccelerator(VirtualKey.Y, VirtualKeyModifiers.Control, () => Run(AppShortcuts.ToggleDoubleY), skipWhenTyping: true);
        AddAccelerator(VirtualKey.W, VirtualKeyModifiers.Control, () =>
        {
            var u = UnitSettings.Current;
            u.Wavelength = u.Wavelength == WavelengthUnit.ElectronVolt ? WavelengthUnit.Nanometer : WavelengthUnit.ElectronVolt;
            return true;
        });
        AddAccelerator(VirtualKey.O, VirtualKeyModifiers.Control, () =>
        {
            var u = UnitSettings.Current;
            u.Optical = u.Optical == OpticalPropertyMode.NK ? OpticalPropertyMode.E1E2 : OpticalPropertyMode.NK;
            return true;
        });

        // On close, stop a running acquisition (never leave the instrument in "Auto-Aligning Source", a stuck dynamic
        // session), hand control back and stop any automatic reconnect.
        Closed += OnClosed;
    }

    /// <summary>Caption-button glyphs and hover/pressed fills to match the app theme (white on dark, black
    /// on light). Backgrounds stay transparent over the Mica title bar; Windows keeps the red close hover.</summary>
    private void ApplyCaptionButtonColors()
    {
        bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
        var fg = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        var tb = AppWindow.TitleBar;
        tb.ButtonForegroundColor = fg;
        tb.ButtonHoverForegroundColor = fg;
        tb.ButtonPressedForegroundColor = fg;
        tb.ButtonInactiveForegroundColor = dark
            ? Windows.UI.Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)
            : Windows.UI.Color.FromArgb(0xFF, 0x7A, 0x7A, 0x7A);
        tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        tb.ButtonHoverBackgroundColor = dark
            ? Windows.UI.Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0x0F, 0x00, 0x00, 0x00);
        tb.ButtonPressedBackgroundColor = dark
            ? Windows.UI.Color.FromArgb(0x0B, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0x0A, 0x00, 0x00, 0x00);
    }

#if HAS_UNO
    /// <summary>macOS: the app opens filling the screen (zoomed, menu bar and Dock still visible).</summary>
    private void MaximizeOnFirstActivation(object sender, WindowActivatedEventArgs e)
    {
        Activated -= MaximizeOnFirstActivation;
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)?.WorkArea;
            if (area is { } work && (AppWindow.Size.Width < work.Width * 0.9 || AppWindow.Size.Height < work.Height * 0.9))
                AppWindow.MoveAndResize(work);
        }
        catch (Exception ex) { AppLog.Warn("Could not maximize the window: " + ex.Message); }
    }

    private void ApplyMacBackground() =>
        RootGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(RootGrid.ActualTheme == ElementTheme.Dark
            ? Windows.UI.Color.FromArgb(0xFF, 0x20, 0x20, 0x20)
            : Windows.UI.Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3));
#endif

    /// <summary>Whether the shell is showing (not the start-up activation screen).</summary>
    public bool IsShellShown => ContentHost.Child is Views.ShellPage;

    // raised on the UI thread by the licensing service, which then runs the work waiting for the shell (a file opened by
    // double-click, LicensingService.WhenShellShown)
    private void OnShellRequested(object? sender, System.EventArgs e)
    {
        if (ContentHost.Child is Views.ShellPage) return;
        ContentHost.Child = new Views.ShellPage();
    }

    private static bool Run(System.Action? action)
    {
        if (action == null) return false;
        action();
        return true;
    }

    private void AddAccelerator(VirtualKey key, VirtualKeyModifiers mods, System.Func<bool> action, bool skipWhenTyping = false)
    {
        var acc = new KeyboardAccelerator { Key = key, Modifiers = mods };
        acc.Invoked += (_, e) =>
        {
            if (skipWhenTyping && IsTextEditingFocused()) return;   // leave the key to the text box
            e.Handled = action();
        };
        RootGrid.KeyboardAccelerators.Add(acc);
    }

    private bool IsTextEditingFocused()
        => RootGrid.XamlRoot is { } root
           && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root)
               is TextBox or RichEditBox or PasswordBox or AutoSuggestBox;

    private void OnClosed(object sender, WindowEventArgs args) => ShutDown();

    /// <summary>What closing does: stop a running acquisition, hand control back, end any reconnecting, stop licensing.</summary>
    private static void ShutDown()
    {
        try
        {
            // All of it on a worker thread, with one bounded wait: the client's awaits would otherwise wait for this
            // blocked UI thread. A run is stopped first (2 s at most, a command in flight included); then Disconnect hands
            // control back (1 s at most for a command in flight, 1 s for the answer), closes and ends any reconnecting.
            var api = AppServices.FsApi;
            System.Threading.Tasks.Task.Run(() => App.StopAndDisconnectAsync(api)).Wait(TimeSpan.FromSeconds(4));
        }
        catch
        {
            // Best-effort cleanup on shutdown.
        }

        // licensing: the check-in scheduler stops; a check in flight gets at most 2 s (spec §8.8)
        LicensingService.Current?.Shutdown();
    }

    /// <summary>
    /// Restarts FS Studio, as closing it and opening it again would (Options offers it after a theme change, which applies
    /// fully only then). Returns false when Windows didn't restart it: it stays open, disconnected.
    /// </summary>
    internal static bool Restart()
    {
#if HAS_UNO
        return false;
#else
        ShutDown();
        try
        {
            var failure = Microsoft.Windows.AppLifecycle.AppInstance.Restart(string.Empty);   // returns only when it failed
            AppLog.Warn($"Restart failed: {failure}");
        }
        catch (Exception ex) { AppLog.Error("Restart failed", ex); }   // the caller still says to close and reopen
        return false;
#endif
    }
}
