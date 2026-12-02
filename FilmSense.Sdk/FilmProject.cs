using FilmSense.Sdk.Licensing;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Data;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using CoreSample = FilmSenseStudio.Analysis.ProjectSample;

namespace FilmSense.Sdk;

/// <summary>One sample of a <see cref="FilmProject"/>: a measurement and its model.</summary>
public sealed class ProjectSample
{
    internal ProjectSample(string name, Measurement? measurement, FilmModel model)
    {
        Name = name;
        Measurement = measurement;
        Model = model;
    }

    /// <summary>The sample's name (FS Studio shows it in the sample list).</summary>
    public string Name { get; set; }

    /// <summary>The ellipsometry measurement, or null for a reflectance / transmittance sample (kept as it was when
    /// the project is saved again; see <see cref="IsIntensityData"/>).</summary>
    public Measurement? Measurement { get; set; }

    /// <summary>The sample's model.</summary>
    public FilmModel Model { get; set; }

    /// <summary>Included in multi-sample fits (FS Studio's sample check box).</summary>
    public bool Selected { get; set; } = true;

    /// <summary>True for a reflectance or transmittance sample (its data is carried through, not exposed).</summary>
    public bool IsIntensityData => Intensity != null;

    internal IntensityData? Intensity { get; init; }
    internal SampleDataType DataType { get; init; } = SampleDataType.Ellipsometry;

    // FS Studio's multi-sample fit settings, carried through a re-save (not exposed)
    internal bool IncludeInFit { get; init; } = true;
    internal double FitWeightPercent { get; init; } = 100.0;
}

/// <summary>
/// An FS Studio project (.proj): one or more samples, each a measurement with its model, plus the last fit. Open a
/// project saved by FS Studio, or make one from your measurement and model and save it for FS Studio to open.
/// <code>
/// var project = FilmProject.Create(data, model);
/// project.LastFit = Fitting.Fit(model, data);
/// project.Save("sample.proj");
/// </code>
/// </summary>
public sealed class FilmProject
{
    private ProjectData? _opened;   // what was read, so fields the SDK does not use (multi-sample history, …) are kept

    private FilmProject() { }

    /// <summary>The samples, in FS Studio's order.</summary>
    public List<ProjectSample> Samples { get; } = new();

    /// <summary>The sample FS Studio shows (index into <see cref="Samples"/>).</summary>
    public int ActiveIndex { get; set; }

    /// <summary>The active sample, or null when there are none.</summary>
    public ProjectSample? Active => Samples.Count == 0 ? null : Samples[Math.Clamp(ActiveIndex, 0, Samples.Count - 1)];

    /// <summary>The active sample's measurement.</summary>
    public Measurement? Measurement => Active?.Measurement;

    /// <summary>The active sample's model.</summary>
    public FilmModel? Model => Active?.Model;

    /// <summary>The last fit (FS Studio shows its RMSE and values when it opens the project). Error bars are not kept
    /// in projects.</summary>
    public FitResult? LastFit { get; set; }

    /// <summary>A new project with one sample.</summary>
    public static FilmProject Create(Measurement? measurement, FilmModel model, string? name = null)
    {
        Guard.Enter();
        var p = new FilmProject();
        p.Add(measurement, model, name);
        return p;
    }

    /// <summary>Adds a sample (a measurement and its model); returns it.</summary>
    public ProjectSample Add(Measurement? measurement, FilmModel model, string? name = null)
    {
        var s = new ProjectSample(name ?? (measurement?.FilePath is { } f ? Path.GetFileName(f) : $"Sample {Samples.Count + 1}"), measurement, model);
        Samples.Add(s);
        return s;
    }

    /// <summary>Opens a project saved by FS Studio or by <see cref="Save"/>.</summary>
    public static FilmProject Open(string path)
    {
        Guard.Enter();
        var data = JsonConvert.DeserializeObject<ProjectData>(File.ReadAllText(path))
                   ?? throw new InvalidDataException("Not an FS Studio project.");
        if (data.SystemAnalysis != null)
            throw new NotSupportedException("This is a system-calibration project; open it in FS Studio.");

        var p = new FilmProject { _opened = data, ActiveIndex = data.ActiveSampleIndex };
        foreach (var s in data.Samples)
        {
            var model = string.IsNullOrWhiteSpace(s.ModelJson) ? new FilmModel(new FilmSenseStudio.Model.ModelObject()) : FilmModel.FromJson(s.ModelJson);
            bool ellipsometry = s.DataType == SampleDataType.Ellipsometry;
            var m = ellipsometry && s.Data != null ? Measurement.FromData(s.Data, string.IsNullOrEmpty(s.FileName) ? null : s.FileName) : null;
            p.Samples.Add(new ProjectSample(string.IsNullOrEmpty(s.Label) ? s.FileName ?? "" : s.Label, m, model)
            {
                Selected = s.IsSelected,
                Intensity = ellipsometry ? null : s.Intensity,
                DataType = s.DataType,
                IncludeInFit = s.IncludeInFit,
                FitWeightPercent = s.FitWeightPercent,
            });
        }
        if (!double.IsNaN(data.LastFitMse))
            p.LastFit = new FitResult(data.LastFitMse,
                data.LastFitParameters.Select(x => new FittedParameter(x.Name, x.Value, double.NaN)).ToList());
        return p;
    }

    /// <summary>Saves the project (.proj) for FS Studio, stamped "Powered by Film Sense" (the project's and each
    /// model's <c>PoweredBy</c> field).</summary>
    public void Save(string path)
    {
        Guard.Enter();
        if (Samples.Count == 0) throw new InvalidOperationException("The project has no samples.");
        var data = _opened ?? new ProjectData();
        data.Samples = Samples.Select(s => new CoreSample
        {
            Label = s.Name,
            FileName = s.Measurement?.FilePath is { } f ? Path.GetFileName(f) : s.Name,
            IsSelected = s.Selected,
            DataType = s.DataType,
            Data = s.Measurement?.Data,
            Intensity = s.Intensity,
            ModelJson = s.Model.ToJson(),
            IncludeInFit = s.IncludeInFit,
            FitWeightPercent = s.FitWeightPercent,
        }).ToList();
        data.ActiveSampleIndex = Math.Clamp(ActiveIndex, 0, Samples.Count - 1);
        data.LastFileName = Active?.Name ?? "";
        data.LastFitMse = LastFit?.Rmse ?? double.NaN;
        data.LastFitParameters = LastFit?.Parameters.Select(x => new ProjectParam { Name = x.Key, Value = x.Value }).ToList() ?? new();

        var jo = JObject.FromObject(data);
        if (Attribution.FileStamp is { Length: > 0 } stamp) jo["PoweredBy"] = stamp;
        File.WriteAllText(path, jo.ToString(Formatting.Indented));
    }
}
