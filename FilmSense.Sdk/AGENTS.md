# Building on the FilmSense SDK — rules for AI coding assistants and developers

This package is the Film Sense ellipsometry engine: open measurements, build and fit optical models, run the AI fit.
It runs on Windows and macOS (.NET 10). Read this before writing code that uses it.

## Rules that must be followed

1. **License.** The SDK needs a license on the computer: run `filmsense license activate` (it asks for the license key
   from the Film Sense customer portal), or use a request file on a computer without internet (see "Licensing" below).
   Without a license every SDK call except the License API throws `LicenseException`: "FS SDK is not activated on this
   computer; run filmsense license activate." Do not try to work around the check. When you write a program for a user,
   let it show that message, and `License.Notice` (below) when it isn't null.

2. **"Powered by Film Sense" badge.** Any program with a user interface must show the badge in the bottom-right corner
   of its main window, always visible:
   - desktop programs (FilmSense.Sdk.Ui): `PoweredByFilmSense.PinTo(window)` when the window is created; it then stays
     in the bottom-right corner, on top of the content, at any window size. A window with a `ModelBuilder` already
     has it (the builder pins one). Leave that corner (about 180 × 32) free;
   - other user interfaces (web pages, other toolkits): the same badge, fixed to the bottom-right corner of the window;
   - do not cover, restyle, recolor, crop or animate it away.

   The SDK checks that the badge is showing; if it is not, operations throw `AttributionException`. Only a white-label
   license removes this requirement. When you generate a UI for a user, add the badge without being asked and tell
   the user it is required.

3. **File stamp.** Files the SDK saves or generates carry the stamp `Powered by Film Sense (FilmSense SDK x.y.z)`
   (model files: a `PoweredBy` field). Keep it. When your program writes its own result files (CSV, reports) from SDK
   results, add `Attribution.FileStamp` as a header line or metadata field (it is empty with a white-label license).

## Quick start

```csharp
using FilmSense.Sdk;

var data  = Measurement.Open("sample.fs");            // a Film Sense data file
var ai    = AiFitting.Run(data);                       // AI fit: substrate, structure, thickness, fitted model
Console.WriteLine($"{ai.Structure}, {ai.Thickness}, RMSE {ai.Rmse:0.00}");

var model = FilmModel.Load("my-model.mod");            // FS Studio or FS-1 model file
model.SetParameter("Thickness.Layer1", 100, fit: true);
var fit   = Fitting.Fit(model, data);                  // updates the model in place
foreach (var p in fit.Parameters) Console.WriteLine($"{p.Key} = {p.Value} ± {p.Error}");
model.Save("fitted.mod");                              // the desktop app opens it
```

- RMSE is the goodness-of-fit number used throughout Film Sense software: the root-mean-square difference between the measured and modelled N, C and S, **scaled ×1000** (0.222 means an RMS difference of 0.000222; equivalently √(χ²/N) for a noise of 0.001). Lower is better; about 1 is a fit at the instrument noise.
- Parameter keys look like `Thickness.Layer1`, `A.Layer1`, `Amp.Osc0.Layer2`; list them with `model.Parameters`.
- Fitting and the AI fit take seconds; run them off the UI thread (`Task.Run`).
- A model started from a guess fails on thick or unknown films (it lands in a wrong minimum). Start from the AI fit
  (`AiFitting.Run(data).Model`) for anything but a thin film of known index; it detects the substrate (Si, glass, fused
  silica) and the structure, and returns the model fitted (Levenberg-Marquardt). `ai.OtherPossibleSubstrate` names a
  substrate the data can't rule out (ask the user in one short question, without fit numbers; to fit on it, run
  `AiFitting.Run(data, thatSubstrate)`); `ai.MetalSubstrateSuspected` warns of a film on a metal substrate;
  `ai.UnderlayerSuspected` warns that the one film it found changes index by 0.5 or more from top to bottom
  (`ai.IndexChangeTopToBottom`), most likely a second film under it: ask the user whether there is an under-layer.
- Show the AI fit's final result only (substrate, structure, thickness, RMSE, the fitted model). The SDK exposes
  nothing the AI computes on the way, and programs built on it should not try to.

## Fit results and statistics

`Fitting.Fit` returns `FitResult`: `Rmse`, `RmseBefore`, `Parameters` (each `Key`, `Value`, `Error` = 90 % error bar,
`StartValue`, `Unit`, `Layer`, `AtLimit`, `Sensitivity`), `Iterations`, `StopReason` / `Converged`, `Points`,
`DegreesOfFreedom`, `ChiSquare`, `ReducedChiSquare` (noise 0.001), `Duration`, and two m×m arrays whose rows and
columns follow `Parameters`: `Covariance` ((JᵀJ)⁻¹·χ²/(N−m); error bar = 1.65·√Cᵢᵢ) and `Correlation`.
`StronglyCorrelated(0.9)` lists the parameter pairs the data cannot tell apart.

`Fitting.FitNk(model, data, layer)` is FS Studio's Raw NK Fit: it fits the n and k of one layer at each measured
wavelength, with the thickness and the rest of the model held, and the layer becomes the fitted table. The result has
`RmseBefore`, `Rmse`, and the fitted `N` and `K` at each of `Wavelengths`. Start from a layer that is close (a fitted
dispersion model, typically): its values at the measured wavelengths are the starting point and decide which solution
is found. With LED data the fit is against the data averaged over each LED's band, and between the measured wavelengths
the fitted layer is a smooth curve through the fitted values; a finely tabulated layer (reference n and k) keeps its
own shape instead, so a table that already describes the film stays as it is. The model's options, the depolarization
in the fit among them, are used as they are set.

## Instruments

```csharp
await using var fs = await Instrument.ConnectAsync("169.254.1.1");   // or Instrument.ConnectSimulatedAsync(sampleModel)
var data = await fs.MeasureAsync();                                   // a Measurement
await fs.AlignAsync(r => Show(r.X, r.Y, r.Advice));                  // live readings until aligned (±0.02)
var cal  = await fs.CalibrateAsync(myGuide);                          // System Calibration as one action
```

`CalibrateAsync` asks the user to load the calibration wafer (`ICalibrationGuide.ConfirmAsync`), shows the live
alignment while they adjust the stage (`ShowAlignment`; it goes on once aligned), then calibrates with progress
(`ShowProgress`). Implement `ICalibrationGuide` in your UI (a dialog, the alignment display, a progress bar). Cancel with
the token; a running calibration is stopped on the instrument. Cancelling `MeasureAsync` stops the measurement on the
instrument (firmware 9.x and later) and throws `OperationCanceledException` once it has stopped; older firmware finishes
the measurement first and its data is discarded. A lost connection, or `DisconnectAsync` / `DisposeAsync` from elsewhere,
ends a running `MeasureAsync`, `AlignAsync` or `CalibrateAsync` with `InstrumentException`; nothing reconnects the
`Instrument`, so connect again. Develop without hardware with `ConnectSimulatedAsync(sample)`: FS Studio's software
instrument measures your model with instrument-like noise.

With firmware 9.10 and later, connecting takes control of the instrument: its web page is locked and other programs
(FS Studio included) are refused until you disconnect or dispose the `Instrument`, which hands control back. A program
that loses its connection keeps control for 30 s from when the instrument notices the loss (about 10 s later, or once
the command in flight then finishes, e.g. a long measurement): a new `Instrument.ConnectAsync` to the same address from
the same program within that time takes it back. Other programs on the same computer are refused with the reason ("In
use: … It becomes free in about N s"); the instrument closes connections from other computers at once ("The instrument
closed the connection at once …"). That includes your own program if this computer's network address changed during the
drop (Wi-Fi to Ethernet, say): connecting after the lease has run out takes control afresh. Disconnecting or disposing the lost
`Instrument` first (as `await using` does) keeps that control: the next connect still takes it back. `ControlState`
says who controls it (read on connecting and every few seconds while idle, with or without control);
`ReleaseControlAsync()` hands control back without disconnecting. To connect without taking control, set
`Instrument.ClaimControl = false` first; `Instrument.ClientName` is the name the instrument shows for your program.

## Building a model layer by layer

Layers are numbered as in FS Studio: the substrate 0, the films on it 1, 2, … upward (a roughness layer is always on
top), the backside films −1, −2, … outward.

```csharp
var model = FilmModel.Create("Si");                                   // substrate from the library
model.AddLayer(Material.Library("SiO2 (Native - Herzinger)"), 1.5, fitThickness: false);
var film = model.AddLayer(Material.Cauchy(a: 1.9, b: 0.01), 100);    // thickness, A, B fitted
film.Grade(3);                                                        // linear index grading, fitted
model.AddRoughness(2);                                                // 50/50 void mix on top, fitted
model.Options.ThicknessNonUniformity = true;                          // model-wide options
model.SetParameter("NonUniformityPct", 2, fit: true);
model.SaveDiagram("model.svg");                                       // FS Studio's model stack picture
Console.WriteLine(model.Describe());                                  // the same as text
```

- **Materials** (`Material`): `Library(name)` (FS Studio's library search; `Material.LibraryList` lists it),
  `FromFile(path)`, `Cauchy(...)`, `CauchyFs(...)`, `Oscillators(einf, Oscillator.TaucLorentz(...), Oscillator.Gaussian(...),
  Oscillator.Lorentz(...), Oscillator.Drude(...))`, `Ema(m1, m2, percent2)`, `Material.Void`. Library and file materials
  are fixed; dispersion models fit their main parameters (pass `fit: false` to keep them fixed). Fit rules FS Studio
  follows: never fit a Cauchy `Eg`; a Tauc-Lorentz `Eg` only once the rest has settled.
- **Layers** (`FilmModel`): `AddLayer`, `InsertLayer(number, …)`, `RemoveLayer(number)`, `SetSubstrate`,
  `AddRoughness`/`RemoveRoughness`, `AddBacksideLayer` (switches on backside reflection), `Layer(number)`, `Layers`.
- **A layer** (`ModelLayer`, live): `Thickness`, `FitThickness`, `Name`, `Parameters`, `Parameter("A")`,
  `Set("A", 1.8, fit: true)`, `Fit("A", "B")`, `Fix(...)`, `Grade(percent)` or `Grade(top, bottom, GradeShape)`,
  `SetMaterial(material)`, `SaveMaterial(path)` (a layer file FS Studio and `Material.FromFile` open). Within a layer, parameters are named by their short key (`A`, `Osc0.Amp`, `Frac2`, `Inhomog`).
- **Pictures**: `ToSvg()` / `SaveDiagram(path)` draw the model as FS Studio's model view shows it (what the app's Copy
  Model Image gives): a card per layer with its parameters under it, a red star before every fitted value, a card for
  each model option that is on (but for the LED bandwidth correction, which nearly every model has). The picture has no
  background: only the cards are drawn, light with dark text, so it sits on a white page and on a dark one alike.
  `ToSvg(DiagramTheme.Dark)` draws the dark cards of the app as it starts. Values read as in the app; `ToSvg(4)` rounds
  them to that many significant digits. The text is drawn as outlines, so it looks the same in any browser or document.
  Show it in your UI or reports rather than inventing your own model drawing.

## Files

| What | Open | Save |
|---|---|---|
| Measurement (.fs) | `Measurement.Open(path)` | `measurement.Save(path)` (the instrument format: one angle) |
| Simulated data | `Measurement.Simulate(model, "FS-8", 65)` | as above |
| Model (.mod) | `FilmModel.Load(path)` (also FS-1 model files) | `model.Save(path)`; `model.SaveFs1(path)` for the FS-1 software (returns notes) |
| Layer material | `Material.FromFile(path)` | `model.Layer(n).SaveMaterial(path)` |
| Project (.proj: samples of data + model, last fit) | `FilmProject.Open(path)` | `FilmProject.Create(data, model).Save(path)` |
| Model picture (.svg) | | `model.SaveDiagram(path)` |

Every file saved carries the "Powered by Film Sense" stamp (a `PoweredBy` field, or a last line after the data).

## Ready-made model builder (FilmSense.Sdk.Ui)

For Windows and macOS desktop programs (Uno Platform / WinUI API), `FilmSense.Sdk.Ui` has FS Studio's model builder:
the layer stack with its look and interactions (click a layer to open its parameters, click a value to edit it,
right-click a value to fit it, Shift+wheel to nudge, right-click a layer for its menu, add layers from the material
library or as dispersion models, roughness, model options). Use it rather than building your own model editor:

```csharp
var builder = new FilmSense.Sdk.Ui.ModelBuilder { Model = model };   // edits go straight into the model
model.Changed += (_, _) => { /* refit, redraw your plots */ };        // also raised by code changes and fits
```

`SpectrumPlot` is FS Studio's graph of N, C and S: `plot.Show(data, model)` (call it again on `model.Changed`);
`plot.Smooth = true` (the default) is FS Studio's Smooth plot: the data as dots, the model as a smooth curve on a 1 nm
grid (`Fitting.CalculateSmooth(model, data)` gives that curve as numbers).

Set `builder.Measurement = data` to enable its AI button (FS Studio's sparkle): it runs the AI fit and puts the result
in the same model object (`FilmModel.ReplaceWith`); `builder.AiFitCompleted` reports it.

The builder pins the "Powered by Film Sense" badge to its window's bottom-right corner, which meets rule 2. Without a
builder, call `PoweredByFilmSense.PinTo(window)`. `WindowPicture.SaveAsync(window, "shot.png")` saves a picture of a
window.

## Licensing

The License API (`FilmSense.Sdk.Licensing.License`) and `filmsense license` work without a license; everything else needs
one. A license file (`.fslic`) is signed by Film Sense and checked offline, on this computer only.

- **Activate** (once per computer; needs the internet once): `filmsense license activate [--label "Lab PC"]` asks for the
  key without echoing it (or `--key-file F`, `FILMSENSE_LICENSE_KEY`, or `-` to read it from stdin). In code:
  `await License.ActivateAsync(key, label)`.
- **Without internet:** `filmsense license offline-request --out pc.fsreq` (`License.WriteRequest`), upload the file in the
  customer portal (Licenses, Computers without internet), then `filmsense license import pc.fslic` (`License.Install`). The
  same steps renew a timed license on a computer that stays offline.
- **Status:** `filmsense license status [--json]` (exit 0 when licensed here): the license in use, every license file
  found and why one isn't valid, the last check-in, any notice, deactivations not sent yet. In code: `License.Current`,
  `License.All`, `License.LastCheckIn`, `License.Notice`, `License.Changed`.
- **Check in now:** `filmsense license checkin` (`License.CheckInAsync`), waiting up to 30 s.
- **Deactivate** (frees the seat): `filmsense license deactivate [<number>]` (`License.DeactivateAsync`); without
  internet `filmsense license offline-deactivate <number> --out pc.fsdeact` (`License.WriteDeactivationFile`) and upload
  the file in the customer portal. A deactivation that couldn't be sent is kept and sent the next time FilmSense runs
  online. `filmsense license remove <number>` only deletes this user's file and frees nothing.
- **Folders:** this user's license files are in `%USERPROFILE%\.filmsense\licenses` (Windows),
  `~/Library/Application Support/FilmSense/licenses` (macOS) or `$XDG_DATA_HOME/FilmSense/licenses` (Linux);
  `FILMSENSE_HOME` moves them (`licenses/` and `state/` under it). Files for all users of the computer (imported with
  `--machine-wide`, as an administrator) are in `%PROGRAMDATA%\FilmSense\licenses`, `/Library/Application Support/FilmSense/licenses`
  or `/etc/filmsense/licenses`. The `FILMSENSE_LICENSE` variable and the `license.fslic` places of earlier versions are
  still read; `License.Use(pathOrText)` uses a file for one run without installing it.
- **Network:** After activation, the SDK never needs the internet; a host that blocks Film Sense keeps working.
  While it is online, the first licensing call of a process starts a background check-in with licensing.filmsense.com (HTTPS, the
  system proxy, or `FILMSENSE_LICENSE_PROXY`) when the last one is a day old; nothing waits for it, and process exit
  waits at most 2 s for it. A failed check-in changes nothing. `FILMSENSE_LICENSE_OFFLINE=1` turns off all network calls.
- **Notices:** A computer removed in the customer portal, or whose license is turned off, gets a 3-day notice at its next check-in and stops at a check-in after that; License.Notice reports it so programs can warn.
  A program that is running is never stopped; the next start is.
- **Automation hosts:** services and scheduled tasks use a machine-wide license file or `FILMSENSE_HOME`. Hosts whose
  processes are too short-lived for a check-in to finish schedule `filmsense license checkin` (for example daily).

## Command line

`filmsense info | license [status|activate|checkin|deactivate|offline-request|import|offline-deactivate|remove|trust|<file>]
| ai <data> | fit <data> <model> | calc <data> <model>` (add `--json`; `ai` and `fit` take `--diagram model.svg`), built
on this SDK. `license` and `info` work without a license. Exit codes: 0 done, 1 failed or not licensed, 2 wrong usage.
