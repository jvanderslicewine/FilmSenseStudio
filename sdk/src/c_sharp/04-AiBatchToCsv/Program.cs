// FilmSense SDK example 4: AI fit every measurement in a folder and write the results to a CSV file.
//   dotnet run                      (the sample folder; the AI detects the substrate)
//   dotnet run -- D:\Wafers glass   (or name it: si, glass, sio2)
using System.Globalization;
using FilmSense.Sdk;
using FilmSense.Sdk.Licensing;

string folder = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "data");
string substrate = args.Length > 1 ? args[1] : AiFitting.AutoSubstrate;

var csv = new List<string>();
// Files made from SDK results keep the credit (empty with a white-label license).
if (Attribution.FileStamp is { Length: > 0 } stamp) csv.Add("# " + stamp);
// two notes: the data looks like a film on a metal substrate; another substrate the data can't rule out (ask)
csv.Add("file,substrate,structure,thickness,rmse,metal_substrate_suspected,other_possible_substrate");

foreach (var file in Directory.EnumerateFiles(folder).Where(f => f.EndsWith(".fs") || f.EndsWith(".txt")).Order())
{
    var data = Measurement.Open(file);
    var ai = AiFitting.Run(data, substrate);
    Console.WriteLine($"{Path.GetFileName(file)}: {ai.Structure}, {ai.Thickness} on {ai.Substrate}, RMSE {ai.Rmse:0.00}");
    csv.Add(string.Join(",", Quote(Path.GetFileName(file)), Quote(ai.Substrate), Quote(ai.Structure), Quote(ai.Thickness),
        ai.Rmse.ToString("0.000", CultureInfo.InvariantCulture), ai.MetalSubstrateSuspected ? "true" : "false",
        Quote(ai.OtherPossibleSubstrate ?? "")));
}

string output = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "output")).FullName;
File.WriteAllLines(Path.Combine(output, "results.csv"), csv);
Console.WriteLine($"Wrote results.csv in {output}");

static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
