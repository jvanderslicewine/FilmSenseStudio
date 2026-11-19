// FilmSense SDK example 3: Quick fit.
//   • build a model in code, layer by layer
//   • fit it and print the values, error bars and the fit statistics (covariance and correlation matrices)
//   • save a project FS Studio opens, and the model as FS Studio's picture
//   dotnet run                     (uses the sample, data/SiNx on Si.fs)
//   dotnet run -- my-sample.fs
using FilmSense.Sdk;

// files this program writes go to an "output" folder next to it
string output = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "output")).FullName;
var data = Measurement.Open(args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "data", "SiNx on Si.fs"));

// 1. The model: silicon, its native oxide (fixed), a Cauchy film (thickness, A and B fitted).
//    For an unknown or thick film, start from the AI fit instead: var model = AiFitting.Run(data).Model;
var model = FilmModel.Create("Si");
model.AddLayer(Material.Library("SiO2 (Native - Herzinger)"), 1.5, fitThickness: false);
model.AddLayer(Material.Cauchy(a: 1.9, b: 0.01), thicknessNm: 100).Name = "SiNx";
Console.WriteLine(model.Describe());

// 2. Fit.
var fit = Fitting.Fit(model, data);
Console.WriteLine($"RMSE {fit.RmseBefore:0.000} -> {fit.Rmse:0.000}  ({fit.Iterations} iterations, {fit.StopReason})");
foreach (var p in fit.Parameters)
    Console.WriteLine($"  {p.Key,-18} {p.Value,12:G6} ± {p.Error:G3} {p.Unit}{(p.AtLimit ? "  (at its limit)" : "")}");

// 3. The statistics. Covariance and Correlation are m x m arrays; rows and columns follow fit.Parameters.
Console.WriteLine($"{fit.Points} points, {fit.DegreesOfFreedom} degrees of freedom, reduced χ² {fit.ReducedChiSquare:0.0}");
Print("Covariance", fit.Covariance, "E3");
Print("Correlation", fit.Correlation, "0.000");
foreach (var (a, b, rho) in fit.StronglyCorrelated(0.9))
    Console.WriteLine($"  {a} and {b} are strongly correlated (ρ = {rho:0.00}): the data hardly tells them apart.");

// 4. Save: a project (the data, the model and this fit) and the model's picture.
var project = FilmProject.Create(data, model);
project.LastFit = fit;
project.Save(Path.Combine(output, "quickfit.proj"));
model.SaveDiagram(Path.Combine(output, "quickfit.svg"));
Console.WriteLine($"Saved quickfit.proj (FS Studio opens it) and quickfit.svg in {output}");

void Print(string title, double[,]? m, string format)
{
    if (m == null) return;
    Console.WriteLine(title + ":");
    Console.WriteLine("  " + new string(' ', 18) + string.Concat(fit.Parameters.Select(p => $"{p.Key,14}")));
    for (int i = 0; i < m.GetLength(0); i++)
        Console.WriteLine($"  {fit.Parameters[i].Key,-18}" + string.Concat(Enumerable.Range(0, m.GetLength(1)).Select(j => $"{m[i, j].ToString(format),14}")));
}
