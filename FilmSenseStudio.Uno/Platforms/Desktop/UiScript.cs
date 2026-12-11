using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio;

/// <summary>
/// Development aid for checking the Mac build remotely, in Debug builds only (Program.Main starts it under #if DEBUG, so a
/// Release build never runs it): FS_UISCRIPT="wait 12; nav plotstudio; wait 2; screen /tmp/a.png" runs the steps after
/// start-up. Steps: <c>wait S</c>, <c>nav TAG</c> (dashboard, plotstudio, options, license),
/// <c>theme light|dark</c>, <c>open DATAFILE</c>, <c>click BUTTONNAME</c>, <c>dialog BUTTONTEXT</c>,
/// <c>show NAME</c> (scrolls a named element, or a text block with that text, into view), <c>expand NAME</c> (sets a
/// named element's IsExpanded), <c>prop NAME.Property=VALUE</c> (sets a property from text, %3B for ";"),
/// <c>snap FILE</c> (the app draws its window into a PNG), <c>screen FILE</c> (macOS
/// screencapture), <c>quit</c>. Output goes to the console.
/// </summary>
internal static class UiScript
{
    public static void StartIfRequested()
    {
        string? script = Environment.GetEnvironmentVariable("FS_UISCRIPT");
        if (string.IsNullOrWhiteSpace(script)) return;
        var steps = script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _ = Task.Run(async () =>
        {
            foreach (var step in steps)
            {
                var parts = step.Split(' ', 2, StringSplitOptions.TrimEntries);
                string cmd = parts[0], arg = parts.Length > 1 ? parts[1] : "";
                try
                {
                    switch (cmd)
                    {
                        case "wait": await Task.Delay(TimeSpan.FromSeconds(double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture))); break;
                        case "screen":
                            using (var p = Process.Start("/usr/sbin/screencapture", new[] { "-x", arg })) p?.WaitForExit(10000);
                            break;
                        case "snap": await OnUi(root => WindowSnapshot.SaveAsync(root, arg)); break;
                        case "nav": await OnUi(root => { Navigate(root, arg); return Task.CompletedTask; }); break;
                        case "theme":
                            await OnUi(_ => { Services.ThemeService.SetTheme(arg == "light" ? ElementTheme.Light : ElementTheme.Dark); return Task.CompletedTask; });
                            break;
                        case "open": await OnUi(_ => { Services.AppServices.Analysis.OpenFsData(arg); return Task.CompletedTask; }); break;
                        case "project": await OnUi(_ => { Services.AppServices.Analysis.OpenProject(arg); return Task.CompletedTask; }); break;
                        case "snapdialog": await OnUi(root => SnapTopPopupAsync(root, arg)); break;
                        case "click": await OnUi(root => { Click(Find(root, e => e is Button b && (b.Name == arg || (b.Content as string) == arg)) as Button ?? throw new InvalidOperationException($"no button '{arg}'")); return Task.CompletedTask; }); break;
                        case "show":
                            // scrolls the element with that name (or the text block with that text) into view, its top at
                            // the top of the page (a card far down Options)
                            await OnUi(root =>
                            {
                                var element = (Find(root, e => e is FrameworkElement f && f.Name == arg) ?? Find(root, e => e is TextBlock t && t.Text == arg)) as FrameworkElement
                                              ?? throw new InvalidOperationException($"no element '{arg}'");
                                element.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false });
                                return Task.CompletedTask;
                            });
                            break;
                        case "prop":
                            // sets a named element's property from text, for a layout check with a long text:
                            // "prop LicenseStatusText.Text=…" (%3B stands for a semicolon, which ends a step)
                            await OnUi(root =>
                            {
                                int dot = arg.IndexOf('.'), eq = arg.IndexOf('=');
                                if (dot <= 0 || eq <= dot) throw new InvalidOperationException("use prop NAME.Property=value");
                                string name = arg[..dot], property = arg[(dot + 1)..eq], value = Uri.UnescapeDataString(arg[(eq + 1)..]);
                                var element = FindAnywhere(root, e => e is FrameworkElement f && f.Name == name) ?? throw new InvalidOperationException($"no element '{name}'");
                                var p = element.GetType().GetProperty(property) ?? throw new InvalidOperationException($"'{name}' has no {property}");
                                var type = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;   // IsChecked is a bool?
                                p.SetValue(element, type.IsEnum ? Enum.Parse(type, value)
                                                                : Convert.ChangeType(value, type, System.Globalization.CultureInfo.InvariantCulture));
                                return Task.CompletedTask;
                            });
                            break;
                        case "expand":
                            // opens the named expandable element: through its automation peer's expand/collapse pattern when it
                            // has one (as a screen reader does), else by setting its IsExpanded property
                            await OnUi(root =>
                            {
                                var element = Find(root, e => e is FrameworkElement f && f.Name == arg) ?? throw new InvalidOperationException($"no element '{arg}'");
                                if (element is UIElement u &&
                                    Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(u)?.GetPattern(
                                        Microsoft.UI.Xaml.Automation.Peers.PatternInterface.ExpandCollapse) is Microsoft.UI.Xaml.Automation.Provider.IExpandCollapseProvider ec)
                                {
                                    ec.Expand();
                                    Console.WriteLine($"uiscript: {arg} expanded through its automation peer, state {ec.ExpandCollapseState}");
                                }
                                else (element.GetType().GetProperty("IsExpanded") ?? throw new InvalidOperationException($"'{arg}' has no IsExpanded")).SetValue(element, true);
                                return Task.CompletedTask;
                            });
                            break;
                        case "dialog": await OnUi(root => { ClickDialogButton(root, arg); return Task.CompletedTask; }); break;
                        case "handler":
                            // calls a click handler of a panel by name ("AnalysisPanel.OpenFsData_Click"), not awaited
                            App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
                            {
                                try
                                {
                                    var (typeName, method) = (arg.Split('.')[0], arg.Split('.')[1]);
                                    var target = FindAnywhere(App.MainWindow!.Content, e => e.GetType().Name == typeName)
                                                 ?? throw new InvalidOperationException($"no {typeName}");
                                    target.GetType().GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
                                        .Invoke(target, new object?[] { null, null });
                                }
                                catch (Exception ex) { Console.WriteLine($"uiscript: handler {arg} failed: {ex}"); }
                            });
                            break;
                        case "menu":
                            // a menu item in an open flyout; not awaited, since the item may open a modal panel
                            App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
                            {
                                try { InvokeMenuItem(App.MainWindow!.Content, arg); }
                                catch (Exception ex) { Console.WriteLine($"uiscript: menu {arg} failed: {ex.Message}"); }
                            });
                            break;
                        case "size":
                        {
                            var wh = arg.Split('x', ' ');
                            await OnUi(_ =>
                            {
                                App.MainWindow!.AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = int.Parse(wh[0]), Height = int.Parse(wh[1]) });
                                return Task.CompletedTask;
                            });
                            break;
                        }
                        case "quit": await OnUi(_ => { Application.Current.Exit(); return Task.CompletedTask; }); break;
                        default: Console.WriteLine($"uiscript: unknown step '{step}'"); break;
                    }
                    Console.WriteLine($"uiscript: {step}");
                }
                catch (Exception ex) { Console.WriteLine($"uiscript: {step} failed: {ex.Message}"); }
            }
        });
    }

    private static Task OnUi(Func<UIElement, Task> action)
    {
        var done = new TaskCompletionSource();
        var window = App.MainWindow;
        if (window?.Content is not UIElement root) { done.SetException(new InvalidOperationException("no window yet")); return done.Task; }
        window.DispatcherQueue.TryEnqueue(async () =>
        {
            try { await action(root); done.TrySetResult(); }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        return done.Task;
    }

    private static void Navigate(UIElement root, string tag)
    {
        var nav = Find<NavigationView>(root) ?? throw new InvalidOperationException("no NavigationView");
        var item = nav.MenuItems.Concat(nav.FooterMenuItems).OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as string) == tag)
                   ?? throw new InvalidOperationException($"no page '{tag}'");
        nav.SelectedItem = item;
    }

    /// <summary>Clicks a button the way a user would (through its automation peer, which raises Click / runs Command).</summary>
    private static void Click(Button button)
    {
        if (Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(button)
            is Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider invoke)
            invoke.Invoke();
        else
            throw new InvalidOperationException($"button '{button.Name}' cannot be invoked");
    }

    /// <summary>Clicks the button whose text starts with <paramref name="text"/> in an open dialog or flyout.</summary>
    private static void ClickDialogButton(UIElement root, string text)
    {
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot))
            if (popup.Child is { } child && Find(child, e => e is Button b && (b.Content as string)?.StartsWith(text, StringComparison.Ordinal) == true) is Button button)
            {
                Click(button);
                return;
            }
        throw new InvalidOperationException($"no open dialog with a '{text}' button");
    }

    /// <summary>Saves the open dialog (the last open popup: a ContentDialog draws in one, outside the window's tree) as a
    /// PNG — <c>snap</c> captures only the window.</summary>
    private static async Task SnapTopPopupAsync(UIElement root, string file)
    {
        var popup = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).LastOrDefault(p => p.Child != null)
                    ?? throw new InvalidOperationException("no open dialog");
        // a ContentDialog's popup child is the full-window smoke layer; its dialog is the ContentDialog itself
        UIElement target = Find(popup.Child, e => e is ContentDialog) is ContentDialog cd && Find(cd, e => e is Border { Name: "BackgroundElement" }) is UIElement bg
            ? bg : popup.Child;
        await WindowSnapshot.SaveAsync(target, file);
    }

    private static void InvokeMenuItem(UIElement root, string text)
    {
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot))
            if (popup.Child is { } child && Find(child, e => e is MenuFlyoutItem m && m.Text == text) is MenuFlyoutItem item)
            {
                if (Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(item)
                    is Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider invoke)
                    invoke.Invoke();
                return;
            }
        throw new InvalidOperationException($"no open menu item '{text}'");
    }

    private static DependencyObject? Find(DependencyObject node, Func<DependencyObject, bool> match)
    {
        if (match(node)) return node;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (Find(VisualTreeHelper.GetChild(node, i), match) is { } found) return found;
        return null;
    }

    /// <summary>In the window, else in an open dialog or flyout (they draw in popups, outside the window's tree): the
    /// <c>prop</c> and <c>handler</c> steps reach an open dialog's elements and its own handlers this way.</summary>
    private static DependencyObject? FindAnywhere(UIElement root, Func<DependencyObject, bool> match)
    {
        if (Find(root, match) is { } inWindow) return inWindow;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot))
            if (popup.Child is { } child && Find(child, match) is { } found) return found;
        return null;
    }

    private static T? Find<T>(DependencyObject node) where T : class
    {
        if (node is T t) return t;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (Find<T>(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
        return null;
    }
}
