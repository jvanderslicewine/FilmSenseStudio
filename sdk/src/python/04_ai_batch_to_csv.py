"""FilmSense SDK Python example 4: AI fit every measurement in a folder and write the results to a CSV file.

  python 04_ai_batch_to_csv.py                    (the sample folder; the AI detects the substrate)
  python 04_ai_batch_to_csv.py D:\\Wafers glass    (or name it: si, glass, sio2)
"""
import csv
import os
import sys

import filmsense as fs

here = os.path.dirname(os.path.abspath(__file__))
folder = sys.argv[1] if len(sys.argv) > 1 else os.path.join(here, "..", "data")
substrate = sys.argv[2] if len(sys.argv) > 2 else "auto"
output = os.path.join(here, "output")
os.makedirs(output, exist_ok=True)

with open(os.path.join(output, "results.csv"), "w", newline="") as f:
    # files made from SDK results keep the credit (the stamp the SDK writes into its own files)
    f.write("# Powered by Film Sense (" + fs.version().split(" (")[0] + ")\n")
    out = csv.writer(f)
    # two notes: the data looks like a film on a metal substrate; another substrate the data can't rule out (ask)
    out.writerow(["file", "substrate", "structure", "thickness", "rmse", "metal_substrate_suspected", "other_possible_substrate"])
    for name in sorted(os.listdir(folder)):
        if not name.endswith((".fs", ".txt")):
            continue
        try:
            ai = fs.ai_fit(fs.Measurement.open(os.path.join(folder, name)), substrate)
            print(f"{name}: {ai.structure}, {ai.thickness} on {ai.substrate}, RMSE {ai.rmse:.3f}")
            out.writerow([name, ai.substrate, ai.structure, ai.thickness, f"{ai.rmse:.3f}",
                          "true" if ai.metal_substrate_suspected else "false", ai.other_possible_substrate or ""])
        except fs.FilmSenseError as e:
            print(f"{name}: {e}")
print("Wrote results.csv in", output)
