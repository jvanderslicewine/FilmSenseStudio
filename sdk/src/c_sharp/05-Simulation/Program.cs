// FilmSense SDK example 5: Simulation.
//   • simulate an FS-8 measurement from a model (with instrument-like noise) and save it as a .fs file
//   • see how strongly the data responds to a parameter, and whether a fit can recover the model
//   • make a series of data files (for example to test your own software)
//   dotnet run
using FilmSense.Sdk;

// files this program writes go to an "output" folder next to it
string output = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "output")).FullName;

// 1. A model: a 50 nm absorbing film (one Tauc-Lorentz oscillator) on silicon.
var model = FilmModel.Create("Si");
model.AddLayer(Material.Library("SiO2 (Native - Herzinger)"), 1.5, fitThickness: false);
model.AddLayer(Material.Oscillators(1.5, Oscillator.TaucLorentz(amp: 60, en: 4.5, br: 1.8, eg: 2.2)), 50).Name = "a-SiC";
Console.WriteLine(model.Describe());

// 2. An FS-8 measurement at 65°, with noise like the instrument's, saved for FS Studio.
var data = Measurement.Simulate(model, "FS-8", 65).WithNoise(0.001, seed: 1);
data.Save(Path.Combine(output, "simulated.fs"));
Console.WriteLine($"Saved simulated.fs: RMSE of the true model on it {Fitting.Rmse(model, data):0.00} (the noise)");

// 3. How strongly does the data see the thickness? The RMSE of the true model with the thickness off by a little.
Console.WriteLine("Thickness off by:");
foreach (double dd in new[] { 0.1, 0.3, 1, 3 })
{
    var off = model.Clone();
    off.Layer(2).Thickness += dd;
    Console.WriteLine($"  {dd,4} nm -> RMSE {Fitting.Rmse(off, data),6:0.00}");
}

// 4. Can a fit recover the model from a wrong start? Compare with the truth (the error bars say how well).
var start = model.Clone();
start.Layer(2).Thickness = 60;
start.Layer(2).Set("Osc0.Amp", 40);
var fit = Fitting.Fit(start, data);
Console.WriteLine($"Fit from a wrong start: RMSE {fit.Rmse:0.00}, {fit.StopReason}");
foreach (var p in fit.Parameters)
    Console.WriteLine($"  {p.Key,-16} truth {model.Parameter(p.Key).Value,8:G5}   fitted {p.Value,9:G5} ± {p.Error:G2}");
foreach (var (a, b, rho) in fit.StronglyCorrelated(0.95))
    Console.WriteLine($"  {a} and {b} trade against each other (ρ = {rho:0.00})");

// 5. A thickness series, one file each.
foreach (double d in new[] { 20.0, 50, 100, 200 })
{
    var m = model.Clone();
    m.Layer(2).Thickness = d;
    Measurement.Simulate(m, "FS-8", 65).WithNoise(0.001).Save(Path.Combine(output, $"film_{d:0}nm.fs"));
}
Console.WriteLine($"Saved simulated.fs and film_20nm.fs … film_200nm.fs in {output}");
