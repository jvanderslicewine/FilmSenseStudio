# NbTiN on SiO2 on Si: why the AI doesn't fit it

Date: 2026-11-03. Samples: 2L-04, 2L-10, 2L-12 in `Documents\FS-8 AI Test Datasets` (source paths and the measurement report are listed in `Dataset Index.csv`).

No app code or recipe was changed for this. All numbers come from a scratch test harness that compiles the app's own forward model, fit and AI service. No network was retrained, so the "2 Lorentz" rows below are direct fits, not AI results. Fit Diff is on the app's scale (file `Fit_Diff` x 1000).

## Bottom line

- **The AI's `metal` class can't represent NbTiN.** It was trained on Drude broadening up to 1.5 eV with one Lorentz. The measurement report's Drude-Lorentz has 4.78 eV and two Lorentz terms. The data, the engine and the SiO2 are fine.
- **The second Lorentz is the main fix.** It takes Fit Diff at the known thicknesses from about 85 to about 6.
- **Fitting the top layer's optics gets a good Fit Diff easily, but not the right thickness.** With all optics free, several different thickness pairs fit better than the report's answer. This is the problem to solve next.

## Decision

The AI will fit the top layer's properties, as it does for metal on SiO2 on Si. It will not ask the user to define the top layer. We may need to be choosy about which parameters it fits (section 5).

## 1. Reference values from the measurement report

Structure: Si / 2.00 nm native SiO2 (fixed) / thermal SiO2 / NbTiN. The optics came from a multi-sample fit of all three samples with shared n,k and a nominal 7 nm film. The report quotes roughly +/-4 nm on NbTiN and +/-14 nm on SiO2 for that fit, and calls these samples challenging.

| Sample | NbTiN (nm) | SiO2 (nm) | Stored Fit Diff |
|---|---|---|---|
| 2L-04 | 6.84 | 105.54 | 1.7 |
| 2L-10 | 7.16 | 103.92 | 2.2 |
| 2L-12 | 6.79 | 105.94 | 3.0 |

NbTiN n,k table:

| nm | 367 | 445 | 523 | 594 | 657 | 732 | 850 | 941 |
|---|---|---|---|---|---|---|---|---|
| n | 5.1363 | 3.5617 | 3.009 | 2.9312 | 2.9853 | 3.1012 | 3.3017 | 3.4359 |
| k | 3.3602 | 1.446 | 1.5726 | 1.8482 | 2.0513 | 2.2336 | 2.4369 | 2.5435 |

Report's Drude-Lorentz: e1_inf 1 (fixed), wp 9.1816, G 4.776; Lorentz 1 Amp 5.5819, En 3.5251, Br 0.50787; Lorentz 2 Amp 5.2414, En 1.5906, Br 1.9887. These map directly to the app's Drude and Lorentz forms (rms n,k against the table: 0.01).

Check of the engine: with the table, the app gives Fit Diff 2.71 / 2.32 / 2.91 and returns the report's thicknesses to about 0.01 nm.

## 2. What the AI does today

| Sample | Picked | Metal on thermal SiO2 | Tco |
|---|---|---|---|
| 2L-04 | Cauchy 64.1 nm, 23.01 | 10.85, 4.7 / 137.8 nm | 11.77 |
| 2L-10 | Cauchy 62.4 nm, 24.49 | 10.47, 4.7 / 138.3 nm | 10.82 |
| 2L-12 | Cauchy 64.4 nm, 21.61 | 10.71, 4.7 / 137.4 nm | 15.70 |

1. **Wrong starting thicknesses.** The stack network proposes 2.8-4.3 nm on 131-157 nm. It predicts a Drude broadening of about 1.0 eV, inside what it trained on. The scan reaches only +/-6 % on the SiO2 (+/-30 % on films under 30 nm), so about 106 nm is never tried.
2. **The fit settles in the wrong place.** Even started at the true thicknesses with the network's optics, the one-Lorentz model drifts to about 10 / 128 nm (Fit Diff 13.6-14.4). During these fits the app's wide bounds let the Lorentz broadening reach 26-79 eV.
3. **Cauchy stands.** A metal stack is level 4, so with the 35 % per level rule it must reach about 3.3 to replace a Cauchy at 23. This rule is doing its job: the 10-11 models have the wrong thicknesses.

## 3. Which dispersion can represent NbTiN

Random starts, bounded fits, all three samples. Other limits as trained today (Einf 1-5, Ep 4-16, Lorentz Amp 0-30, Br 0.3-4, En 1-6).

| Dispersion | Fit Diff at report's thicknesses | Starts reaching 3.3 or less, thicknesses free (of 60) |
|---|---|---|
| 1 Lorentz, Drude Br to 1.5 eV (today) | 83.6-86.1 | 0 |
| 1 Lorentz, Drude Br to 6 eV | 17.2-19.7 | 0 |
| 2 Lorentz, Drude Br to 1.5 eV | 5.9-6.3 | 4-7 |
| 2 Lorentz, Drude Br to 3 eV | 5.9-6.3 | 11-14 |
| 2 Lorentz, Drude Br to 6 eV | 5.9-6.3 | 17-19 |

Library check (27 tables from `layers\Metals` plus NbTiN, n,k fits over 366-950 nm): materials fitted to rms n,k of 0.05 or better go from 7 of 28 today (8-11 with one Lorentz and a wider broadening limit) to 23-25 of 28 with two Lorentz, at any broadening limit. Every true metal in the library fits at 1.39 eV or less; graphene and graphite went higher.

## 4. Training ranges, if `metal` is retrained

An earlier "about 8 eV" suggestion was too high: there's no gain above 6 eV.

| Parameter | Today | New |
|---|---|---|
| `Drude_Br` | 0.02-1.5 eV (log) | 0.02-6 eV (log) |
| `L1_Amp`, `L1_Br`, `L1_En` (now `L_*`) | 0-30, 0.3-4 eV, 1-6 eV | same |
| `L2_Amp`, `L2_Br`, `L2_En` | none | 0-30, 0.3-4 eV, 1-6 eV |
| `Einf`, `Ep`, thickness | 1-5, 4-16 eV, 1-80 nm (1-50 in stacks) | same |

- `L2_En` sorted above `L1_En`, at least 0.3 eV apart, as `multiOsc2` does for its Gaussians.
- At the 6 eV limit the fitted broadening settles inside the range (4.2-4.5 eV). At 3 eV it sits on the limit.
- `case "metal"` in `Analysis\TrainingRecipe.cs` builds only one Lorentz, so the recipe alone isn't enough.
- Both the expert and stack networks use `metal`. Current networks expect the `L_*` names, so a rename must ship with the new export.
- The wider log range means about 24 % fewer rows per decade at the low end. About a third more rows keeps the density.
- Recheck class picks afterward: a more flexible `metal` could start imitating absorbing films. Not testable without retraining.

## 5. The open problem: fitting the top layer

Drude + 2 Lorentz, all optics and both thicknesses free, starts seeded from the report:

| Sample | Fit Diff | NbTiN / SiO2 (nm) | Einf | Ep | Drude Br | Lorentz 1 Amp, Br, En | Lorentz 2 Amp, Br, En |
|---|---|---|---|---|---|---|---|
| 2L-04 | 0.23 | 14.2 / 119.5 | 3.40 | 4.26 | 1.59 | 2.07, 0.90, 4.38 | 12.0, 2.42, 1.31 |
| 2L-04 | 0.28 | 12.9 / 117.7 | 3.99 | 4.21 | 1.36 | 1.79, 0.78, 3.79 | 12.1, 2.57, 1.41 |
| 2L-04 | 0.47 | 6.9 / 130.7 | 3.25 | 5.66 | 1.27 | 4.50, 3.13, 4.81 | 19.98, 2.22, 1.33 |
| 2L-10 | 0.29 | 12.3 / 118.3 | 4.11 | 4.75 | 1.53 | 1.87, 0.75, 3.73 | 11.83, 2.65, 1.43 |
| 2L-10 | 0.35 | 7.2 / 130.7 | 2.98 | 6.08 | 1.45 | 4.61, 2.91, 4.92 | 19.09, 2.29, 1.32 |
| 2L-12 | 0.27 | 14.2 / 119.3 | 3.30 | 3.93 | 1.43 | 2.10, 0.88, 4.46 | 13.19, 2.51, 1.32 |
| 2L-12 | 0.52 | 7.0 / 130.2 | 3.24 | 5.53 | 1.30 | 4.33, 3.03, 4.81 | 20.18, 2.29, 1.34 |

For comparison, the optics refit at the report's thicknesses (Fit Diff 5.8-6.1):

| Sample | Einf | Ep | Drude Br | Lorentz 1 Amp, Br, En | Lorentz 2 Amp, Br, En |
|---|---|---|---|---|---|
| 2L-04 | 0.66 | 7.65 | 3.88 | 5.97, 0.54, 3.52 | 9.39, 2.43, 1.57 |
| 2L-10 | 0.83 | 7.97 | 3.80 | 5.93, 0.54, 3.52 | 7.40, 2.38, 1.62 |
| 2L-12 | 0.72 | 7.69 | 4.10 | 5.83, 0.53, 3.52 | 9.88, 2.45, 1.57 |

With free thicknesses in the bounded test, the fits reaching 3.3 or less ended at 4.8-15.3 nm on 104-133 nm. So the SiO2 thickness isn't independent while the top layer's optics float, and Fit Diff alone can't pick the right pair. Fit Diffs under 1 from 10 free parameters are probably fitting noise too.

### Ideas for being choosy (none tested)

Observations from the tables above:
- **Lorentz 2 is the most stable term** across all these solutions: En 1.31-1.62, Br 1.99-2.65. Holding its En and Br looks low risk.
- **Lorentz 1 moves the most** between solutions: En 3.52-4.92, Br 0.53-3.13. It's the UV term, and n at 367 nm has the largest error bar of those visible in the report's screenshot (+/-1.3). Holding its En and Br near 3.52 and 0.53 is the obvious first test, or fitting only its Amp.
- **Einf:** the report holds it at 1, while the free fits run it up to 3-4 and trade it against Ep. Fixing it removes that trade.

Questions to test:
1. Which fixed subset brings all three samples back to about 7 / 106 nm from random starts?
2. Does that subset still fit other metals? Fixed values tuned to NbTiN won't suit Al or Ag, so they may need to be broad class-level choices, or a separate nitride class.
3. Should the AI's fit bounds match the trained ranges? Today's wide bounds let Lorentz Br reach 26-79 eV.
4. Does the fit reach the 3.3 needed to replace Cauchy once parameters are held fixed?

## Limits of this work

- All fits were on three samples of nearly the same thickness, from one customer, and the report's 7 / 106 nm is itself a fit with large error bars.
- Random-start fits aren't what a retrained network would do. Its proposals could be better or worse.
- Nothing here has been run in the app's UI.
