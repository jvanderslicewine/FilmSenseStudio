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

        // The caption buttons (minimize / maximize / close) are drawn by Windows and follow the WINDOWS
        // light/dark setting, not the app theme: on a PC left in light mode they were black glyphs on the
        // app's dark backdrop. Color them from the app's actual theme, and again whenever it changes.
        ApplyCaptionButtonColors();
        RootGrid.ActualThemeChanged += (_, _) => ApplyCaptionButtonColors();

        // App-wide shortcuts. Undo/redo skip when a text box has focus (it keeps its NATIVE
        // Ctrl+Z / Ctrl+Y text editing); the others fire everywhere.
        //   Ctrl+Z undo · Ctrl+Shift+Z redo · Ctrl+G generate · Ctrl+F fit ·
        //   Ctrl+P Psi ⇄ both · Ctrl+D Delta ⇄ both · Ctrl+Y double-Y toggle ·
        //   Ctrl+W nm ⇄ eV · Ctrl+O n,k ⇄ e1,e2
        // Flush any pending (debounced) model edit into its own undo entry first, so Ctrl+Z
        // pressed right after an edit undoes THAT edit, not the one before it.
        AddAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control, () =>
        {
            AppServices.Analysis.RecordUndoPoint();
            return UndoService.Instance.Undo();
        }, skipWhenTyping: true);
        AddAccelerator(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, () => UndoService.Instance.Redo(), skipWhenTyping: true);
        AddAccelerator(VirtualKey.G, VirtualKeyModifiers.Control, () => { _ = AppServices.Analysis.GenerateAsync(); return true; });
        AddAccelerator(VirtualKey.F, VirtualKeyModifiers.Control, () => Run(AppShortcuts.FitRequested));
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

        // On close, stop any running dynamic/live-align acquisition so the instrument is never left
        // in "Auto-Aligning Source" (a stuck dynamic session that then blocks the next connection).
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

    private void OnClosed(object sender, WindowEventArgs args)
    {
        try
        {
            if (AppServices.FsApi.ConnectionState == FsConnectionState.Connected)
                AppServices.FsApi.StopDynamicAsync().Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Best-effort cleanup on shutdown.
        }
    }
}
