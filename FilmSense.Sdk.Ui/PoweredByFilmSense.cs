using System.Runtime.CompilerServices;
using FilmSense.Sdk.Licensing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace FilmSense.Sdk.Ui;

/// <summary>
/// The "Powered by Film Sense" badge. A program with a user interface shows it in its main window; SDK operations check
/// that it is on screen (see the SDK's AGENTS.md).
/// <para>Pin it with <see cref="PinTo(Window)"/>: it then sits in the window's bottom-right corner, on top of the
/// window's content, and follows every resize, so it is always visible. The <see cref="ModelBuilder"/> pins one itself,
/// so a window with a model builder needs nothing else. Leave the bottom-right corner (about 180 × 32) free.</para>
/// </summary>
public sealed class PoweredByFilmSense : UserControl, IAttributionBadge
{
    /// <summary>The smallest size the badge counts as showing at.</summary>
    public const double MinimumWidth = 120, MinimumHeight = 18;

    /// <summary>Distance from the window's edges when pinned.</summary>
    public const double CornerMargin = 10;

    private readonly Image _logo = new() { Height = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _frame;
    private bool _loaded;
    private volatile bool _showing;
    private volatile bool _everLoaded;
    // the start-up grace runs once per process, from the first badge: a new badge does not start it again
    private static readonly DateTime FirstBadgeCreated = DateTime.UtcNow;
    private Action? _keepPinned;

    /// <summary>A program usually builds its model while its window is being made, before the badge is on screen: a new
    /// badge counts as showing for this long, until it first appears.</summary>
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(10);
    private readonly DispatcherTimer _check = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private static readonly ConditionalWeakTable<XamlRoot, Popup> Pinned = new();

    public PoweredByFilmSense()
    {
        IsTabStop = false;
        _frame = new Border
        {
            Padding = new Thickness(8, 4, 10, 4),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = Look.CardStroke,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children =
                {
                    _logo,
                    new TextBlock { Text = Attribution.Text, FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        Content = _frame;
        ToolTipService.SetToolTip(this, "This program uses the FilmSense SDK");
        // The SDK asks from any thread (fits run in the background); the answer is worked out here, on the UI thread.
        _check.Tick += (_, _) => { _keepPinned?.Invoke(); _showing = Check(); };
        Loaded += (_, _) => { _loaded = true; _everLoaded = true; _showing = Check(); _check.Start(); Restyle(); };
        Unloaded += (_, _) => { _loaded = false; _showing = false; if (_keepPinned == null) _check.Stop(); };
        SizeChanged += (_, _) => _showing = Check();
        ActualThemeChanged += (_, _) => Restyle();
        Attribution.RegisterBadge(this);
    }

    /// <summary>True while the badge is on screen: loaded, visible, opaque, at least its minimum size and inside its
    /// window (checked on the UI thread twice a second; safe to read from any thread).</summary>
    public bool IsShowing => _showing || (!_everLoaded && DateTime.UtcNow - FirstBadgeCreated < StartupGrace);

    // ---- pinning ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Pins a badge to the bottom-right corner of <paramref name="window"/>: on top of its content, re-placed on every
    /// resize, always visible. Call it when you create the window (before using the SDK). Once per window; a window
    /// whose model builder is showing already has one.
    /// </summary>
    public static PoweredByFilmSense PinTo(Window window)
    {
        var badge = new PoweredByFilmSense();
        bool pinned = false;
        void Pin(FrameworkElement content)
        {
            if (pinned || content.XamlRoot is not { } r) return;
            pinned = true;
            PinTo(r, badge);
        }
        void TryPin()
        {
            if (window.Content is not FrameworkElement fe) return;
            if (fe.XamlRoot != null) Pin(fe);
            else fe.Loaded += (_, _) => Pin(fe);
        }
        TryPin();
        window.Activated += (_, _) => TryPin();   // the content may be set after this call
        return badge;
    }

    /// <summary>Pins <paramref name="badge"/> (a new one when null) to the bottom-right corner of the window that
    /// <paramref name="root"/> belongs to. Does nothing when that window already has a pinned badge.</summary>
    public static void PinTo(XamlRoot root, PoweredByFilmSense? badge = null)
    {
        if (root == null || Pinned.TryGetValue(root, out _)) return;
        badge ??= new PoweredByFilmSense();
        var popup = new Popup { Child = badge, XamlRoot = root, IsLightDismissEnabled = false };
        Pinned.Add(root, popup);

        void Place()
        {
            badge.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = badge.DesiredSize;
            popup.HorizontalOffset = Math.Max(0, root.Size.Width - size.Width - CornerMargin);
            popup.VerticalOffset = Math.Max(0, root.Size.Height - size.Height - CornerMargin);
            if (!popup.IsOpen) popup.IsOpen = true;   // closed by something else: back it comes
        }
        badge._keepPinned = Place;
        root.Changed += (_, _) => Place();
        badge.SizeChanged += (_, _) => Place();
        popup.IsOpen = true;
        Place();
        badge._check.Start();
    }

    // ---- look and check -----------------------------------------------------------------------------------------------

    /// <summary>Opaque, so it reads over whatever is under the corner; the logo in the theme's colour.</summary>
    private void Restyle()
    {
        bool light = ActualTheme == ElementTheme.Light;
        _frame.Background = new SolidColorBrush(light ? Color.FromArgb(255, 0xF9, 0xF9, 0xF9) : Color.FromArgb(255, 0x2B, 0x2B, 0x2B));
        LoadLogo(light);
    }

    private bool Check()
    {
        try
        {
            if (!_loaded || XamlRoot is not { } root) return false;
            for (DependencyObject? d = this; d is UIElement u; d = VisualTreeHelper.GetParent(d))
                if (u.Visibility != Visibility.Visible || u.Opacity < 0.99) return false;
            if (ActualWidth < MinimumWidth || ActualHeight < MinimumHeight) return false;
            var p = TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
            return p.X >= -0.5 && p.Y >= -0.5 && p.X + ActualWidth <= root.Size.Width + 0.5 && p.Y + ActualHeight <= root.Size.Height + 0.5;
        }
        catch
        {
            return false;   // while closing
        }
    }

    private async void LoadLogo(bool light)
    {
        try
        {
            using var s = typeof(PoweredByFilmSense).Assembly.GetManifestResourceStream(
                "FilmSense.Sdk.Ui." + (light ? "fs-monogram-black.png" : "fs-monogram-white.png"));
            if (s == null) return;
            var ms = new MemoryStream();
            await s.CopyToAsync(ms);
            ms.Position = 0;
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ms.AsRandomAccessStream());
            _logo.Source = bmp;
        }
        catch
        {
            // text only
        }
    }
}
