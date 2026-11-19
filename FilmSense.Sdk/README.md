# FilmSense SDK

The Film Sense ellipsometry engine for your own software — the same engine FS Studio runs on. Open a measurement,
build or load an optical model, fit it, or let the AI fit find the layer structure. Windows and macOS, .NET 10.

## Get started

1. **License.** The SDK needs a license on the computer. Run `filmsense license activate` once and enter the license
   key from the Film Sense customer portal (this needs the internet once). On a computer without internet, use a request
   file: `filmsense license offline-request --out pc.fsreq`, upload it in the customer portal (Licenses, Computers without
   internet), then `filmsense license import <the license file>`.
   After activation, the SDK never needs the internet; a host that blocks Film Sense keeps working.
2. **Add the package** to a .NET 10 project. Once per computer, add the SDK's package folder as a source:
   `dotnet nuget add source "<SDK folder>/bin/dotnet" -n FilmSenseSDK`. Then:

   ```
   dotnet add package FilmSense.Sdk
   ```
3. **Use it:**

   ```csharp
   using FilmSense.Sdk;

   var data = Measurement.Open("sample.fs");
   var ai   = AiFitting.Run(data, substrate: "si");
   Console.WriteLine($"{ai.Structure}, {ai.Thickness}, RMSE {ai.Rmse:0.00}");
   ```

**RMSE** is the goodness-of-fit number used throughout Film Sense software: the root-mean-square difference between
the measured and modelled N, C and S, **scaled ×1000** (0.222 means an RMS difference of 0.000222). Lower is better.

**Build a model layer by layer** and see it as FS Studio draws it:

```csharp
var model = FilmModel.Create("Si");
model.AddLayer(Material.Library("SiO2 (Native - Herzinger)"), 1.5, fitThickness: false);
model.AddLayer(Material.Cauchy(a: 1.9, b: 0.01), 100);
model.AddRoughness(2);
var fit = Fitting.Fit(model, data);
model.SaveDiagram("model.svg");      // FS Studio's model stack picture
```

The SDK's `src/c_sharp` folder has complete programs: an analysis window, a quick fit, a batch AI fit to CSV, a
simulation and a browser playground.

## Without .NET

The native library (`bin/<platform>/filmsense.dll`, declared in `include/filmsense.h`) has the same functions for C,
C++ and Python, with examples in `src/cpp` and `src/python`; every function is in `docs/reference.html`. The
command-line tool does the main ones from any language: `filmsense ai sample.fs --json`.

## License

Without a license on the computer, every SDK call except the License API (`FilmSense.Sdk.Licensing.License`) throws
`LicenseException`: "FS SDK is not activated on this computer; run filmsense license activate." `filmsense license status`
shows the computer's license and why a license file isn't valid. While it is online, the SDK checks in with Film Sense at
most once a day, in the background (nothing waits for it).

- A computer removed in the customer portal, or whose license is turned off, gets a 3-day notice at its next check-in and stops at a check-in after that; License.Notice reports it so programs can warn.
- `FILMSENSE_LICENSE_OFFLINE=1` turns off all network calls.
- Services and scheduled tasks use a machine-wide license file or `FILMSENSE_HOME` (an administrator imports the file for
  all users: `filmsense license import <file> --machine-wide`); hosts whose processes are short-lived schedule
  `filmsense license checkin` (daily).

`AGENTS.md` has the commands, the folders and the network details.

## Rules

Every program built on the SDK needs a license on the computer, credits Film Sense with the **"Powered by Film Sense"**
badge in its window (programs with a user interface), and keeps the stamp in the files it saves. See `AGENTS.md` — AI
coding assistants read it automatically.
