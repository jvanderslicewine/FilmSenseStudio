#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FilmSenseStudio.Analysis.Mapping;

public enum MapSubstrate
{
    Circle = 0,
    Rectangle = 1,
}

/// <summary>
/// Scan pattern types, numbered as the instrument's Edit Scan Pattern dialog (and its pattern files) up to
/// <see cref="DiscretePoints"/>. <see cref="Sunflower"/> is FS Studio's own: the instrument does not know it, so
/// its pattern files and map files carry it as discrete points (<see cref="ScanPatternGenerator.InstrumentPattern"/>).
/// </summary>
public enum MapPatternType
{
    SquareGrid = 0,
    RectangularGrid = 1,
    PolarGrid = 2,
    Cross = 3,
    VerticalLine = 4,
    HorizontalLine = 5,
    Points25 = 6,
    Points49 = 7,
    Points81 = 8,
    Points121 = 9,
    Points169 = 10,
    Points225 = 11,
    DiscretePoints = 12,

    /// <summary>
    /// Evenly spread points on a golden-angle (Vogel) spiral, set by their number
    /// (<see cref="MapRecipe.TotalPoints"/>): see <see cref="ScanPatternGenerator"/>.
    /// </summary>
    Sunflower = 13,
}

/// <summary>Where the pattern sits (the instrument's Pattern Offset, minus Deskew).</summary>
public enum MapPatternOffset
{
    None = 0,
    CenterAtCurrentPosition = 1,
    FirstPointAtCurrentPosition = 2,
    Custom = 3,
}

/// <summary>When the stage's Z auto-align runs during a map.</summary>
public enum MapZAlign
{
    EveryPoint,
    OnceAtCenter,
    None,
}

public sealed record MapPatternPoint(double X, double Y);

/// <summary>What a map measures at each point.</summary>
public enum MapMeasurementType
{
    Ellipsometry = 0,
    TransmissionIntensity = 1,
}

/// <summary>
/// A mapping recipe, everything a map needs:
/// <list type="bullet">
/// <item>the scan (the instrument's scan-pattern settings, so patterns move between the two: see <see cref="ScanPatternFile"/>);</item>
/// <item>the measurement (type, acquisition time, high accuracy = the FS-1's Zone Average);</item>
/// <item>what happens at each point (Z auto-align, a camera image) and at the end (return to load);</item>
/// <item>optionally the FS Studio model the points are fit with.</item>
/// </list>
/// <see cref="SinglePointId"/> is the built-in "Single Point" (Z align where the stage is, then one measurement); the
/// others are named and saved as a whole. Saved as JSON by <see cref="MapRecipeStore"/>.
/// </summary>
public sealed class MapRecipe
{
    public const string SinglePointId = "single";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "New recipe";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSinglePoint => Id == SinglePointId;

    /// <summary>Single Point: always there, and set up on the Map page itself.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBuiltIn => IsSinglePoint;

    /// <summary>The built-in Single Point: one point where the stage is (the scan fields say so for pattern export).</summary>
    public static MapRecipe NewSinglePoint(double acquisitionTime) => new()
    {
        Id = SinglePointId,
        Name = "Single Point",
        Pattern = MapPatternType.DiscretePoints,
        Points = new() { new MapPatternPoint(0, 0) },
        Offset = MapPatternOffset.CenterAtCurrentPosition,
        ZAlign = MapZAlign.EveryPoint,
        ReturnToLoad = false,
        AcquisitionTime = acquisitionTime,
    };

    public MapSubstrate Substrate { get; set; } = MapSubstrate.Circle;

    /// <summary>Diameter (circle) or width (rectangle), mm.</summary>
    public double SizeX { get; set; } = 200;

    /// <summary>Height of a rectangle, mm (a circle ignores it).</summary>
    public double SizeY { get; set; } = 200;

    /// <summary>Polar grid on a circle: diameter of the center region left out, mm (0 = a point at the center).</summary>
    public double HoleDiameter { get; set; }

    public double EdgeExclusion { get; set; } = 5;

    public MapPatternType Pattern { get; set; } = MapPatternType.Points49;

    /// <summary>Point spacing (mm); X spacing for a rectangular grid; R spacing for a polar grid.</summary>
    public double Spacing { get; set; } = 10;

    /// <summary>Y spacing (mm) for a rectangular grid; θ increment (degrees) for a polar grid.</summary>
    public double Spacing2 { get; set; } = 30;

    /// <summary>
    /// Square grid only: the number of points in the widest row, inside the edge exclusion, instead of a
    /// spacing; null = <see cref="Spacing"/> sets the grid. An even count puts no point at the center.
    /// </summary>
    public int? GridPointsAcross { get; set; }

    /// <summary>
    /// Square, rectangular and polar grids: about how many points, instead of spacings; null = the spacings set the
    /// grid. The spacing is then the same in X and Y, and a polar grid's points sit about one ring spacing apart
    /// (<see cref="ScanPatternGenerator.SolveTotal"/>). The sunflower is always set by this number.
    /// </summary>
    public int? TotalPoints { get; set; }

    /// <summary>
    /// Sunflower: the ring of points on the edge exclusion, as a factor α: round(α·√points) of the points sit exactly
    /// on it and the others close up to it (0 = none, the plain sunflower, whose outermost points step in a little
    /// one after the other; about 2 gives an even edge).
    /// </summary>
    public double SunflowerEdge { get; set; }

    /// <summary>Sunflower: the whole pattern turned counterclockwise by this angle (degrees).</summary>
    public double SunflowerRotation { get; set; }

    /// <summary>A wafer flat at the bottom (circle only): points within <see cref="FlatWidth"/> of it are left out.</summary>
    public bool HasFlat { get; set; }

    public double FlatWidth { get; set; } = 5;

    public MapPatternOffset Offset { get; set; } = MapPatternOffset.None;

    public double OffsetX { get; set; }

    public double OffsetY { get; set; }

    /// <summary>The points of a Discrete Points pattern (mm).</summary>
    public List<MapPatternPoint> Points { get; set; } = new();

    /// <summary>The instrument's "Show Contour" flag (kept for pattern files; FS Studio always draws the map).</summary>
    public bool ShowContour { get; set; } = true;

    public MapZAlign ZAlign { get; set; } = MapZAlign.EveryPoint;

    /// <summary>Save a camera image at every point (when a camera is connected).</summary>
    public bool SaveImages { get; set; }

    public MapMeasurementType MeasurementType { get; set; } = MapMeasurementType.Ellipsometry;

    /// <summary>Acquisition time per point, seconds.</summary>
    public double AcquisitionTime { get; set; } = 2.5;

    /// <summary>High accuracy, the FS-1's Zone Average: each measurement averages the two polarizer zones (the FS-1 default).</summary>
    public bool HighAccuracy { get; set; } = true;

    public bool ReturnToLoad { get; set; } = true;

    /// <summary>The FS Studio model the points are fit with (its JSON), or null to use whatever is in Analysis.</summary>
    public string? ModelJson { get; set; }

    public string? ModelName { get; set; }

    public MapRecipe Clone() => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = Name,
        Substrate = Substrate,
        SizeX = SizeX,
        SizeY = SizeY,
        HoleDiameter = HoleDiameter,
        EdgeExclusion = EdgeExclusion,
        Pattern = Pattern,
        Spacing = Spacing,
        Spacing2 = Spacing2,
        GridPointsAcross = GridPointsAcross,
        TotalPoints = TotalPoints,
        SunflowerEdge = SunflowerEdge,
        SunflowerRotation = SunflowerRotation,
        HasFlat = HasFlat,
        FlatWidth = FlatWidth,
        Offset = Offset,
        OffsetX = OffsetX,
        OffsetY = OffsetY,
        Points = Points.ToList(),
        ShowContour = ShowContour,
        ZAlign = ZAlign,
        SaveImages = SaveImages,
        MeasurementType = MeasurementType,
        AcquisitionTime = AcquisitionTime,
        HighAccuracy = HighAccuracy,
        ReturnToLoad = ReturnToLoad,
        ModelJson = ModelJson,
        ModelName = ModelName,
    };

    public static string PatternLabel(MapPatternType t) => t switch
    {
        MapPatternType.SquareGrid => "Square grid",
        MapPatternType.RectangularGrid => "Rectangular grid",
        MapPatternType.PolarGrid => "Polar grid",
        MapPatternType.Cross => "Cross",
        MapPatternType.VerticalLine => "Vertical line",
        MapPatternType.HorizontalLine => "Horizontal line",
        MapPatternType.Points25 => "25-point pattern",
        MapPatternType.Points49 => "49-point pattern",
        MapPatternType.Points81 => "81-point pattern",
        MapPatternType.Points121 => "121-point pattern",
        MapPatternType.Points169 => "169-point pattern",
        MapPatternType.Points225 => "225-point pattern",
        MapPatternType.DiscretePoints => "Discrete points",
        MapPatternType.Sunflower => "Sunflower",
        _ => t.ToString(),
    };

    /// <summary>"Ellipsometry · 2.5 s · high accuracy".</summary>
    public string MeasurementSummary()
    {
        string type = MeasurementType == MapMeasurementType.TransmissionIntensity ? "Transmission intensity" : "Ellipsometry";
        string time = AcquisitionTime.ToString("0.###", CultureInfo.CurrentCulture) + " s";
        return HighAccuracy ? $"{type} · {time} · high accuracy" : $"{type} · {time}";
    }

    /// <summary>"Ø200 mm · 49 points" (the rest is in <see cref="Details"/>).</summary>
    public string Summary(int pointCount) => $"{SizeText} · {pointCount} point{(pointCount == 1 ? "" : "s")}";

    /// <summary>"Ø200 mm" or "100 × 80 mm".</summary>
    private string SizeText => Substrate == MapSubstrate.Circle ? $"Ø{F(SizeX)} mm" : $"{F(SizeX)} × {F(SizeY)} mm";

    /// <summary>Everything about the scan, one item per line (the Map page's scan info).</summary>
    public string Details(int pointCount)
    {
        var lines = new List<string>
        {
            $"{PatternLabel(Pattern)}, {pointCount} point{(pointCount == 1 ? "" : "s")}",
            (Substrate == MapSubstrate.Circle ? $"Wafer Ø{F(SizeX)} mm" : $"Rectangle {F(SizeX)} × {F(SizeY)} mm")
                + $", {F(EdgeExclusion)} mm edge exclusion",
        };
        if (Substrate == MapSubstrate.Circle && HasFlat) lines.Add($"Flat: points within {F(FlatWidth)} mm of it left out");
        if (Pattern == MapPatternType.Sunflower)
        {
            var solved = ScanPatternGenerator.SolveTotal(this);
            if (solved.Points.Count > 1) lines.Add($"Neighboring points about {solved.Spacing.ToString("0.#", CultureInfo.InvariantCulture)} mm apart");
            if (solved.EdgePoints > 0) lines.Add($"{solved.EdgePoints} of the points on the edge exclusion");
            if (SunflowerRotation != 0) lines.Add($"Turned {F(SunflowerRotation)}°");
        }
        else if (ScanPatternGenerator.ByTotal(this, out int total))
        {
            double step = ScanPatternGenerator.SolveTotal(this).Spacing;
            lines.Add(Pattern == MapPatternType.PolarGrid
                ? $"Set by number of points ({total}): rings {F(step)} mm apart, points about as far apart along them"
                : $"Set by number of points ({total}): spacing {F(step)} mm in X and Y");
            if (Pattern == MapPatternType.PolarGrid && Substrate == MapSubstrate.Circle && HoleDiameter > 0) lines.Add($"Center Ø{F(HoleDiameter)} mm left out");
        }
        else switch (Pattern)
        {
            case MapPatternType.SquareGrid:
                lines.Add(GridPointsAcross is int across ? $"{across} points across" : $"Spacing {F(Spacing)} mm");
                break;
            case MapPatternType.RectangularGrid:
                lines.Add($"Spacing {F(Spacing)} mm in X, {F(Spacing2)} mm in Y");
                break;
            case MapPatternType.PolarGrid:
                lines.Add($"Spacing {F(Spacing)} mm in R, {F(Spacing2)}° in θ");
                if (Substrate == MapSubstrate.Circle && HoleDiameter > 0) lines.Add($"Center Ø{F(HoleDiameter)} mm left out");
                break;
            case MapPatternType.Cross:
            case MapPatternType.VerticalLine:
            case MapPatternType.HorizontalLine:
                lines.Add($"Spacing {F(Spacing)} mm");
                break;
        }
        lines.Add(Offset switch
        {
            MapPatternOffset.CenterAtCurrentPosition => "Centered where the stage is",
            MapPatternOffset.FirstPointAtCurrentPosition => "First point where the stage is",
            MapPatternOffset.Custom => $"Offset ({F(OffsetX)}, {F(OffsetY)}) mm",
            _ => "Centered on the stage",
        });
        lines.Add(ZAlign switch
        {
            MapZAlign.EveryPoint => "Z align at each point",
            MapZAlign.OnceAtCenter => "Z align once, at the center",
            _ => "No Z align",
        });
        lines.Add(SaveImages ? "A camera image saved at each point" : "No camera images saved");
        lines.Add(ReturnToLoad ? "Back to the load position at the end" : "The stage stays at the end");
        return string.Join("\n", lines);
    }

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
