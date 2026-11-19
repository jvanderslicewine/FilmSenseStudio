# FilmSense SDK examples

Each folder is a small, complete program built around one class (or one file) that shows a few features. They need
the .NET 10 SDK (https://dotnet.microsoft.com/download) and your FilmSense SDK license (`filmsense license` shows
whether one is found).

| Example | Kind | What it shows | Run (from its folder) |
|---|---|---|---|
| `01-Analysis` | desktop (Windows, macOS) | FS Studio's model builder with its AI button; FS Studio's graph with the Smooth plot; open data, model and project files; Fit with the statistics (values ± error bars, iterations, χ², the correlation matrix); save the model, project, data or an FS-1 model | `dotnet run -f net10.0-desktop` or `Start Analysis.cmd` |
| `02-Measurement` | desktop (Windows, macOS) | Connect to an instrument (or the simulated one); live alignment; Calibrate as one action with its prompts; Measure, analysed at once with the AI fit; save the data | `dotnet run -f net10.0-desktop` or `Start Measurement.cmd` |
| `03-QuickFit` | console | Build a model in code, fit, print the values and the covariance / correlation matrices, save a project and the model picture | `dotnet run` |
| `04-AiBatchToCsv` | console | AI fit every measurement in a folder (the substrate is detected) and write a CSV | `dotnet run -- ../data` |
| `05-Simulation` | console | Simulate data from a model (with noise), see what the data can determine, write a series of `.fs` files | `dotnet run` |
| `06-Playground` | local web app | Try the SDK by hand in a browser: build a model, fit, AI fit, download | `dotnet run` or `Start Playground.cmd` |

In the desktop examples the class to read is `AnalysisPage.cs` / `MeasurementPage.cs`; `Program.cs` only starts the
program and `TestHooks.cs` lets Film Sense test it automatically.

`../data/` has a sample measurement (SiNx on Si). The `nuget.config` here points .NET at the SDK's `bin/dotnet` folder, so
`dotnet run` finds the FilmSense packages without any setup. The same examples in C++ and Python are in the sibling
folders; every command is in `../../docs/reference.html`.
