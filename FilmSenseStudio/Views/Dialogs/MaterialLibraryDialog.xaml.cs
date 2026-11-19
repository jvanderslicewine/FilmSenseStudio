using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Services;
using FilmSenseStudio.Tutorial;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Lets the user pick a material from the bundled library (the shipped <c>layers</c> folder, grouped
/// into category subfolders plus a "Functions" group), from recently used materials, or from up to
/// three recent external (browsed) folders. Returns the chosen path via <see cref="ResultFilePath"/>.
/// </summary>
public sealed partial class MaterialLibraryDialog : ContentDialog
{
    private readonly List<MaterialLibraryItem> _bundledItems;
    private List<MaterialLibraryItem> _searchPool;

    /// <summary>The chosen material file path, or null if cancelled.</summary>
    public string? ResultFilePath { get; private set; }

    public MaterialLibraryDialog()
    {
        InitializeComponent();

        _bundledItems = MaterialLibrary.GetItems().ToList();
        _searchPool = new List<MaterialLibraryItem>(_bundledItems);

        // Do not auto-select a category folder — search is the guided path during tutorials.
        RebuildCategories(selectName: null);

        PrimaryButtonClick += (_, _) => CommitSelection(EffectiveItem());
        Opened += OnOpened;
        Closed += OnClosed;

        SearchBox.KeyDown += SearchBox_KeyDown;
        MaterialList.KeyDown += MaterialList_KeyDown;
    }

    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        TutorialTargetRegistry.Current.Register(TutorialTargetIds.MaterialLibrarySearch, SearchBox);
        AppServices.Tutorials.NotifyMaterialLibraryOpened();
        ApplyTutorialSearchCoach();
        FocusSearch();
    }

    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        TutorialTargetRegistry.Current.Unregister(TutorialTargetIds.MaterialLibrarySearch);
        ClearTutorialSearchChrome();
    }

    private void ApplyTutorialSearchCoach()
    {
        bool coach = AppServices.Tutorials.IsActive
                     && AppServices.Tutorials.CurrentStep?.TargetId == TutorialTargetIds.MaterialLibrarySearch;
        TutorialSearchTip.Visibility = coach ? Visibility.Visible : Visibility.Collapsed;
        if (coach)
        {
            SearchBox.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 255, 90, 82));
            SearchBox.BorderThickness = new Thickness(2);
        }
        else
            ClearTutorialSearchChrome();
    }

    private void ClearTutorialSearchChrome()
    {
        TutorialSearchTip.Visibility = Visibility.Collapsed;
        SearchBox.ClearValue(BorderBrushProperty);
        SearchBox.ClearValue(BorderThicknessProperty);
    }

    // ---- Categories ------------------------------------------------------

    private void RebuildCategories(string? selectName)
    {
        var categories = new List<MaterialCategory> { new(MaterialLibrary.RecentCategory) };

        foreach (var folder in MaterialLibrary.GetExternalFolders())
            categories.Add(new MaterialCategory(System.IO.Path.GetFileName(folder.TrimEnd('\\', '/')), IsExternal: true, FolderPath: folder));

        foreach (var c in MaterialLibrary.GetCategories().Where(c => c != MaterialLibrary.RecentCategory))
            categories.Add(new MaterialCategory(c));

        // Refresh the search pool to include external-folder files too.
        _searchPool = new List<MaterialLibraryItem>(_bundledItems);
        foreach (var folder in MaterialLibrary.GetExternalFolders())
            _searchPool.AddRange(MaterialLibrary.GetItemsInFolder(folder));

        CategoryList.ItemsSource = categories;
        if (selectName is null)
        {
            CategoryList.SelectedItem = null;
            ApplyFilter();
        }
        else
            CategoryList.SelectedItem = categories.FirstOrDefault(c => c.Name == selectName) ?? categories.FirstOrDefault();
    }

    private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();

    private void Category_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not MaterialCategory cat || !cat.IsExternal || cat.FolderPath is null)
            return;

        var flyout = new MenuFlyout();
        var remove = new MenuFlyoutItem { Text = "Remove from list" };
        remove.Click += (_, _) =>
        {
            MaterialLibrary.RemoveExternalFolder(cat.FolderPath);
            RebuildCategories(selectName: MaterialLibrary.RecentCategory);
        };
        flyout.Items.Add(remove);
        flyout.ShowAt(fe, e.GetPosition(fe));
        e.Handled = true;
    }

    // ---- Filtering -------------------------------------------------------

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearSearchStatus();
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string q = SearchBox.Text?.Trim() ?? string.Empty;
        var category = CategoryList.SelectedItem as MaterialCategory;

        IEnumerable<MaterialLibraryItem> source;
        if (!string.IsNullOrEmpty(q))
            source = _searchPool;                                   // search spans everything
        else if (category is null)
            source = _searchPool;
        else if (category.IsExternal && category.FolderPath is not null)
            source = MaterialLibrary.GetItemsInFolder(category.FolderPath);
        else if (category.Name == MaterialLibrary.RecentCategory)
            source = MaterialLibrary.GetRecentItems();
        else
            source = _bundledItems.Where(i => i.Category == category.Name);

        // Same search as every add/replace search box (MaterialLibrary.Search, incl. the virtual EMA entry).
        var filtered = string.IsNullOrEmpty(q) ? source.ToList() : MaterialLibrary.Search(q, source);

        MaterialList.ItemsSource = filtered;
        if (filtered.Count > 0)
            MaterialList.SelectedIndex = 0;
        else
            MaterialList.SelectedIndex = -1;
    }

    // ---- Selection / commit ---------------------------------------------

    private MaterialLibraryItem? EffectiveItem()
        => MaterialList.SelectedItem as MaterialLibraryItem
           ?? (MaterialList.ItemsSource as IEnumerable<MaterialLibraryItem>)?.FirstOrDefault();

    private void CommitSelection(MaterialLibraryItem? item)
    {
        if (item is null) return;
        ResultFilePath = item.FilePath;
        if (item.FilePath != MaterialLibrary.EmaSentinel)
            MaterialLibrary.AddRecent(item.FilePath);
    }

    private void MaterialList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (MaterialList.SelectedItem is MaterialLibraryItem item)
        {
            CommitSelection(item);
            Hide();
        }
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down:
                if (MaterialList.Items.Count > 0)
                {
                    if (MaterialList.SelectedIndex < 0) MaterialList.SelectedIndex = 0;
                    MaterialList.Focus(FocusState.Programmatic);
                    e.Handled = true;
                }
                break;

            case VirtualKey.Enter:
                TryCommitExactSearch();
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// Enter in the search box commits only an exact name match (e.g. "Si" or "Si.txt").
    /// Partial filter hits are listed for browsing, but do not auto-add on Enter.
    /// </summary>
    private void TryCommitExactSearch()
    {
        string q = SearchBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(q))
        {
            ShowNoFileFound();
            return;
        }

        var match = FindExactNameMatch(q);
        if (match is null)
        {
            ShowNoFileFound();
            return;
        }

        ClearSearchStatus();
        CommitSelection(match);
        Hide();
    }

    private MaterialLibraryItem? FindExactNameMatch(string query)
    {
        string name = query;
        if (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".nk", StringComparison.OrdinalIgnoreCase))
        {
            name = Path.GetFileNameWithoutExtension(name);
        }

        return _searchPool.FirstOrDefault(i =>
            string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(i.FilePath), query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileNameWithoutExtension(i.FilePath), name, StringComparison.OrdinalIgnoreCase));
    }

    private void ShowNoFileFound()
    {
        SearchStatusText.Text = "No file found.";
        SearchStatusText.Visibility = Visibility.Visible;
    }

    private void ClearSearchStatus()
    {
        SearchStatusText.Visibility = Visibility.Collapsed;
    }

    private void MaterialList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && EffectiveItem() is { } item)
        {
            CommitSelection(item);
            Hide();
            e.Handled = true;
        }
    }

    // ---- Browse ----------------------------------------------------------

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickFileAsync(".txt", ".nk");
        if (path != null)
        {
            ResultFilePath = path;
            MaterialLibrary.AddRecent(path);
            MaterialLibrary.AddExternalFolderFromFile(path);
            Hide();
        }
    }

    private void FocusSearch()
    {
        // ContentDialog often steals focus after Opened; re-assert onto search twice.
        void FocusNow()
        {
            SearchBox.Focus(FocusState.Programmatic);
            if (!string.IsNullOrEmpty(SearchBox.Text))
                SearchBox.SelectAll();
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FocusNow);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(80);
            timer.IsRepeating = false;
            timer.Tick += (_, _) => FocusNow();
            timer.Start();
        });
    }

    private static async Task<string?> PickFileAsync(params string[] extensions)
    {
        if (NativeOpenFileDialog.StartFolder(FilmSenseStudio.Services.LastFolder.Path) is { } start && App.MainWindow is not null)
        {
            var h = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var picked = NativeOpenFileDialog.PickFiles(h, start, "Browse materials", extensions);
            string? p0 = picked.Length > 0 ? picked[0] : null;
            FilmSenseStudio.Services.LastFolder.Note(p0);
            return p0;
        }

        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
        };
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);

        if (App.MainWindow is not null)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }

        var file = await picker.PickSingleFileAsync();
        FilmSenseStudio.Services.LastFolder.Note(file?.Path);
        return file?.Path;
    }
}
