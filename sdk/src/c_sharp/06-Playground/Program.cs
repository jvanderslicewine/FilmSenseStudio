// FilmSense SDK example 7: the SDK Playground. A local web app for trying the SDK by hand: open a measurement, build a
// model layer by layer (FS Studio's model diagram updates as you go), edit and fit it, run the AI fit, and download the
// model and its diagram. Everything happens through the SDK's public API, in this file.
//   dotnet run          (opens http://localhost:5279 in your browser; Ctrl+C stops it; --no-browser to skip opening it)
using System.Diagnostics;
using System.Text.Json.Serialization;
using FilmSense.Sdk;
using FilmSense.Sdk.Licensing;

const string Url = "http://localhost:5279";

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(Url);   // this computer only
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals);
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

// "Powered by Film Sense": a program with a user interface shows the badge, and the SDK checks that it is on screen.
// The page reports with every request whether its badge is visible (uncovered, full size); while it is not, SDK calls
// throw AttributionException.
Attribution.RegisterBadge(PageBadge.Instance);
app.Use(async (ctx, next) =>
{
    PageBadge.Instance.Visible = ctx.Request.Headers["X-FS-Badge"] == "visible";
    await next();
});

var s = new Session();
string tempDir = Path.Combine(Path.GetTempPath(), "FilmSensePlayground");
Directory.CreateDirectory(tempDir);

// ---- reading ----------------------------------------------------------------------------------------------------------

app.MapGet("/api/state", () => Run(() =>
{
    if (s.Model == null && !s.Started)
    {
        s.Started = true;
        s.Model = FilmModel.Create("Si");
        if (Examples().FirstOrDefault() is { } first) s.Data = Measurement.Open(first);
    }
}));

app.MapGet("/api/library", () => Material.LibraryList.Select(m => new { m.Name, m.Category }));

app.MapGet("/api/examples", () => Examples().Select(p => new { name = Path.GetFileName(p), path = p }));

app.MapGet("/api/info", () => new
{
    sdk = FilmSenseSdk.ApiVersion.ToString(3),
    engine = FilmSenseSdk.EngineVersion,
    prebuilt = FilmModel.PrebuiltNames,
    aiSubstrates = SafeAiSubstrates(),
    licenseLocations = License.SearchLocations,
});

app.MapGet("/api/curves", (int angle) =>
{
    lock (s)
    {
        if (s.Model == null || s.Data == null) return Results.Json(new { });
        try
        {
            int a = Math.Clamp(angle, 0, s.Data.AnglesOfIncidence.Count - 1);
            var (n, c, sv) = s.Data.Ncs(a);
            var (mn, mc, ms) = Fitting.Calculate(s.Model, s.Data, a);
            return Results.Json(new
            {
                wavelengths = s.Data.Wavelengths, angle = s.Data.AnglesOfIncidence[a],
                measured = new { N = n, C = c, S = sv }, model = new { N = mn, C = mc, S = ms },
            });
        }
        catch (Exception e) { return Results.Json(new { error = e.Message }); }
    }
});

// ---- measurement and model --------------------------------------------------------------------------------------------

app.MapPost("/api/measurement/open", (PathSpec p) => Run(() => { s.Data = Measurement.Open(p.Path); s.LastFit = null; }));

app.MapPost("/api/measurement/upload", async (HttpRequest req, string name) =>
{
    string path = await SaveUpload(req, name);
    return Run(() => { s.Data = Measurement.Open(path); s.LastFit = null; });
});

app.MapPost("/api/model/new", (NewSpec n) => Run(() =>
{
    s.Model = n.Prebuilt is { Length: > 0 } pre ? FilmModel.Prebuilt(pre) : FilmModel.Create(n.Substrate ?? "Si");
    s.LastFit = null; s.LastAi = null;
}));

app.MapPost("/api/model/upload", async (HttpRequest req, string name) =>
{
    string path = await SaveUpload(req, name);
    return Run(() => { s.Model = FilmModel.Load(path); s.LastFit = null; s.LastAi = null; });
});

// ---- building ---------------------------------------------------------------------------------------------------------

app.MapPost("/api/layer/add", (LayerSpec l) => Run(() =>
{
    var model = RequireModel();
    var material = MakeMaterial(l);
    ModelLayer layer = l.Backside ? model.AddBacksideLayer(material, l.Thickness, l.Fit)
        : l.Position is { } pos and > 0 ? model.InsertLayer(pos, material, l.Thickness, l.Fit)
        : model.AddLayer(material, l.Thickness, l.Fit);
    if (l.Name is { Length: > 0 } name) layer.Name = name;
}));

app.MapPost("/api/layer/remove", (NumberSpec n) => Run(() => RequireModel().RemoveLayer(n.Number)));

app.MapPost("/api/layer/rename", (RenameSpec r) => Run(() => RequireModel().Layer(r.Number).Name = r.Name));

app.MapPost("/api/layer/grade", (GradeSpec g) => Run(() =>
{
    var layer = RequireModel().Layer(g.Number);
    if (g.Percent is { } pct) layer.Grade(pct); else layer.RemoveGrading();
}));

app.MapPost("/api/layer/material", (MaterialSwap m) => Run(() => RequireModel().Layer(m.Number).SetMaterial(MakeMaterial(m.Material))));

app.MapPost("/api/roughness", (RoughSpec r) => Run(() =>
{
    var model = RequireModel();
    if (r.On) model.AddRoughness(r.Thickness ?? 2); else model.RemoveRoughness();
}));

app.MapPost("/api/param", (ParamSpec p) => Run(() =>
{
    var model = RequireModel();
    model.SetParameter(p.Key, p.Value ?? model.Parameter(p.Key).Value, p.Fit);
}));

app.MapPost("/api/option", (OptionSpec o) => Run(() =>
{
    var opt = RequireModel().Options;
    switch (o.Name)
    {
        case "nonUniformity": opt.ThicknessNonUniformity = o.On; break;
        case "angleSpread": opt.AngleSpread = o.On; break;
        case "backsideReflection": opt.BacksideReflection = o.On; break;
        case "depolarization": opt.FitDepolarization = o.On; break;
        case "ledCorrection": opt.LedBandwidthCorrection = o.On; break;
        default: throw new ArgumentException($"Unknown option {o.Name}.");
    }
}));

app.MapPost("/api/digits", (DigitsSpec d) => Run(() => s.Digits = Math.Clamp(d.Digits, 1, 8)));

// ---- fitting ----------------------------------------------------------------------------------------------------------

app.MapPost("/api/fit", (FitSpec f) => Run(() =>
{
    var model = RequireModel();
    if (s.Data == null) throw new InvalidOperationException("Open a measurement first.");
    var sw = Stopwatch.StartNew();
    s.LastFit = Fitting.Fit(model, s.Data, f.Iterations ?? 100);
    s.LastFitSeconds = sw.Elapsed.TotalSeconds;
}));

app.MapPost("/api/ai", (AiSpec a) => Run(() =>
{
    if (s.Data == null) throw new InvalidOperationException("Open a measurement first.");
    var sw = Stopwatch.StartNew();
    var r = AiFitting.Run(s.Data, a.Substrate);
    s.Model = r.Model;
    s.LastFit = null;
    s.LastAi = new AiSummary(r.Structure, r.Thickness, r.Rmse, sw.Elapsed.TotalSeconds, r.Substrate, r.MetalSubstrateSuspected,
        r.OtherPossibleSubstrate);
}));

// ---- downloads (the SDK stamps the model file "Powered by Film Sense") -----------------------------------------------

app.MapGet("/download/model", () => s.Model == null ? Results.NotFound()
    : Results.File(System.Text.Encoding.UTF8.GetBytes(s.Model.ToJson()), "application/json", "model.mod"));

app.MapGet("/download/diagram", () => s.Model == null ? Results.NotFound()
    : Results.File(System.Text.Encoding.UTF8.GetBytes(s.Model.ToSvg(s.Digits)), "image/svg+xml", "model.svg"));

// ---- start ------------------------------------------------------------------------------------------------------------

try
{
    await app.StartAsync();
}
catch (IOException)
{
    Console.WriteLine($"The playground is already running: {Url}");
    OpenBrowser(Url);
    return;
}
Console.WriteLine($"FilmSense SDK Playground: {Url}   (Ctrl+C to stop)");
if (!args.Contains("--no-browser")) OpenBrowser(Url);
await app.WaitForShutdownAsync();

// =======================================================================================================================

IResult Run(Action action)
{
    lock (s)
    {
        string? error = null;
        try { action(); }
        catch (Exception e) { error = e.Message; }
        return Results.Json(State(error));
    }
}

object State(string? error)
{
    var lic = License.Current;
    object? model = null;
    string? svg = null, text = null;
    double? rmse = null;
    if (s.Model is { } m)
    {
        model = new
        {
            layers = m.Layers.Reverse().Select(LayerView),   // top first, as drawn
            backside = m.BacksideLayers.Select(LayerView),
            options = new
            {
                nonUniformity = m.Options.ThicknessNonUniformity, angleSpread = m.Options.AngleSpread,
                backsideReflection = m.Options.BacksideReflection, depolarization = m.Options.FitDepolarization,
                ledCorrection = m.Options.LedBandwidthCorrection,
            },
            globals = m.Parameters.Where(p => p.Layer == null),
            hasRoughness = m.Roughness != null,
        };
        svg = m.ToSvg(s.Digits);
        text = m.Describe(s.Digits + 1);
        if (s.Data != null)
            try { rmse = Fitting.Rmse(m, s.Data); }
            catch (Exception e) { error ??= e.Message; }
    }
    return new
    {
        error,
        license = lic == null ? null : new { lic.Licensee, lic.Id, expires = lic.Expires?.ToString("yyyy-MM-dd"), lic.Features, lic.WhiteLabel },
        measurement = s.Data == null ? null : new
        {
            name = Path.GetFileName(s.Data.FilePath), path = s.Data.FilePath,
            wavelengths = s.Data.Wavelengths, angles = s.Data.AnglesOfIncidence,
        },
        model, svg, text, rmse, digits = s.Digits,
        fit = s.LastFit == null ? null : new { s.LastFit.Rmse, parameters = s.LastFit.Parameters, seconds = s.LastFitSeconds },
        ai = s.LastAi,
    };
}

static object LayerView(ModelLayer l) => new
{
    l.Number, l.Name, l.Kind, l.MaterialKind, l.IsSubstrate, l.IsRoughness, l.IsBackside, l.IsGraded, l.Color,
    thickness = l.Thickness, l.FitThickness,
    thicknessKey = l.Parameters.FirstOrDefault(p => p.Name == "Thickness")?.Key,
    parameters = l.Parameters.Where(p => p.Name != "Thickness"),
};

FilmModel RequireModel() => s.Model ?? throw new InvalidOperationException("Start a model first.");

static Material MakeMaterial(LayerSpec l) => l.Kind switch
{
    "library" => Material.Library(l.Library ?? throw new ArgumentException("Choose a library material.")),
    "cauchy" => Material.Cauchy(l.A ?? 1.46, l.B ?? 0.003, l.C ?? 0, l.KAmp ?? 0),
    "cauchyfs" => Material.CauchyFs(l.N633 ?? 1.45, l.NSlope ?? 0.01, l.K633 ?? 0),
    "tl" => Material.Oscillators(l.Einf ?? 1, Oscillator.TaucLorentz(l.Amp ?? 100, l.En ?? 3.5, l.Br ?? 1, l.Eg ?? 1.1)),
    "gaussian" => Material.Oscillators(l.Einf ?? 2, Oscillator.Gaussian(l.Amp ?? 1, l.En ?? 4, l.Br ?? 0.5)),
    "drude" => Material.Oscillators(l.Einf ?? 1, Oscillator.Drude(l.Ep ?? 9, l.Br ?? 0.1)),
    "ema" => Material.Ema(Material.Library(l.Library ?? throw new ArgumentException("Choose material 1.")),
        l.Library2 is { Length: > 0 } m2 ? Material.Library(m2) : Material.Void, l.Percent ?? 20),
    _ => throw new ArgumentException($"Unknown material kind {l.Kind}."),
};

IEnumerable<string> Examples()
{
    var folders = new List<string>
    {
        Path.Combine(app.Environment.ContentRootPath, "data"),         // next to a copied playground
        Path.Combine(app.Environment.ContentRootPath, "..", "data"),   // the SDK's examples/data
    };
    for (var d = new DirectoryInfo(app.Environment.ContentRootPath); d != null; d = d.Parent)
        folders.Add(Path.Combine(d.FullName, "FilmSenseStudio", "Examples"));
    return folders.Where(Directory.Exists)
        .SelectMany(f => Directory.EnumerateFiles(f, "*.fs", SearchOption.AllDirectories))
        .Select(Path.GetFullPath).Distinct().Take(50).ToList();
}

async Task<string> SaveUpload(HttpRequest req, string name)
{
    string path = Path.Combine(tempDir, Path.GetFileName(name));
    await using (var f = File.Create(path)) await req.Body.CopyToAsync(f);
    return path;
}

static IReadOnlyList<string> SafeAiSubstrates()
{
    try { return AiFitting.AvailableSubstrates; } catch { return Array.Empty<string>(); }
}

static void OpenBrowser(string url)
{
    try
    {
        if (OperatingSystem.IsMacOS()) Process.Start("open", url);
        else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
    catch { /* open it by hand */ }
}

// =======================================================================================================================

/// <summary>The page's "Powered by Film Sense" badge as the SDK sees it.</summary>
sealed class PageBadge : IAttributionBadge
{
    public static readonly PageBadge Instance = new();
    public volatile bool Visible;
    public bool IsShowing => Visible;
}

sealed class Session
{
    public bool Started;
    public Measurement? Data;
    public FilmModel? Model;
    public FitResult? LastFit;
    public double LastFitSeconds;
    public AiSummary? LastAi;
    public int Digits = 3;
}

// the AI fit's result as the page shows it, with its two notes: the data looks like a film on a metal substrate; another
// substrate the data can't rule out (the page asks, and the AI fit runs again on it)
record AiSummary(string Structure, string Thickness, double Rmse, double Seconds, string Substrate, bool MetalSubstrateSuspected,
    string? OtherPossibleSubstrate);
record PathSpec(string Path);
record NewSpec(string? Substrate, string? Prebuilt);
record NumberSpec(int Number);
record RenameSpec(int Number, string Name);
record GradeSpec(int Number, double? Percent);
record MaterialSwap(int Number, LayerSpec Material);
record RoughSpec(bool On, double? Thickness);
record ParamSpec(string Key, double? Value, bool? Fit);
record OptionSpec(string Name, bool On);
record DigitsSpec(int Digits);
record FitSpec(int? Iterations);
record AiSpec(string Substrate);
record LayerSpec(string Kind, string? Library, string? Library2, double? A, double? B, double? C, double? KAmp,
    double? N633, double? NSlope, double? K633, double? Einf, double? Amp, double? En, double? Br, double? Eg, double? Ep,
    double? Percent, double Thickness, bool Fit, int? Position, string? Name, bool Backside);
