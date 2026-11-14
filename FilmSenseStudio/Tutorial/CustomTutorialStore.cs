using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FilmSenseStudio.Tutorial;

/// <summary>
/// Loads and saves user-authored tutorials as JSON files (one tutorial per file) in
/// %LOCALAPPDATA%\FilmSenseStudio\Tutorials. The Tutorial Builder edits these; the files are
/// also hand-editable — the step fields mirror <see cref="TutorialStep"/> with enums as strings.
/// </summary>
public static class CustomTutorialStore
{
    public static string FolderPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FilmSenseStudio", "Tutorials");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    public static List<TutorialDefinition> LoadAll()
    {
        var list = new List<TutorialDefinition>();
        try
        {
            if (!Directory.Exists(FolderPath)) return list;
            foreach (string file in Directory.EnumerateFiles(FolderPath, "*.json").OrderBy(f => f))
            {
                try
                {
                    var dto = JsonSerializer.Deserialize<TutorialDto>(File.ReadAllText(file), JsonOpts);
                    if (dto is not null && ToDefinition(dto) is { } def)
                        list.Add(def);
                }
                catch (Exception ex)
                {
                    Services.AppLog.Error($"Custom tutorial '{Path.GetFileName(file)}' failed to load", ex);
                }
            }
        }
        catch (Exception ex)
        {
            Services.AppLog.Error("Custom tutorial folder scan failed", ex);
        }
        return list;
    }

    public static void Save(TutorialDefinition def)
    {
        Directory.CreateDirectory(FolderPath);
        string path = Path.Combine(FolderPath, SafeFileName(def.Id) + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(ToDto(def), JsonOpts));
    }

    public static void Delete(string id)
    {
        string path = Path.Combine(FolderPath, SafeFileName(id) + ".json");
        if (File.Exists(path)) File.Delete(path);
    }

    private static string SafeFileName(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(id.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    // ---------------- DTOs (JSON shape) ----------------

    public sealed class TutorialDto
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? SampleFileName { get; set; }
        public List<StepDto> Steps { get; set; } = [];
    }

    public sealed class StepDto
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Body { get; set; }
        public string? TeachingScript { get; set; }
        public string? Narration { get; set; }
        public string? NarrationShort { get; set; }
        public string? TargetId { get; set; }
        public string? Completion { get; set; }
        public string? Prepare { get; set; }
        public string? Placement { get; set; }
        public string? Illustration { get; set; }
        public string? CauchyHighlight { get; set; }
        public string? FitRowLabel { get; set; }
        public string? FitRowCheckLabel { get; set; }
        public bool Conceptual { get; set; }
        public bool AllowSkip { get; set; } = true;
        public bool ShowNextButton { get; set; }
        public bool ShowFitDiffComparison { get; set; }
        public double? AutoAdvanceSeconds { get; set; }
        public double? HighlightDelaySeconds { get; set; }
        public string? DeferredActionText { get; set; }
        public string? StruggleTip { get; set; }
        public double? CardPosX { get; set; }
        public double? CardPosY { get; set; }
        public double? ArrowAnchorX { get; set; }
        public double? ArrowAnchorY { get; set; }
        public double? HighlightX0 { get; set; }
        public double? HighlightY0 { get; set; }
        public double? HighlightX1 { get; set; }
        public double? HighlightY1 { get; set; }
    }

    // ---------------- Conversions ----------------

    public static TutorialDefinition? ToDefinition(TutorialDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Id) || dto.Steps.Count == 0) return null;
        return new TutorialDefinition
        {
            Id = dto.Id.Trim(),
            Title = string.IsNullOrWhiteSpace(dto.Title) ? dto.Id.Trim() : dto.Title.Trim(),
            Description = dto.Description?.Trim() ?? "",
            SampleFileName = NullIfEmpty(dto.SampleFileName),
            Steps = dto.Steps.Select(ToStep).ToList(),
        };
    }

    public static TutorialStep ToStep(StepDto s, int index) => new()
    {
        Id = string.IsNullOrWhiteSpace(s.Id) ? $"step-{index + 1}" : s.Id.Trim(),
        Title = s.Title?.Trim() ?? "",
        Body = s.Body ?? "",
        TeachingScript = NullIfEmpty(s.TeachingScript),
        Narration = NullIfEmpty(s.Narration),
        NarrationShort = NullIfEmpty(s.NarrationShort),
        TargetId = NullIfEmpty(s.TargetId),
        Completion = ParseEnum(s.Completion, TutorialCompletionKind.ManualNext),
        Prepare = ParseEnum(s.Prepare, TutorialPrepareAction.None),
        Placement = ParseEnum(s.Placement, TutorialCardPlacement.Center),
        Illustration = ParseEnum(s.Illustration, TutorialIllustration.None),
        CauchyHighlight = ParseEnum(s.CauchyHighlight, TutorialCauchyHighlight.None),
        FitRowLabel = NullIfEmpty(s.FitRowLabel),
        FitRowCheckLabel = string.IsNullOrWhiteSpace(s.FitRowCheckLabel) ? "F" : s.FitRowCheckLabel,
        Conceptual = s.Conceptual,
        AllowSkip = s.AllowSkip,
        ShowNextButton = s.ShowNextButton,
        ShowFitDiffComparison = s.ShowFitDiffComparison,
        AutoAdvanceSeconds = s.AutoAdvanceSeconds,
        HighlightDelaySeconds = s.HighlightDelaySeconds,
        DeferredActionText = NullIfEmpty(s.DeferredActionText),
        StruggleTip = NullIfEmpty(s.StruggleTip),
        CardPosX = s.CardPosX,
        CardPosY = s.CardPosY,
        ArrowAnchorX = s.ArrowAnchorX,
        ArrowAnchorY = s.ArrowAnchorY,
        HighlightX0 = s.HighlightX0,
        HighlightY0 = s.HighlightY0,
        HighlightX1 = s.HighlightX1,
        HighlightY1 = s.HighlightY1,
    };

    public static TutorialDto ToDto(TutorialDefinition def) => new()
    {
        Id = def.Id,
        Title = def.Title,
        Description = def.Description,
        SampleFileName = def.SampleFileName,
        Steps = def.Steps.Select(ToDto).ToList(),
    };

    public static StepDto ToDto(TutorialStep s) => new()
    {
        Id = s.Id,
        Title = s.Title,
        Body = s.Body,
        TeachingScript = s.TeachingScript,
        Narration = s.Narration,
        NarrationShort = s.NarrationShort,
        TargetId = s.TargetId,
        Completion = s.Completion == TutorialCompletionKind.ManualNext ? null : s.Completion.ToString(),
        Prepare = s.Prepare == TutorialPrepareAction.None ? null : s.Prepare.ToString(),
        Placement = s.Placement == TutorialCardPlacement.Center ? null : s.Placement.ToString(),
        Illustration = s.Illustration == TutorialIllustration.None ? null : s.Illustration.ToString(),
        CauchyHighlight = s.CauchyHighlight == TutorialCauchyHighlight.None ? null : s.CauchyHighlight.ToString(),
        FitRowLabel = s.FitRowLabel,
        FitRowCheckLabel = s.FitRowCheckLabel == "F" ? null : s.FitRowCheckLabel,
        Conceptual = s.Conceptual,
        AllowSkip = s.AllowSkip,
        ShowNextButton = s.ShowNextButton,
        ShowFitDiffComparison = s.ShowFitDiffComparison,
        AutoAdvanceSeconds = s.AutoAdvanceSeconds,
        HighlightDelaySeconds = s.HighlightDelaySeconds,
        DeferredActionText = s.DeferredActionText,
        StruggleTip = s.StruggleTip,
        CardPosX = s.CardPosX,
        CardPosY = s.CardPosY,
        ArrowAnchorX = s.ArrowAnchorX,
        ArrowAnchorY = s.ArrowAnchorY,
        HighlightX0 = s.HighlightX0,
        HighlightY0 = s.HighlightY0,
        HighlightX1 = s.HighlightX1,
        HighlightY1 = s.HighlightY1,
    };

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static T ParseEnum<T>(string? text, T fallback) where T : struct
        => Enum.TryParse<T>(text, ignoreCase: true, out var v) ? v : fallback;
}
