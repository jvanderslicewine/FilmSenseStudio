using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using FilmSense.Cli;
using FilmSense.Sdk;
using Newtonsoft.Json;

// filmsense <command> ...    (add --json for machine-readable output)
//   info                              versions, platform, installed AI models
//   ai <data> [--substrate auto|si|glass|sio2] [--save model.mod]
//                                     AI fit of one measurement
//   fit <data> <model> [--iter 100] [--save model.mod]
//                                     fit a saved model to a measurement
//   calc <data> <model>               model N, C, S and RMSE (no fitting)
//   license [status|activate|checkin|deactivate|offline-request|import|offline-deactivate|remove|trust|<file>]
//                                     this computer's license (licensing spec §8.10; see LicenseCommand.cs)
// "license" and "info" work without a license; every other command needs one (FS SDK is not activated on this computer;
// run filmsense license activate.). Every start also sends pending deactivations in the background and checks in when a
// check is due (at most daily); process exit waits at most 2 s for it.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var argv = args.ToList();
bool json = argv.Remove("--json");
// takes "name value" out of the arguments (read every option before the positional arguments); a name without a value
// is a mistake, not "not given"
string? Option(string name)
{
    int i = argv.IndexOf(name);
    if (i < 0) return null;
    if (i + 1 >= argv.Count || argv[i + 1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"missing value for {name}");
    string v = argv[i + 1];
    argv.RemoveRange(i, 2);
    return v;
}

try
{
    string command = argv.Count > 0 ? argv[0] : "help";
    bool known = command is "license" or "info" or "ai" or "fit" or "calc";
    // every start sends pending deactivations and checks in when due, in the background (not the license subcommands
    // that send themselves or make no network call)
    if (known && (command != "license" || LicenseCommand.StartsBackground(argv.Skip(1).ToList()))) LicenseCommand.StartBackground();
    // "license" and "info" work without a license; the other commands refuse with the not-activated sentence
    if (known && command is not ("license" or "info") && !LicenseCommand.Licensed)
    {
        Console.Error.WriteLine("error: " + LicenseCommand.NotActivated);
        return 1;
    }
    switch (command)
    {
        case "license":
            return LicenseCommand.Run(argv.Skip(1).ToList(), json, CliConsole.System);

        case "info":
            Output(new
            {
                sdk = FilmSenseSdk.ApiVersion.ToString(),
                engine = FilmSenseSdk.EngineVersion,
                runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                arch = RuntimeInformation.ProcessArchitecture.ToString(),
                cores = Environment.ProcessorCount,
                resources = FilmSenseSdk.ResourceFolder,
                // the installed AI models need a license (null without one); info itself works without
                aiSubstrates = LicenseCommand.Licensed ? AiFitting.AvailableSubstrates : null,
            });
            return 0;

        case "ai":
        {
            string substrate = Option("--substrate") ?? "auto";
            string? save = Option("--save");
            string? svg = Option("--diagram");
            var data = Measurement.Open(Arg(1, "data file"));
            var sw = Stopwatch.StartNew();
            var r = AiFitting.Run(data, substrate);
            sw.Stop();
            if (save != null) r.Model.Save(save);
            if (svg != null) r.Model.SaveDiagram(svg);
            Output(new
            {
                file = Path.GetFileName(data.FilePath),
                r.Substrate, r.Structure, r.Thickness,
                rmse = r.Rmse,
                seconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                layers = r.Model.Layers.Select(l => new { l.Number, l.Name, l.Kind, l.MaterialKind, thickness = l.IsSubstrate ? (double?)null : l.Thickness, l.FitThickness }),
                parameters = r.Model.Parameters.Where(p => p.Fit),
                r.MetalSubstrateSuspected,
                r.UnderlayerSuspected,
                indexChangeTopToBottom = Math.Round(r.IndexChangeTopToBottom, 3),
                r.OtherPossibleSubstrate,
            });
            return 0;
        }

        case "fit":
        {
            int iter = int.Parse(Option("--iter") ?? "100", CultureInfo.InvariantCulture);
            string? save = Option("--save");
            string? svg = Option("--diagram");
            var data = Measurement.Open(Arg(1, "data file"));
            var model = FilmModel.Load(Arg(2, "model file"));
            double before = Fitting.Rmse(model, data);
            var sw = Stopwatch.StartNew();
            var r = Fitting.Fit(model, data, iter);
            sw.Stop();
            if (save != null) model.Save(save);
            if (svg != null) model.SaveDiagram(svg);
            Output(new
            {
                file = Path.GetFileName(data.FilePath),
                rmseBefore = before,
                rmse = r.Rmse,
                seconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                r.Iterations, r.StopReason, r.Points, r.DegreesOfFreedom, r.ChiSquare, r.ReducedChiSquare,
                parameters = r.Parameters.Select(p => new { p.Key, p.Value, p.Error, p.StartValue, p.Unit, p.Layer, p.AtLimit, p.Sensitivity }),
                // m x m, rows and columns in the order of "parameters"
                covariance = Rows(r.Covariance),
                correlation = Rows(r.Correlation),
            });
            return 0;
        }

        case "calc":
        {
            var data = Measurement.Open(Arg(1, "data file"));
            var model = FilmModel.Load(Arg(2, "model file"));
            var (n, c, s) = Fitting.Calculate(model, data);
            Output(new
            {
                file = Path.GetFileName(data.FilePath),
                wavelengths = data.Wavelengths,
                N = n, C = c, S = s,
                rmse = Fitting.Rmse(model, data),
            });
            return 0;
        }

        default:
            Console.WriteLine("filmsense info | license [status|activate|checkin|deactivate|offline-request|import|offline-deactivate|remove|trust|<file>] | ai <data> [--substrate auto|si|glass|sio2] [--save m.mod] [--diagram m.svg] | fit <data> <model> [--iter N] [--save m.mod] [--diagram m.svg] | calc <data> <model>   (--json for JSON)");
            return command == "help" ? 0 : 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("error: " + ex.Message);
    return 1;
}

static double[][]? Rows(double[,]? m) =>
    m == null ? null : Enumerable.Range(0, m.GetLength(0)).Select(i => Enumerable.Range(0, m.GetLength(1)).Select(j => m[i, j]).ToArray()).ToArray();

string Arg(int i, string what) => argv.Count > i ? argv[i] : throw new ArgumentException($"missing {what}");

void Output(object result)
{
    if (json)
    {
        // generated output carries the "Powered by Film Sense" stamp (as every file the SDK writes does)
        var jo = Newtonsoft.Json.Linq.JObject.FromObject(result, JsonSerializer.Create(new JsonSerializerSettings
        {
            FloatFormatHandling = FloatFormatHandling.String,
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
        }));
        if (FilmSense.Sdk.Licensing.Attribution.FileStamp is { Length: > 0 } stamp) jo["poweredBy"] = stamp;
        Console.WriteLine(jo.ToString(Formatting.Indented));
        return;
    }
    foreach (var p in result.GetType().GetProperties())
    {
        var v = p.GetValue(result);
        switch (v)
        {
            case string s: Console.WriteLine($"{p.Name,-14} {s}"); break;
            case System.Collections.IEnumerable list:
                Console.WriteLine($"{p.Name}:");
                foreach (var item in list) Console.WriteLine($"   {Format(item)}");
                break;
            default: Console.WriteLine($"{p.Name,-14} {Format(v)}"); break;
        }
    }
}

static string Format(object? v) => v switch
{
    null => "",
    double d => d.ToString("G10", CultureInfo.InvariantCulture),
    string s => s,
    System.Collections.IEnumerable row => string.Join("  ", row.Cast<object?>().Select(Format)),   // a matrix row
    _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
};
