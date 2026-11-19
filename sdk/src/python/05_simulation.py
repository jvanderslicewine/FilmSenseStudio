"""FilmSense SDK Python example 5: Simulation.
  - simulate an FS-8 measurement from a model (with instrument-like noise) and save it as a .fs file
  - see how strongly the data responds to a parameter, and whether a fit can recover the model
  - make a series of data files (for example to test your own software)

  python 05_simulation.py
"""
import os

import filmsense as fs

output = os.path.join(os.path.dirname(os.path.abspath(__file__)), "output")
os.makedirs(output, exist_ok=True)

# 1. A model: a 50 nm absorbing film (one Tauc-Lorentz oscillator) on silicon.
model = (fs.Model.create("Si")
         .add_library_layer("SiO2 (Native - Herzinger)", 1.5, fit_thickness=False)
         .add_layer({"kind": "tauclorentz", "einf": 1.5, "amp": 60, "en": 4.5, "br": 1.8, "eg": 2.2, "name": "a-SiC"}, 50))
print(model)
film = model.layers[0]["number"]          # layers are listed top first
thickness = f"Thickness.Layer{film}"

# 2. An FS-8 measurement at 65 degrees, with noise like the instrument's, saved for FS Studio.
data = fs.Measurement.simulate(model, "FS-8", 65, noise=0.001)
data.save(os.path.join(output, "simulated.fs"))
print(f"Saved simulated.fs: RMSE of the true model on it {model.rmse(data):.2f} (the noise)")

# 3. How strongly does the data see the thickness? The RMSE with the thickness off by a little.
print("Thickness off by:")
for dd in (0.1, 0.3, 1, 3):
    off = model.clone()
    off[thickness] = model[thickness] + dd
    print(f"  {dd:4} nm -> RMSE {off.rmse(data):6.2f}")

# 4. Can a fit recover the model from a wrong start? Compare with the truth (the error bars say how well).
start = model.clone()
start[thickness] = 60
start[f"Amp.Osc0.Layer{film}"] = 40
fit = start.fit(data)
print(f"Fit from a wrong start: RMSE {fit.rmse:.2f}, {fit.stop_reason}")
for p in fit.parameters:
    print(f"  {p.key:<16} truth {model[p.key]:8.5g}   fitted {p.value:9.5g} +/- {p.error:.2g}")

# 5. A thickness series, one file each.
for d in (20, 50, 100, 200):
    m = model.clone()
    m[thickness] = d
    fs.Measurement.simulate(m, "FS-8", 65, noise=0.001).save(os.path.join(output, f"film_{d}nm.fs"))
print("Saved simulated.fs and film_20nm.fs ... film_200nm.fs in", output)
