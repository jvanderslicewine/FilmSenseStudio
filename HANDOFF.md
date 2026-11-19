# FilmSenseStudio — Session Handoff (AutoOsc + Sparse Pursuit + nk-Refine + KK B-Spline)

This document hands off a Cowork-mode working session to Claude Code in VS Code. Read it, then
continue. The app is a WPF/.NET (net8.0-windows) spectroscopic-ellipsometry tool for FilmSense
instruments (e.g. FS-8: 8-LED Psi/Delta, LED bandwidths handled in the forward model). It also fits
reflectance simultaneously with ellipsometry via the multi-sample optimizer.

**Critical constraint during the session:** the work was done in an environment that could NOT compile
WPF/.NET. All C# is therefore unverified by build. The numerical cores were validated in Python.
First task in VS Code: **build the solution and fix compile errors**, then test behavior.

> **Project layout since 2026-11-14:** the UI-free engine (Model, Optimization, Data, DataProcess, SystemModel, most
> of Analysis, the AI inference and instrument services) lives in the `FilmSense.Core` library (.NET 10, no Windows
> dependencies) with the same subfolders and namespaces. A path below such as `FilmSenseStudio/Model/...` is now
> `FilmSense.Core/Model/...`. The WinUI app (`FilmSenseStudio/`) references it and, at startup
> (`Services/WindowsHost.cs`), points the engine's settings store and local data folder at the packaged app's.

---

## What the user wants (overall)
Fit the imaginary dielectric function (eps2) with as few oscillators as possible, and more generally
get robust optical-constant extraction for difficult films (e.g. ~500 nm perovskite on Si, fit with
reflectance + FS-8 ellipsometry simultaneously). The user fits the transparent region with a Cauchy
first, then extracts toward the UV.

---

## Work completed this session (files I changed/created)

### 1. AutoOscillatorBuilder — minimal Gaussian-oscillator placement (WORKS per user)
File: `FilmSenseStudio/Optimization/AutoOscillatorBuilder.cs` (effectively a full rewrite; untracked in git)
- Feature-detection placement: smooth the eps2 residual, find the next bump (local max above a noise
  floor), bound it by flanking valleys, seed ONE oscillator at the bump center.
- Per-oscillator variable-projection Levenberg–Marquardt over (energy, broadening) with closed-form
  amplitude.
- Keep/drop gate = BIC ratio test (SSE must drop more than 3 params cost) + an absolute noise-floor
  (robust MAD of 2nd differences). Kills noise-chasing; auto-stops count.
- Within-feature asymmetry: add a 2nd/3rd oscillator only if BIC justifies (so a symmetric peak stays
  1, an asymmetric one becomes 2).
- **Joint multi-oscillator LM refine** at the end (re-optimizes all amp/en/br together) — this was the
  key to matching expert-quality fits. Then a final BIC prune.
- Placed oscillators now float Amp/Br/En (`AddOscillator`), not just Amp.
- Validated on `Organic_Si_91nm` data: with broadening 0.5 eV → 6 oscillators matching the user's
  manual 6-oscillator fit; the main 5.28/5.5 eV doublet is recovered almost exactly.
- **User confirmed this works** in the dispersion editor ("Auto Oscillator" button).

### 2. nk + AutoOsc refine pipeline (the user's preferred extraction path)
File: `FilmSenseStudio/Analysis/AnalysisSession.cs` → `ExtractGaussianNkRefineAsync` (menu:
"Extract optical constants → nk + AutoOsc refine…").
- Simplified to TWO trusted steps after several more-complex versions failed:
  1. existing point-by-point nk inversion, continuity-marched from the transparent region to the UV
     (`RunWholeSpectrumNkAsync(layerIndex, …, selMin=transparent, selMax=transparent)` — selection
     range = transparent window so it extrapolates outward);
  2. AutoOsc on that nk at the user interval (`OpticalConstantExtractor.BuildOscillatorFromDispersion`,
     which calls the improved `AutoOscillatorBuilder`).
- No 2nd nk pass and no en/br data refit — those were unstable.

### 3. Sparse Gaussian basis pursuit (EXISTS but the user reports it BLOWS UP — deprioritized)
Files: `ExtractSparsePursuitAsync`, `SetSparsePolishFitFlags`, `CountFittedDataPoints` in
`AnalysisSession.cs`; menu "Sparse pursuit (auto count)…"; enum `ExtractMethod.SparsePursuit`.
- Dense Gaussian basis (via the marching builder with `freezeBackground:true`) → BIC-stopped backward
  elimination (remove smallest-amplitude oscillator, refit, stop at BIC min) → final fit.
- Repeatedly "blew up" on the perovskite data. Root causes suspected: eps1/UV-pole floating, and
  fitting a dense overlapping basis. The user moved on from this; the nk+AutoOsc path replaced it.
- Lesson learned and applied everywhere: **do NOT float the eps1 background (Einf/UV pole) while
  adding many absorbers** — seed eps1 to the transparent region and freeze it.

### 4. KK B-spline material — NEW LAYER TYPE (newest work; NOT yet build-tested)
The user wants a Kramers-Kronig-consistent B-spline as a more robust parameterization. Spec the user
gave:
- Nodes represent **eps2**; **eps1 from KK** (toggle on/off; off → independent eps1 spline). KK ON by
  default.
- Use a real **basis-spline (B-spline)**, NOT an interpolating cubic — for the convex-hull property
  (eps2 ≥ 0 when node values ≥ 0) and C2 continuity. Nodes connected by polynomials.
- Node positions defined in **eV**, with a **node-spacing** definition.
- Anchor nodes a few spacings **outside the spectrum** on both sides (KK/band-edge support; the
  outside-spectrum node positions are essentially a guess — see B-spline ellipsometry literature).
- A transparent region where eps2 nodes are **fixed to zero**, with eps1 curvature coming from
  **EpsInf + a few non-zero nodes** near the band edge.
- It is a **conversion layer**: fit transparent with Cauchy → convert to B-spline → fit nodes from the
  transparent edge to the UV one at a time (first nodes come from the Cauchy).

Files created:
- `FilmSenseStudio/Model/Material/KramersKronig.cs` — Maclaurin KK transform (eps2→eps1). Validated
  vs analytic Lorentz KK pair to ~1e-5.
- `FilmSenseStudio/Model/Material/BSplineModel.cs` — `BSplineModel : IMaterialModel` + internal
  `BSplineBasis` (clamped cubic B-spline, de Boor span-finding + BasisFuns; validated vs naive
  Cox-de Boor to machine precision; non-negative basis, partition of unity, linear in node values).
  Has `CreateDefault(minEv,maxEv,spacingEv,kkConsistent)` and
  `SeedFromDispersion(source,minEv,maxEv,spacingEv,kkConsistent)`.
- `FilmSenseStudio/Model/Parameters/BSplineParameters.cs` — `NodeEnergies[]`, `NodeSpacingEv`,
  `Eps2Nodes` (List<Parameter>), `Eps1Nodes`, `EpsInf` (Parameter), `KkConsistent` (bool).

Wiring done:
- `MaterialType.BSpline` (in `Model/Material/IMaterialModel.cs`) and `LayerType.BSpline`
  (`Model/Layers/LayerType.cs`).
- `Optimize.CollectAllParamsForModel` — exposes EpsInf + each eps2 node (and eps1 nodes when KK off)
  as fit parameters (`E2Node{i}.Layer{l}`).
- `CloneExtensions.DeepClone` — **added a BSplineModel case** (this was a reported crash: "DeepClone
  not supported for B-spline"; it ALSO broke fitting because the optimizer's Jacobian runs on a cloned
  model — so missing clone = node parameters get no derivative and never move).
- `LayerFactory` — "B-Spline" in `MaterialKinds`, `CreateMaterial`, and `GetEditableParameters`.
- `LayerRowViewModel.MaterialKindLabel` — "B-Spline" label.
- `AnalysisSession.ConvertLayerToBSplineAsync` + `LayerStackViewModel.ConvertToBSplineAsync` +
  AnalysisPanel right-click "Convert to B-Spline…" (uses the GaussianExtractDialog spacing as the node
  spacing in eV; seeds from the layer's current material via `SeedFromDispersion`; KK on).
- Serialization is automatic via Newtonsoft `TypeNameHandling.Auto` (BSplineModel has
  `[JsonConstructor]`/`[JsonProperty]`).

---

## Known issues / NOT done (start here in VS Code)
1. **Build the solution and fix compile errors.** None of the C# above is build-verified. Likely spots:
   new material type integration, any other exhaustive switch over `MaterialType`/`LayerType`,
   `BSplineParameters` JSON round-trip with `List<Parameter>`.
2. **Test B-spline fitting end-to-end:** create or convert to a B-spline, free a couple of UV eps2
   nodes (`Fit=true`), run a fit, confirm the node values now MOVE (the deep-clone fix should enable
   this). Confirm eps2 ≥ 0 and eps1 looks physical (KK on).
3. **KK on/off UI toggle** is NOT wired — `KkConsistent` defaults true and is serialized, but there is
   no checkbox in the material editor yet. Add one.
4. **Performance:** `BSplineModel.CalculateOpticalConstants` recomputes the KK integral on a fine grid
   every call; inside a numeric Jacobian over many node params this may be slow. If sluggish, cache the
   KK grid / use analytic KK basis contributions, or reduce the KK grid density.
5. **Sparse pursuit** still blows up; treat as deprecated unless revisited.

## Numerics already validated in Python (trust these)
- Maclaurin KK eps2→eps1 vs analytic Lorentz pair: ~1e-5.
- Cubic B-spline basis: non-negative, partition of unity, convex hull (eps2≥0 when nodes≥0), C2,
  linear in node values; de Boor fast eval == naive Cox-de Boor to 1e-16.
- AutoOsc on Organic_Si_91nm → 6 oscillators matching the manual expert fit.

## Key design lessons (apply going forward)
- Freeze the eps1 background (Einf + UV pole) once it's set from the transparent region; never float it
  while adding absorbers — that was the repeated divergence cause.
- A B-spline (convex hull, linear-in-params) is the robust path; the user prefers it over oscillators
  for difficult films.
- The optimizer fits parameters with `Fit=true`, collected by `Optimize.CollectAllParamsForModel`, and
  builds its Jacobian on a DEEP-CLONED model — any new material MUST have a `CloneExtensions.DeepClone`
  case or fitting silently fails.
