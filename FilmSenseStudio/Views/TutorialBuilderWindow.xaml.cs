using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using FilmSenseStudio.Tutorial;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views;

/// <summary>
/// Authoring tool for custom tutorials: steps are composed from the topics you type (card text +
/// teaching script), the action that completes them, and an on-screen target picked by clicking
/// the actual control in the main window. Saved as JSON (see <see cref="CustomTutorialStore"/>);
/// arrows/highlights are computed live from the target at run time, so they track layout changes.
/// </summary>
public sealed partial class TutorialBuilderWindow : Window
{
    private readonly ObservableCollection<StepDraft> _steps = new();
    private bool _loadingPicker;
    private bool _loadingForm;
    private StepDraft? _formStep;

    public TutorialBuilderWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = 1220, Height = 860 });

        CompletionCombo.ItemsSource = Enum.GetNames<TutorialCompletionKind>();
        PrepareCombo.ItemsSource = Enum.GetNames<TutorialPrepareAction>();
        PlacementCombo.ItemsSource = Enum.GetNames<TutorialCardPlacement>();
        IllustrationCombo.ItemsSource = Enum.GetNames<TutorialIllustration>();
        CauchyHighlightCombo.ItemsSource = Enum.GetNames<TutorialCauchyHighlight>();
        TargetCombo.ItemsSource = KnownTargetIds();

        StepsList.ItemsSource = _steps;
        StepTitleBox.TextChanged += (_, _) =>
        {
            if (_loadingForm || _formStep is null) return;
            _formStep.Title = StepTitleBox.Text;
            _formStep.NotifyDisplay();
            PushPreviewSoon();
        };

        TutorialBuilderBridge.TargetPicked += OnTargetPicked;
        TutorialBuilderBridge.CardPositionEdited += OnCardPositionEdited;
        TutorialBuilderBridge.ArrowAnchorEdited += OnArrowAnchorEdited;
        TutorialBuilderBridge.HighlightBoxEdited += OnHighlightBoxEdited;
        Closed += (_, _) =>
        {
            TutorialBuilderBridge.TargetPicked -= OnTargetPicked;
            TutorialBuilderBridge.CardPositionEdited -= OnCardPositionEdited;
            TutorialBuilderBridge.ArrowAnchorEdited -= OnArrowAnchorEdited;
            TutorialBuilderBridge.HighlightBoxEdited -= OnHighlightBoxEdited;
            TutorialBuilderBridge.ClearStepPreview();
        };

        // Live preview keeps up with the fields that change what is drawn.
        StepBodyBox.TextChanged += (_, _) => PushPreviewSoon();
        TargetCombo.SelectionChanged += (_, _) => PushPreviewSoon();
        TargetCombo.TextSubmitted += (_, _) => PushPreviewSoon();
        PlacementCombo.SelectionChanged += (_, _) => PushPreviewSoon();

        // Pick up tutorials saved or hand-edited outside this window (e.g. the exported copy).
        TutorialRegistry.Reload();
        RefreshPicker(selectId: null);
    }

    private static List<string> KnownTargetIds()
    {
        var ids = typeof(TutorialTargetIds)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
        ids.Insert(0, "");
        return ids;
    }

    // ---------------- Tutorial picker ----------------

    private sealed record PickerItem(string Kind, string? Id, string Display)
    {
        public override string ToString() => Display;
    }

    private void RefreshPicker(string? selectId)
    {
        _loadingPicker = true;
        var items = new List<PickerItem> { new("new", null, "➕ New tutorial") };
        items.AddRange(TutorialRegistry.CustomTutorials.Select(t => new PickerItem("custom", t.Id, t.Title)));
        items.AddRange(TutorialRegistry.BuiltInTutorials.Select(t => new PickerItem("builtin", t.Id, $"{t.Title}  (built-in — opens as an editable copy)")));
        TutorialPicker.ItemsSource = items;
        TutorialPicker.SelectedItem =
            items.FirstOrDefault(i => i.Kind == "custom" && string.Equals(i.Id, selectId, StringComparison.OrdinalIgnoreCase))
            ?? items[0];
        _loadingPicker = false;
        LoadPicked();
    }

    private void TutorialPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPicker) return;
        LoadPicked();
    }

    private void LoadPicked()
    {
        ApplyFormToDraft();
        _steps.Clear();
        _formStep = null;

        switch (TutorialPicker.SelectedItem as PickerItem)
        {
            case { Kind: "custom", Id: { } id } when TutorialRegistry.Find(id) is { } def:
                LoadDefinition(def, def.Id, def.Title);
                break;
            case { Kind: "builtin", Id: { } bid } when TutorialRegistry.Find(bid) is { } b:
                // Built-ins are code; editing starts from a copy saved under a new id.
                LoadDefinition(b, b.Id + "-copy", b.Title + " (copy)");
                break;
            default:
                TutorialIdBox.Text = "";
                TutorialTitleBox.Text = "";
                TutorialDescBox.Text = "";
                UsesSampleCheck.IsChecked = false;
                AddStep_Click(this, new RoutedEventArgs());
                break;
        }

        if (_steps.Count > 0 && StepsList.SelectedIndex < 0)
            StepsList.SelectedIndex = 0;
        SetStatus("");
    }

    private void LoadDefinition(TutorialDefinition def, string id, string title)
    {
        TutorialIdBox.Text = id;
        TutorialTitleBox.Text = title;
        TutorialDescBox.Text = def.Description;
        UsesSampleCheck.IsChecked = !string.IsNullOrEmpty(def.SampleFileName);
        foreach (var s in def.Steps)
            _steps.Add(StepDraft.From(s));
        Renumber();
        StepsList.SelectedIndex = 0;
    }

    // ---------------- Step list ----------------

    private void StepsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplyFormToDraft();
        LoadDraftToForm(StepsList.SelectedItem as StepDraft);
        PushPreviewSoon();
    }

    private void AddStep_Click(object sender, RoutedEventArgs e)
    {
        ApplyFormToDraft();
        var d = new StepDraft { Id = $"step-{_steps.Count + 1}", Title = "New step" };
        int at = StepsList.SelectedIndex >= 0 ? StepsList.SelectedIndex + 1 : _steps.Count;
        _steps.Insert(at, d);
        Renumber();
        StepsList.SelectedIndex = at;
    }

    private void DuplicateStep_Click(object sender, RoutedEventArgs e)
    {
        ApplyFormToDraft();
        if (StepsList.SelectedItem is not StepDraft src) return;
        var copy = src.Clone();
        copy.Id = src.Id + "-copy";
        int at = StepsList.SelectedIndex + 1;
        _steps.Insert(at, copy);
        Renumber();
        StepsList.SelectedIndex = at;
    }

    private void DeleteStep_Click(object sender, RoutedEventArgs e)
    {
        int i = StepsList.SelectedIndex;
        if (i < 0) return;
        _formStep = null;   // form content belongs to the removed step; don't apply it elsewhere
        _steps.RemoveAt(i);
        Renumber();
        if (_steps.Count > 0)
            StepsList.SelectedIndex = Math.Min(i, _steps.Count - 1);
        else
            LoadDraftToForm(null);
    }

    private void MoveStepUp_Click(object sender, RoutedEventArgs e) => MoveStep(-1);
    private void MoveStepDown_Click(object sender, RoutedEventArgs e) => MoveStep(+1);

    private void MoveStep(int delta)
    {
        ApplyFormToDraft();
        int i = StepsList.SelectedIndex;
        int j = i + delta;
        if (i < 0 || j < 0 || j >= _steps.Count) return;
        _steps.Move(i, j);
        Renumber();
        StepsList.SelectedIndex = j;
    }

    private void Renumber()
    {
        for (int i = 0; i < _steps.Count; i++)
        {
            _steps[i].Index = i;
            _steps[i].NotifyDisplay();
        }
    }

    // ---------------- Step form ----------------

    private void LoadDraftToForm(StepDraft? d)
    {
        _loadingForm = true;
        _formStep = d;
        StepForm.Opacity = d is null ? 0.4 : 1.0;       // StackPanel has no IsEnabled
        StepForm.IsHitTestVisible = d is not null;
        StepIdBox.Text = d?.Id ?? "";
        StepTitleBox.Text = d?.Title ?? "";
        StepBodyBox.Text = d?.Body ?? "";
        StepScriptBox.Text = d?.TeachingScript ?? "";
        StepNarrationBox.Text = d?.Narration ?? "";
        TargetCombo.Text = d?.TargetId ?? "";
        CompletionCombo.SelectedItem = d?.Completion ?? nameof(TutorialCompletionKind.ManualNext);
        PrepareCombo.SelectedItem = d?.Prepare ?? nameof(TutorialPrepareAction.None);
        PlacementCombo.SelectedItem = d?.Placement ?? nameof(TutorialCardPlacement.Center);
        IllustrationCombo.SelectedItem = d?.Illustration ?? nameof(TutorialIllustration.None);
        CauchyHighlightCombo.SelectedItem = d?.CauchyHighlight ?? nameof(TutorialCauchyHighlight.None);
        FitRowLabelBox.Text = d?.FitRowLabel ?? "";
        ConceptualCheck.IsChecked = d?.Conceptual ?? false;
        ShowNextCheck.IsChecked = d?.ShowNextButton ?? false;
        AllowSkipCheck.IsChecked = d?.AllowSkip ?? true;
        FitDiffCheck.IsChecked = d?.ShowFitDiffComparison ?? false;
        AutoAdvanceBox.Value = d?.AutoAdvanceSeconds ?? 0;
        HighlightDelayBox.Value = d?.HighlightDelaySeconds ?? 0;
        StruggleTipBox.Text = d?.StruggleTip ?? "";
        UpdateLayoutInfo(d);
        _loadingForm = false;
    }

    private void ApplyFormToDraft()
    {
        if (_loadingForm || _formStep is not { } d) return;
        d.Id = StepIdBox.Text.Trim();
        d.Title = StepTitleBox.Text.Trim();
        d.Body = StepBodyBox.Text;
        d.TeachingScript = StepScriptBox.Text;
        d.Narration = StepNarrationBox.Text;
        d.TargetId = TargetCombo.Text.Trim();
        d.Completion = CompletionCombo.SelectedItem as string ?? nameof(TutorialCompletionKind.ManualNext);
        d.Prepare = PrepareCombo.SelectedItem as string ?? nameof(TutorialPrepareAction.None);
        d.Placement = PlacementCombo.SelectedItem as string ?? nameof(TutorialCardPlacement.Center);
        d.Illustration = IllustrationCombo.SelectedItem as string ?? nameof(TutorialIllustration.None);
        d.CauchyHighlight = CauchyHighlightCombo.SelectedItem as string ?? nameof(TutorialCauchyHighlight.None);
        d.FitRowLabel = FitRowLabelBox.Text.Trim();
        d.Conceptual = ConceptualCheck.IsChecked == true;
        d.ShowNextButton = ShowNextCheck.IsChecked == true;
        d.AllowSkip = AllowSkipCheck.IsChecked == true;
        d.ShowFitDiffComparison = FitDiffCheck.IsChecked == true;
        d.AutoAdvanceSeconds = double.IsFinite(AutoAdvanceBox.Value) && AutoAdvanceBox.Value > 0 ? AutoAdvanceBox.Value : null;
        d.HighlightDelaySeconds = double.IsFinite(HighlightDelayBox.Value) && HighlightDelayBox.Value > 0 ? HighlightDelayBox.Value : null;
        d.StruggleTip = StruggleTipBox.Text.Trim();
        d.NotifyDisplay();
    }

    // ---------------- Target capture ----------------

    private void PickTarget_Click(object sender, RoutedEventArgs e)
    {
        SetStatus("Click the target control in the main window…");
        TutorialBuilderBridge.RequestCapture();
    }

    private void OnTargetPicked(string? id)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!string.IsNullOrEmpty(id))
            {
                TargetCombo.Text = id;
                if (_formStep is { } d) { d.TargetId = id; }
                SetStatus($"Target set: {id}");
            }
            else
            {
                SetStatus("Target pick cancelled.");
            }
            Activate();
        });
    }

    // ---------------- Step preview + authored layout ----------------

    private void PreviewToggle_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewToggle.IsChecked == true)
            PushPreview();
        else
            TutorialBuilderBridge.ClearStepPreview();
    }

    /// <summary>Re-pushes the preview after the current edit settles (no-op when preview is off).</summary>
    private void PushPreviewSoon()
    {
        if (_loadingForm || PreviewToggle.IsChecked != true) return;
        DispatcherQueue.TryEnqueue(PushPreview);
    }

    private void PushPreview()
    {
        if (PreviewToggle.IsChecked != true) return;
        ApplyFormToDraft();
        if (StepsList.SelectedItem is not StepDraft d)
        {
            TutorialBuilderBridge.ClearStepPreview();
            return;
        }
        var step = CustomTutorialStore.ToStep(d.ToDto(), Math.Max(0, StepsList.SelectedIndex));
        TutorialBuilderBridge.ShowStepPreview(step);
        UpdateLayoutInfo(d);
    }

    private void OnCardPositionEdited(double fx, double fy)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (StepsList.SelectedItem is not StepDraft d) return;
            d.CardPosX = fx;
            d.CardPosY = fy;
            UpdateLayoutInfo(d);
            SetStatus($"Card position saved ({fx:0.00}, {fy:0.00} of window) — Save writes it to the tutorial.");
        });
    }

    private void OnArrowAnchorEdited(double fx, double fy)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (StepsList.SelectedItem is not StepDraft d) return;
            d.ArrowAnchorX = fx;
            d.ArrowAnchorY = fy;
            UpdateLayoutInfo(d);
            SetStatus($"Arrow anchor saved ({fx:0.00}, {fy:0.00} of the target) — Save writes it to the tutorial.");
        });
    }

    private void OnHighlightBoxEdited(double x0, double y0, double x1, double y1)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (StepsList.SelectedItem is not StepDraft d) return;
            d.HighlightX0 = x0;
            d.HighlightY0 = y0;
            d.HighlightX1 = x1;
            d.HighlightY1 = y1;
            UpdateLayoutInfo(d);
            SetStatus("Highlight box saved (relative to the target) — Save writes it to the tutorial.");
        });
    }

    private void ClearHighlight_Click(object sender, RoutedEventArgs e)
    {
        if (StepsList.SelectedItem is not StepDraft d) return;
        d.HighlightX0 = null;
        d.HighlightY0 = null;
        d.HighlightX1 = null;
        d.HighlightY1 = null;
        UpdateLayoutInfo(d);
        PushPreviewSoon();
        SetStatus("Highlight box reset to automatic.");
    }

    private void MakeBoxGlobal_Click(object sender, RoutedEventArgs e)
    {
        ApplyFormToDraft();
        if (StepsList.SelectedItem is not StepDraft d) return;
        string target = d.TargetId.Trim();
        if (string.IsNullOrEmpty(target))
        {
            SetStatus("Set a target first.", error: true);
            return;
        }
        if (d.HighlightX0 is not { } x0 || d.HighlightY0 is not { } y0
            || d.HighlightX1 is not { } x1 || d.HighlightY1 is not { } y1)
        {
            SetStatus("Drag the highlight box in the preview first, then apply it globally.", error: true);
            return;
        }

        HighlightOverrideStore.Set(target, x0, y0, x1, y1);
        // The step now inherits the element's global box instead of carrying its own copy.
        d.HighlightX0 = null;
        d.HighlightY0 = null;
        d.HighlightX1 = null;
        d.HighlightY1 = null;
        UpdateLayoutInfo(d);
        PushPreviewSoon();
        SetStatus($"Highlight box saved for '{target}' in ALL tutorials.");
    }

    private void ClearGlobalBox_Click(object sender, RoutedEventArgs e)
    {
        ApplyFormToDraft();
        if (StepsList.SelectedItem is not StepDraft d) return;
        string target = d.TargetId.Trim();
        if (string.IsNullOrEmpty(target))
        {
            SetStatus("Set a target first.", error: true);
            return;
        }
        HighlightOverrideStore.Clear(target);
        UpdateLayoutInfo(d);
        PushPreviewSoon();
        SetStatus($"Global highlight box for '{target}' removed.");
    }

    private void ClearCardPos_Click(object sender, RoutedEventArgs e)
    {
        if (StepsList.SelectedItem is not StepDraft d) return;
        d.CardPosX = null;
        d.CardPosY = null;
        UpdateLayoutInfo(d);
        PushPreviewSoon();
        SetStatus("Card position reset to automatic.");
    }

    private void ClearAnchor_Click(object sender, RoutedEventArgs e)
    {
        if (StepsList.SelectedItem is not StepDraft d) return;
        d.ArrowAnchorX = null;
        d.ArrowAnchorY = null;
        UpdateLayoutInfo(d);
        PushPreviewSoon();
        SetStatus("Arrow anchor reset to automatic.");
    }

    private void UpdateLayoutInfo(StepDraft? d)
    {
        string card = d?.CardPosX is { } cx && d.CardPosY is { } cy ? $"custom ({cx:0.00}, {cy:0.00})" : "auto";
        string arrow = d?.ArrowAnchorX is { } ax && d.ArrowAnchorY is { } ay ? $"custom ({ax:0.00}, {ay:0.00})" : "auto";
        string boxTxt = d?.HighlightX0 is not null ? "step-custom"
            : HighlightOverrideStore.Has(d?.TargetId?.Trim()) ? "global"
            : "auto";
        LayoutInfoText.Text = $"Card: {card} · Arrow: {arrow} · Box: {boxTxt}";
    }

    // ---------------- Save / run / delete ----------------

    private bool TrySave(out string id)
    {
        ApplyFormToDraft();
        id = TutorialIdBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(id))
        {
            SetStatus("Enter a tutorial id first.", error: true);
            return false;
        }
        if (TutorialRegistry.IsBuiltIn(id))
        {
            SetStatus($"'{id}' is a built-in id — pick a different one.", error: true);
            return false;
        }
        if (_steps.Count == 0)
        {
            SetStatus("Add at least one step.", error: true);
            return false;
        }

        // Step ids must be unique — completions and narration caching key on them.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _steps.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(_steps[i].Id))
                _steps[i].Id = $"step-{i + 1}";
            while (!seen.Add(_steps[i].Id))
                _steps[i].Id += "-2";
        }

        var dto = new CustomTutorialStore.TutorialDto
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(TutorialTitleBox.Text) ? id : TutorialTitleBox.Text.Trim(),
            Description = TutorialDescBox.Text.Trim(),
            SampleFileName = UsesSampleCheck.IsChecked == true ? TutorialSampleStore.TransparentFilmFileName : null,
            Steps = _steps.Select(s => s.ToDto()).ToList(),
        };

        try
        {
            var def = CustomTutorialStore.ToDefinition(dto)
                ?? throw new InvalidOperationException("Definition was empty.");
            CustomTutorialStore.Save(def);
            TutorialRegistry.Reload();
            RefreshPicker(selectId: id);
            SetStatus($"Saved ✓  ({_steps.Count} steps)");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Save failed: {ex.Message}", error: true);
            return false;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => TrySave(out _);

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        if (TrySave(out string id))
            TutorialNavigator.RequestTutorial(id);
    }

    private void RunFromStep_Click(object sender, RoutedEventArgs e)
    {
        int index = Math.Max(0, StepsList.SelectedIndex);
        if (TrySave(out string id))
            TutorialBuilderBridge.RequestPreview(id, index);
    }

    private async void DeleteTutorial_Click(object sender, RoutedEventArgs e)
    {
        string id = TutorialIdBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(id) || TutorialRegistry.IsBuiltIn(id)) return;
        if (TutorialRegistry.CustomTutorials.All(t => !string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus("Nothing saved under this id yet.");
            return;
        }

        var confirm = new ContentDialog
        {
            Title = "Delete tutorial?",
            Content = $"This permanently deletes the saved tutorial '{id}'.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            CustomTutorialStore.Delete(id);
            TutorialRegistry.Reload();
            RefreshPicker(selectId: null);
            SetStatus("Deleted.");
        }
        catch (Exception ex)
        {
            SetStatus($"Delete failed: {ex.Message}", error: true);
        }
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            error ? Microsoft.UI.Colors.IndianRed : Microsoft.UI.Colors.MediumSeaGreen);
    }

    // ---------------- Draft model ----------------

    private sealed class StepDraft : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public int Index;
        public string Id = "";
        public string Title = "";
        public string Body = "";
        public string TeachingScript = "";
        public string Narration = "";
        public string NarrationShort = "";
        public string TargetId = "";
        public string Completion = nameof(TutorialCompletionKind.ManualNext);
        public string Prepare = nameof(TutorialPrepareAction.None);
        public string Placement = nameof(TutorialCardPlacement.Center);
        public string Illustration = nameof(TutorialIllustration.None);
        public string CauchyHighlight = nameof(TutorialCauchyHighlight.None);
        public string FitRowLabel = "";
        public string FitRowCheckLabel = "F";
        public bool Conceptual;
        public bool AllowSkip = true;
        public bool ShowNextButton;
        public bool ShowFitDiffComparison;
        public double? AutoAdvanceSeconds;
        public double? HighlightDelaySeconds;
        public string DeferredActionText = "";
        public string StruggleTip = "";
        public double? CardPosX;
        public double? CardPosY;
        public double? ArrowAnchorX;
        public double? ArrowAnchorY;
        public double? HighlightX0;
        public double? HighlightY0;
        public double? HighlightX1;
        public double? HighlightY1;

        public string Display => $"{Index + 1}.  {(string.IsNullOrWhiteSpace(Title) ? Id : Title)}";

        public void NotifyDisplay()
            => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Display)));

        public StepDraft Clone()
        {
            var c = (StepDraft)MemberwiseClone();
            c.PropertyChanged = null;   // don't drag the original's binding subscriptions along
            return c;
        }

        public static StepDraft From(TutorialStep s) => new()
        {
            Id = s.Id,
            Title = s.Title,
            Body = s.Body,
            TeachingScript = s.TeachingScript ?? "",
            Narration = s.Narration ?? "",
            NarrationShort = s.NarrationShort ?? "",
            TargetId = s.TargetId ?? "",
            Completion = s.Completion.ToString(),
            Prepare = s.Prepare.ToString(),
            Placement = s.Placement.ToString(),
            Illustration = s.Illustration.ToString(),
            CauchyHighlight = s.CauchyHighlight.ToString(),
            FitRowLabel = s.FitRowLabel ?? "",
            FitRowCheckLabel = s.FitRowCheckLabel,
            Conceptual = s.Conceptual,
            AllowSkip = s.AllowSkip,
            ShowNextButton = s.ShowNextButton,
            ShowFitDiffComparison = s.ShowFitDiffComparison,
            AutoAdvanceSeconds = s.AutoAdvanceSeconds,
            HighlightDelaySeconds = s.HighlightDelaySeconds,
            DeferredActionText = s.DeferredActionText ?? "",
            StruggleTip = s.StruggleTip ?? "",
            CardPosX = s.CardPosX,
            CardPosY = s.CardPosY,
            ArrowAnchorX = s.ArrowAnchorX,
            ArrowAnchorY = s.ArrowAnchorY,
            HighlightX0 = s.HighlightX0,
            HighlightY0 = s.HighlightY0,
            HighlightX1 = s.HighlightX1,
            HighlightY1 = s.HighlightY1,
        };

        public CustomTutorialStore.StepDto ToDto() => new()
        {
            Id = Id,
            Title = Title,
            Body = Body,
            TeachingScript = TeachingScript,
            Narration = Narration,
            NarrationShort = NarrationShort,
            TargetId = TargetId,
            Completion = Completion,
            Prepare = Prepare,
            Placement = Placement,
            Illustration = Illustration,
            CauchyHighlight = CauchyHighlight,
            FitRowLabel = FitRowLabel,
            FitRowCheckLabel = FitRowCheckLabel,
            Conceptual = Conceptual,
            AllowSkip = AllowSkip,
            ShowNextButton = ShowNextButton,
            ShowFitDiffComparison = ShowFitDiffComparison,
            AutoAdvanceSeconds = AutoAdvanceSeconds,
            HighlightDelaySeconds = HighlightDelaySeconds,
            DeferredActionText = DeferredActionText,
            StruggleTip = StruggleTip,
            CardPosX = CardPosX,
            CardPosY = CardPosY,
            ArrowAnchorX = ArrowAnchorX,
            ArrowAnchorY = ArrowAnchorY,
            HighlightX0 = HighlightX0,
            HighlightY0 = HighlightY0,
            HighlightX1 = HighlightX1,
            HighlightY1 = HighlightY1,
        };
    }
}
