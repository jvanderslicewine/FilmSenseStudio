"""FilmSense SDK Python example 3: Quick fit.
  - build a model in code, layer by layer
  - fit it and print the values, error bars and the fit statistics (covariance and correlation matrices)
  - save the model and its layer stack diagram

  python 03_quickfit.py                 (the sample, ../data/SiNx on Si.fs)
  python 03_quickfit.py my-sample.fs
"""
import os
import sys

import filmsense as fs

here = os.path.dirname(os.path.abspath(__file__))
output = os.path.join(here, "output")
os.makedirs(output, exist_ok=True)
data = fs.Measurement.open(sys.argv[1] if len(sys.argv) > 1 else os.path.join(here, "..", "data", "SiNx on Si.fs"))

# 1. The model: silicon, its native oxide (fixed), a Cauchy film (thickness, A and B fitted).
#    For an unknown or thick film, start from the AI fit instead: model = fs.ai_fit(data).model
model = (fs.Model.create("Si")
         .add_library_layer("SiO2 (Native - Herzinger)", 1.5, fit_thickness=False)
         .add_layer({"kind": "cauchy", "a": 1.9, "b": 0.01, "name": "SiNx"}, 100))
print(model)

# 2. Fit.
fit = model.fit(data)
print(f"RMSE {fit.rmse_before:.3f} -> {fit.rmse:.3f}  ({fit.iterations} iterations, {fit.stop_reason})")
for p in fit.parameters:
    print(f"  {p.key:<18} {p.value:12.6g} +/- {p.error:.3g} {p.unit}")

# 3. The statistics: m x m matrices (lists of rows), rows and columns in the order of fit.names.
print(f"{fit.points} points, {fit.degrees_of_freedom} degrees of freedom, reduced chi-square {fit.reduced_chi_square:.1f}")
for title, m, fmt in (("Covariance", fit.covariance, "{:18.3e}"), ("Correlation", fit.correlation, "{:18.3f}")):
    print(title + ":")
    print(" " * 20 + "".join(f"{k:>18}" for k in fit.names))
    for k, row in zip(fit.names, m):
        print(f"  {k:<18}" + "".join(fmt.format(v) for v in row))

# 4. Save.
model.save(os.path.join(output, "quickfit.mod")).save_diagram(os.path.join(output, "quickfit.svg"))
print("Saved quickfit.mod and quickfit.svg in", output)
