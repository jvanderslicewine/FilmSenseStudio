"""FilmSense SDK Python example 1: Analysis.
  - open a measurement
  - the AI fit finds the model (returned fitted)
  - fit, with each iteration shown; the values, error bars and the correlation matrix
  - FS Studio's smooth plot: the model as a smooth curve, the data as points (a window with matplotlib, else a CSV)
  - save the model (FS Studio and FS-1 formats) and its layer stack diagram

  python 01_analysis.py                 (the sample, ../data/SiNx on Si.fs)
  python 01_analysis.py my-sample.fs
"""
import os
import sys

import filmsense as fs

here = os.path.dirname(os.path.abspath(__file__))
output = os.path.join(here, "output")
os.makedirs(output, exist_ok=True)
print(fs.version(), "\n")

data = fs.Measurement.open(sys.argv[1] if len(sys.argv) > 1 else os.path.join(here, "..", "data", "SiNx on Si.fs"))

# 1. The AI fit: it detects the substrate and returns the fitted model (Levenberg-Marquardt).
ai = fs.ai_fit(data)
print(f"AI: {ai.structure}, {ai.thickness} on {ai.substrate}, RMSE {ai.rmse:.3f}")
if ai.other_possible_substrate:
    print(f"   the substrate could also be {ai.other_possible_substrate}: to fit there, ai_fit(data, '{ai.other_possible_substrate}')")

# 2. Fit the AI's model once more, showing each iteration (it is fitted already: this gives the statistics).
model = ai.model
print(model)
fit = model.fit(data, verbose=lambda line: print("  Fit |", line))
print(f"\nRMSE {fit.rmse:.3f} ({fit.iterations} iterations, {fit.stop_reason})")
for p in fit.parameters:
    print(f"  {p.key:<18} {p.value:12.6g} +/- {p.error:.3g} {p.unit}" + ("  (at its limit)" if p.at_limit else ""))

print("Correlation:")
print(" " * 20 + "".join(f"{k:>18}" for k in fit.names))
for k, row in zip(fit.names, fit.correlation):
    print(f"  {k:<18}" + "".join(f"{r:18.3f}" for r in row))
for a, b, rho in fit.strongly_correlated(0.9):
    print(f"  {a} and {b} are strongly correlated (rho = {rho:.2f}): the data hardly tells them apart.")

# 3. The smooth plot, as FS Studio draws it.
curve = model.smooth_curve(data)
points = data.data()
try:
    import matplotlib.pyplot as plt

    fig, ax = plt.subplots(figsize=(8, 5))
    for name, color in (("N", "deepskyblue"), ("C", "mediumspringgreen"), ("S", "orange")):
        ax.plot(curve["wavelength"], curve[name], color=color, label=f"{name} model")
        ax.plot(points["wavelength"], points[name], "o", mfc="none", color=color, label=f"{name} data")
    ax.set_xlabel("Wavelength (nm)")
    ax.set_title(f"{ai.structure}, {ai.thickness}   RMSE {fit.rmse:.3f}")
    ax.legend(ncol=3, fontsize=8)
    fig.savefig(os.path.join(output, "smooth_plot.png"), dpi=120)
    print("Saved smooth_plot.png")
    plt.show()
except ImportError:
    with open(os.path.join(output, "smooth_plot.csv"), "w") as f:
        f.write("wavelength_nm,N_model,C_model,S_model\n")
        for row in zip(curve["wavelength"], curve["N"], curve["C"], curve["S"]):
            f.write(",".join(f"{v:.6g}" for v in row) + "\n")
    print("Saved smooth_plot.csv (pip install matplotlib to see the graph)")

# 4. Save the model and its picture.
model.save(os.path.join(output, "model.mod"))
model.save_fs1(os.path.join(output, "model_fs1.txt"))
model.save_diagram(os.path.join(output, "model.svg"))
print("Saved model.mod, model_fs1.txt and model.svg in", output)
