"""FilmSense SDK Python example 2: Measurement.
  - connect to an instrument (or the simulated one)
  - live alignment: the readings as the stage is adjusted
  - System Calibration as one action, with its prompt
  - measure, then the AI fit analyses it at once; save the data and the model

  python 02_measurement.py                          (the simulated instrument)
  python 02_measurement.py 192.168.1.50             (your instrument's address)
  python 02_measurement.py 192.168.1.50 calibrate
"""
import os
import sys

import filmsense as fs

output = os.path.join(os.path.dirname(os.path.abspath(__file__)), "output")
os.makedirs(output, exist_ok=True)

instrument = fs.Instrument.connect(sys.argv[1]) if len(sys.argv) > 1 else fs.Instrument.connect_simulated()
with instrument:
    info = instrument.info
    print(f"Connected: {info['model']} #{info['serialNumber']}, firmware {info['firmware']}"
          + (" (simulated)" if info["simulated"] else ""))

    if len(sys.argv) > 2 and sys.argv[2] == "calibrate":
        def ask(title, message):
            return input(f"\n{title}\n{message}\nPress Enter to go on, or type c to cancel: ").strip() != "c"

        result = instrument.calibrate(confirm=ask, verbose=lambda line: print(" ", line))
        print("Calibration:", result["message"])

    print("Alignment (place the sample, adjust the stage):")
    instrument.align(lambda x, y, signal, aligned: print(
        f"\r  X {x:+.3f}   Y {y:+.3f}   signal {signal:5.1f}   {'aligned' if aligned else 'adjust the stage'}   ",
        end="", flush=True))
    print()

    data = instrument.measure()
    data.save(os.path.join(output, "measurement.fs"))
    print("Measured; saved measurement.fs")

ai = fs.ai_fit(data)
print(f"AI: {ai.structure}, {ai.thickness} on {ai.substrate}, RMSE {ai.rmse:.3f}")
model = ai.model
print(model)
model.save(os.path.join(output, "measurement_model.mod"))
print("Saved measurement_model.mod in", output)
