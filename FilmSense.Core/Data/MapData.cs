#nullable disable
using System;
using System.Collections.Generic;

namespace FilmSenseStudio.Data;

/// <summary>Substrate outline shape of a mapping dataset.</summary>
public enum MapSubstrateShape
{
    Circle = 0,
    Rectangle = 1,
}

/// <summary>
/// A Film Sense mapping (translation) dataset: per-location ellipsometric spectra plus the
/// instrument's fitted parameter values at each location. Loaded from
/// Film_Sense_TranslationData files; map points are materialized into
/// <see cref="EllipsometryData"/> on demand (see <see cref="ToEllipsometryData"/>).
/// </summary>
public sealed class MapData
{
    public double[] Wavelengths { get; set; } = Array.Empty<double>();

    public double NominalAOI { get; set; } = 65.0;

    /// <summary>True when the file's nominal AOI was negative (zone-averaged measurements).</summary>
    public bool ZoneAveraged { get; set; }

    /// <summary>
    /// False when the source file carried only Psi spectra (no Delta / N,C,S) — e.g. a Psi/Intensity
    /// map. Materialized points then set <see cref="EllipsometryData.HasDelta"/> so the fit uses only
    /// the Psi channel.
    /// </summary>
    public bool HasDelta { get; set; } = true;

    /// <summary>
    /// True when per-point intensity spectra should be exposed as the bundled view-only reflectance
    /// channel of materialized points (Psi/Delta/Intensity maps). False for native FS maps, whose
    /// per-wavelength intensity is LED-relative and already shown via the map's Intensity quantity.
    /// </summary>
    public bool IntensityAsReflectance { get; set; }

    /// <summary>
    /// Auto-detected sample outline as a closed polygon in data coordinates (see
    /// Analysis.MapOutline). When present it overrides <see cref="SubstrateShape"/>/<see cref="XSize"/>
    /// as the substrate boundary of the 2D heatmap and the 3D surface. Null = use the declared shape.
    /// </summary>
    public double[] OutlineX { get; set; }

    public double[] OutlineY { get; set; }

    public bool HasOutline => OutlineX is { Length: >= 3 } && OutlineY?.Length == OutlineX.Length;

    /// <summary>
    /// When the auto-detected outline is a circle, its exact fitted center/radius (data mm).
    /// Radius &lt;= 0 = the outline is not circular. Renderers use the analytic circle (smooth
    /// anti-aliased edge, polar 3D mesh) instead of the sampled polygon.
    /// </summary>
    public double OutlineCenterX { get; set; }

    public double OutlineCenterY { get; set; }

    public double OutlineRadius { get; set; }

    public bool HasCircleOutline => HasOutline && OutlineRadius > 0;

    public List<LedLineshape> LedLineshapes { get; set; } = new();

    /// <summary>
    /// Being measured now (Map mode): the plots show the whole substrate (<see cref="XSize"/>, and <see cref="YSize"/>
    /// for a rectangle) as an outline, the planned points and the stage's path through them, and color only the area
    /// the measured points cover (from the third point on).
    /// </summary>
    public bool IsLive { get; set; }

    /// <summary>Live: the pattern's points in measuring order (the stage's path), or null.</summary>
    public double[] PlannedX { get; set; }
    public double[] PlannedY { get; set; }

    /// <summary>Live: the planned point being measured now (-1 = none).</summary>
    public int LiveTarget { get; set; } = -1;

    /// <summary>Live: "12 of 49 points", then "about 3 min left" on a second line, shown on the map.</summary>
    public string LiveStatus { get; set; }

    public MapSubstrateShape SubstrateShape { get; set; } = MapSubstrateShape.Circle;

    /// <summary>Pattern type id (as listed in the instrument's Edit Scan Pattern dialog).</summary>
    public int PatternType { get; set; }

    /// <summary>Substrate dimensions in mm (for circles, XSize is the diameter).</summary>
    public double XSize { get; set; }

    public double YSize { get; set; }

    public bool ShowContour { get; set; }

    /// <summary>Names of the fitted parameters stored at each map point.</summary>
    public List<string> ParamNames { get; set; } = new();

    public List<MapPoint> Points { get; set; } = new();

    /// <summary>General information line from the end of the file.</summary>
    public string Info { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    /// <summary>
    /// Where the camera's picture of each point is (Map mode with "save a camera image at each point"): a folder of
    /// "P007 (12.5, -30).jpg" files, named by the point's place; null = none. Not part of the data file: it comes
    /// from the measurement history, or the "&lt;name&gt;_images" folder beside a saved map.
    /// </summary>
    public string ImagesFolder { get; set; }

    // ---- App-side sequential map fit results (replace the file's results when present) ----

    /// <summary>Fitted parameter names from the app's sequential map fit (empty until a map fit runs).</summary>
    public List<string> FitResultNames { get; set; } = new();

    /// <summary>Per-point fitted values, parallel to <see cref="Points"/>; null entries = not fitted yet.</summary>
    public List<double[]> FitResultValues { get; set; } = new();

    /// <summary>Per-point fit MSE ("RMSE"), parallel to <see cref="Points"/>; null until a map fit runs.</summary>
    public List<double> FitMse { get; set; }

    /// <summary>True once the app's sequential map fit has produced results.</summary>
    public bool HasAppFitResults => FitMse != null;

    /// <summary>Copy of the model the app's map fit started from. With a point's fitted values applied it is that
    /// point's model, which is how derived results (Additional Parameters) are mapped, unaffected by later edits.</summary>
    public Model.ModelObject FitModel { get; set; }

    // ---- Line-scan detection ----

    private bool _lineChecked;
    private bool _isLineScan;
    private double[] _linePositions = Array.Empty<double>();
    private string _lineAxisTitle = "Position [mm]";

    /// <summary>
    /// True when the measurement locations are collinear - the "map" is really a 1-D line scan
    /// (only one axis of the mapping stage was used, or a straight oblique path). A contour /
    /// 3D surface is meaningless then; hosts render a position-vs-value scatter plot instead,
    /// with <see cref="LinePositions"/> as the X axis. A map being measured (<see cref="IsLive"/>) always shows as a
    /// wafer, even while its first points are in a line.
    /// </summary>
    public bool IsLineScan { get { if (IsLive) return false; DetectLineScan(); return _isLineScan; } }

    /// <summary>Per-point scan position [mm] (parallel to <see cref="Points"/>); empty unless <see cref="IsLineScan"/>.</summary>
    public double[] LinePositions { get { DetectLineScan(); return _linePositions; } }

    /// <summary>Axis title for the line-scan position axis ("X [mm]", "Y [mm]" or "Position [mm]").</summary>
    public string LineAxisTitle { get { DetectLineScan(); return _lineAxisTitle; } }

    /// <summary>Recomputes the line-scan detection on next access (call after adding/removing points).</summary>
    public void InvalidateLineScan() => _lineChecked = false;

    private void DetectLineScan()
    {
        if (_lineChecked) return;
        _lineChecked = true;
        _isLineScan = false;
        _linePositions = Array.Empty<double>();
        _lineAxisTitle = "Position [mm]";

        int n = Points.Count;
        if (n < 2) return;

        // PCA of the (X, Y) locations: the scan is a line when the spread perpendicular to the
        // dominant direction is negligible next to the spread along it. The absolute floor
        // (0.05 mm) absorbs stage jitter without letting a genuinely 2-D pattern qualify.
        double mx = 0, my = 0;
        foreach (var p in Points) { mx += p.X; my += p.Y; }
        mx /= n; my /= n;

        double sxx = 0, sxy = 0, syy = 0;
        foreach (var p in Points)
        {
            double dx = p.X - mx, dy = p.Y - my;
            sxx += dx * dx; sxy += dx * dy; syy += dy * dy;
        }

        double half = 0.5 * (sxx + syy);
        double disc = Math.Sqrt(Math.Max(0.0, half * half - (sxx * syy - sxy * sxy)));
        double major = half + disc, minor = Math.Max(0.0, half - disc);
        if (major <= 0) return;   // all points at the same location

        double majorRms = Math.Sqrt(major / n);
        double minorRms = Math.Sqrt(minor / n);
        if (minorRms > Math.Max(0.05, 0.02 * majorRms)) return;

        // Major-axis direction (eigenvector); oriented so positions increase with X (or with Y
        // for a vertical scan) so the plot reads like the stage coordinate.
        double ux, uy;
        if (Math.Abs(sxy) < 1e-12 * Math.Max(sxx, syy)) { ux = sxx >= syy ? 1 : 0; uy = sxx >= syy ? 0 : 1; }
        else { ux = sxy; uy = major - sxx; }
        double len = Math.Sqrt(ux * ux + uy * uy);
        if (len <= 0) return;
        ux /= len; uy /= len;
        if (ux < 0 || (Math.Abs(ux) < 1e-9 && uy < 0)) { ux = -ux; uy = -uy; }

        var pos = new double[n];
        if (Math.Abs(ux) >= 0.9999)
        {
            for (int i = 0; i < n; i++) pos[i] = Points[i].X;
            _lineAxisTitle = "X [mm]";
        }
        else if (Math.Abs(uy) >= 0.9999)
        {
            for (int i = 0; i < n; i++) pos[i] = Points[i].Y;
            _lineAxisTitle = "Y [mm]";
        }
        else
        {
            for (int i = 0; i < n; i++) pos[i] = (Points[i].X - mx) * ux + (Points[i].Y - my) * uy;
            _lineAxisTitle = "Position [mm]";
        }

        _isLineScan = true;
        _linePositions = pos;
    }

    /// <summary>
    /// Index of the per-point corrected angle of incidence in <see cref="ParamNames"/>, or -1. With angle
    /// correction on, FS-1 stores it as the LAST parameter column, named "CorrAngle", and re-analyzes each
    /// point at that angle (AnalMod.cpp Re-Analyze Mapping Data; Trans.cpp on a point click).
    /// </summary>
    public int CorrAngleIndex =>
        ParamNames.Count > 0 && ParamNames[^1] == CorrAngleName ? ParamNames.Count - 1 : -1;

    /// <summary>The corrected-angle column's name, as FS-1 writes it.</summary>
    public const string CorrAngleName = "CorrAngle";

    /// <summary>
    /// True for a stored column that is a hardware reading of the point, not a result of the instrument's own fit:
    /// the Z height, the angle detector (FS-1 names it "FrontY") and the corrected angle. These stay map quantities
    /// when the app's fit results replace the file's.
    /// </summary>
    public static bool IsHardwareParam(string name) => name is "Z Height" or "FrontY" or "Angle Detector" or CorrAngleName;

    /// <summary>The angle of incidence a point is analyzed at: its corrected angle when the file has one, else the nominal AOI.</summary>
    public double PointAngle(int pointIndex)
    {
        int k = CorrAngleIndex;
        var vals = Points[pointIndex].ParamValues;
        return k >= 0 && k < vals.Length && double.IsFinite(vals[k]) && vals[k] > 0 ? vals[k] : NominalAOI;
    }

    /// <summary>
    /// Builds a standard single-point ellipsometry dataset for the given map point so it can flow
    /// through the normal spectral plotting / fitting paths (at the point's own angle, see <see cref="PointAngle"/>).
    /// </summary>
    public EllipsometryData ToEllipsometryData(int pointIndex)
    {
        if (pointIndex < 0 || pointIndex >= Points.Count)
            throw new ArgumentOutOfRangeException(nameof(pointIndex));

        var p = Points[pointIndex];
        double aoi = PointAngle(pointIndex);
        Analysis.FsDataParser.DerivePsiDelta(p.N, p.C, p.S, out var psiArr, out var deltaArr);

        int len = p.DegPol.Length;
        var depol = new double[len];
        for (int i = 0; i < len; i++)
            depol[i] = 1.0 - p.DegPol[i];

        var ell = new EllipsometryData
        {
            Wavelengths = Wavelengths,
            AnglesOfIncidence = new List<double> { aoi },
            SelectedAngles = new List<double> { aoi },
            Psi = new List<double[]> { psiArr },
            Delta = new List<double[]> { deltaArr },
            N = new List<double[]> { (double[])p.N.Clone() },
            C = new List<double[]> { (double[])p.C.Clone() },
            S = new List<double[]> { (double[])p.S.Clone() },
            Depolarization = new List<double[]> { depol },
            LedLineshapes = LedLineshapes,
            HasDelta = HasDelta,
            ZoneAveraged = ZoneAveraged,
        };

        // Psi/Delta/Intensity maps carry a per-point intensity spectrum; expose it as the bundled
        // view-only reflectance channel. Never fit: the values are relative.
        if (IntensityAsReflectance && p.Intensity is { Length: > 0 })
        {
            ell.Reflectance = new IntensityData
            {
                Kind = MeasurementKind.Reflection,
                Wavelengths = Wavelengths,
                AnglesOfIncidence = new List<double> { aoi },
                SelectedAngles = new List<double> { aoi },
                Values = new List<double[]> { (double[])p.Intensity.Clone() },
            };
        }

        return ell;
    }

    /// <summary>Short display label for a map point, e.g. "(12.5, -30.0)".</summary>
    public string PointLabel(int pointIndex)
    {
        var p = Points[pointIndex];
        return $"({p.X:0.#}, {p.Y:0.#})";
    }
}

/// <summary>One measurement location of a mapping dataset. Arrays are parallel to the map's wavelengths.</summary>
public sealed class MapPoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public double AlignX { get; set; }
    public double AlignY { get; set; }
    public double AvgIntensity { get; set; }

    public double[] N { get; set; } = Array.Empty<double>();
    public double[] C { get; set; } = Array.Empty<double>();
    public double[] S { get; set; } = Array.Empty<double>();

    /// <summary>Degree of polarization per wavelength (depolarization = 1 - P).</summary>
    public double[] DegPol { get; set; } = Array.Empty<double>();

    /// <summary>Per-wavelength intensity values.</summary>
    public double[] Intensity { get; set; } = Array.Empty<double>();

    /// <summary>Fitted parameter values at this location (parallel to MapData.ParamNames).</summary>
    public double[] ParamValues { get; set; } = Array.Empty<double>();
}
