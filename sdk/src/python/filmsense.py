"""
filmsense.py - the FilmSense SDK for Python.

A thin wrapper over the FilmSense native library (filmsense.dll / libfilmsense.dylib) using only the standard library
(ctypes). Copy this file next to your script. The library is found in, in order: the FILMSENSE_LIB environment variable
(the library file or its folder), this file's folder, and the SDK's bin/<platform> folder.

    import filmsense as fs

    data = fs.Measurement.open("SiNx on Si.fs")
    ai = fs.ai_fit(data)                         # the AI finds the model (fitted)
    print(ai.structure, ai.thickness, ai.rmse)

    model = ai.model                             # or fs.Model.create("Si").add_cauchy_layer(1.9, 0.01, 100)
    fit = model.fit(data, verbose=print)
    for p in fit.parameters:
        print(p.key, p.value, "+/-", p.error)

The full command reference is in the SDK's docs/reference.html.
"""
from __future__ import annotations

import atexit
import ctypes as C
import json
import math
import os
import platform
import sys
from dataclasses import dataclass
from typing import Callable, Optional

__all__ = ["FilmSenseError", "Measurement", "Model", "FitResult", "FittedParameter", "AiResult", "Instrument",
           "ai_fit", "version", "use_license", "cancel", "last_message", "license_activate", "license_checkin",
           "license_deactivate", "license_install", "license_status", "shutdown"]


class FilmSenseError(Exception):
    """A FilmSense call failed; the message says why."""


# ---- loading the library ---------------------------------------------------------------------------------------------

def _platform_folder() -> str:
    machine = platform.machine().lower()
    arm = machine in ("arm64", "aarch64")
    if sys.platform == "win32":
        if C.sizeof(C.c_void_p) == 4:
            return "win-x86"
        return "win-arm64" if arm else "win-x64"
    if sys.platform == "darwin":
        return "osx-arm64" if arm else "osx-x64"
    return "linux-arm64" if arm else "linux-x64"


def _find_library() -> str:
    name = {"win32": "filmsense.dll", "darwin": "libfilmsense.dylib"}.get(sys.platform, "libfilmsense.so")
    here = os.path.dirname(os.path.abspath(__file__))
    candidates = []
    env = os.environ.get("FILMSENSE_LIB")
    if env:
        candidates.append(env if os.path.isfile(env) else os.path.join(env, name))
    candidates.append(os.path.join(here, name))
    folder = _platform_folder()
    d = here
    for _ in range(5):                       # the SDK's bin/<platform>, from wherever this file sits in the SDK
        candidates.append(os.path.join(d, "bin", folder, name))
        d = os.path.dirname(d)
    for c in candidates:
        if os.path.isfile(c):
            return c
    raise FilmSenseError(f"The FilmSense library ({name}) was not found. Set FILMSENSE_LIB to the SDK's "
                         f"bin/{folder} folder. Looked in: " + "; ".join(candidates))


_path = _find_library()
if sys.platform == "win32":
    os.add_dll_directory(os.path.dirname(_path))   # onnxruntime.dll sits next to it
_lib = C.CDLL(_path)

_H = C.c_int64
_D = C.c_double
_S = C.c_char_p
_PD = C.POINTER(C.c_double)
_VERBOSE = C.CFUNCTYPE(None, C.c_char_p)
_ALIGN = C.CFUNCTYPE(None, C.c_double, C.c_double, C.c_double, C.c_int)
_CONFIRM = C.CFUNCTYPE(C.c_int, C.c_char_p, C.c_char_p)


def _fn(name, restype, *argtypes):
    f = getattr(_lib, name)
    f.restype = restype
    f.argtypes = list(argtypes)
    return f


_TEXT = (C.c_char_p, C.c_int)
_f = {
    "fs_version": (C.c_int, *_TEXT),
    "fs_use_license": (C.c_int, _S),
    "fs_last_error": (C.c_int, *_TEXT),
    "fs_last_failure": (C.c_int, *_TEXT),
    "fs_last_message": (C.c_int, *_TEXT),
    "fs_cancel": (None,),
    "fs_release": (None, _H),
    "fs_license_activate": (C.c_int, _S, _S),
    "fs_license_checkin": (C.c_int,),
    "fs_license_deactivate": (C.c_int, _S),
    "fs_license_install": (C.c_int, _S),
    "fs_license_status_json": (C.c_int, *_TEXT),
    "fs_shutdown": (None,),
    "fs_measurement_open": (_H, _S),
    "fs_measurement_simulate": (_H, _H, _S, _D, _D),
    "fs_measurement_save": (C.c_int, _H, _S),
    "fs_measurement_angle_count": (C.c_int, _H),
    "fs_measurement_angle": (_D, _H, C.c_int),
    "fs_measurement_data": (C.c_int, _H, C.c_int, _PD, _PD, _PD, _PD, C.c_int),
    "fs_model_create": (_H, _S),
    "fs_model_prebuilt": (_H, _S),
    "fs_model_load": (_H, _S),
    "fs_model_clone": (_H, _H),
    "fs_model_from_json": (_H, _S),
    "fs_model_save": (C.c_int, _H, _S),
    "fs_model_save_fs1": (C.c_int, _H, _S),
    "fs_model_save_diagram": (C.c_int, _H, _S),
    "fs_model_json": (C.c_int, _H, *_TEXT),
    "fs_model_add_library_layer": (C.c_int, _H, _S, _D, C.c_int),
    "fs_model_add_cauchy_layer": (C.c_int, _H, _D, _D, _D, C.c_int),
    "fs_model_add_layer_json": (C.c_int, _H, _S, _D, C.c_int),
    "fs_model_add_roughness": (C.c_int, _H, _D, C.c_int),
    "fs_model_remove_layer": (C.c_int, _H, C.c_int),
    "fs_model_layer_count": (C.c_int, _H),
    "fs_model_layers_json": (C.c_int, _H, *_TEXT),
    "fs_model_set": (C.c_int, _H, _S, _D),
    "fs_model_set_fit": (C.c_int, _H, _S, C.c_int),
    "fs_model_get": (_D, _H, _S),
    "fs_model_parameters_json": (C.c_int, _H, *_TEXT),
    "fs_model_describe": (C.c_int, _H, *_TEXT),
    "fs_rmse": (_D, _H, _H),
    "fs_fit": (_H, _H, _H, C.c_int, _VERBOSE),
    "fs_fit_json": (C.c_int, _H, *_TEXT),
    "fs_fit_covariance": (C.c_int, _H, _PD, C.c_int),
    "fs_smooth_curve": (C.c_int, _H, _H, C.c_int, _PD, _PD, _PD, _PD, C.c_int),
    "fs_fit_nk": (_H, _H, _H, C.c_int, _VERBOSE),
    "fs_nk_fit_rmse": (_D, _H),
    "fs_nk_fit_values": (C.c_int, _H, _PD, _PD, _PD, C.c_int),
    "fs_ai_fit": (_H, _H, _S, _VERBOSE),
    "fs_ai_model": (_H, _H),
    "fs_ai_json": (C.c_int, _H, *_TEXT),
    "fs_instrument_connect": (_H, _S),
    "fs_instrument_connect_simulated": (_H, _H),
    "fs_instrument_info_json": (C.c_int, _H, *_TEXT),
    "fs_instrument_measure": (_H, _H, _D),
    "fs_instrument_align": (C.c_int, _H, _D, _ALIGN),
    "fs_instrument_alignment": (C.c_int, _H, _PD, _PD, _PD),
    "fs_instrument_calibrate": (C.c_int, _H, _CONFIRM, _VERBOSE, *_TEXT),
}
# The licensing exports (licensing v3). A library built before them lacks them: it still loads, the license_* functions
# then raise FilmSenseError, and shutdown does nothing.
_LICENSE_EXPORTS = ("fs_license_activate", "fs_license_checkin", "fs_license_deactivate", "fs_license_install",
                    "fs_license_status_json", "fs_shutdown")
for _name, (_res, *_args) in _f.items():
    if _name in _LICENSE_EXPORTS and not hasattr(_lib, _name):
        continue
    _fn(_name, _res, *_args)


def _needs(name: str) -> None:
    """Raises FilmSenseError when this library was built before the licensing export `name`."""
    if not hasattr(_lib, name):
        raise FilmSenseError(f"This FilmSense library ({_path}) has no {name}; use the library from the same SDK as "
                             f"this filmsense.py.")


def _b(s: Optional[str]) -> Optional[bytes]:
    return None if s is None else str(s).encode("utf-8")


def _text(fn, *args) -> str:
    """Calls a text-out function for the length, then for the text (again if it grew in between, e.g. a progress line)."""
    n = fn(*args, None, 0)
    while True:
        buf = C.create_string_buffer(n + 1)
        full = fn(*args, buf, n + 1)
        if full <= n:
            return buf.value.decode("utf-8")
        n = full


def _error() -> FilmSenseError:
    return FilmSenseError(_text(_lib.fs_last_error) or "The FilmSense call failed.")


def _ok(result):
    if result == 0:
        raise _error()
    return result


def _num(x: float) -> float:
    if isinstance(x, float) and math.isnan(x):
        raise _error()
    return x


def _verbose(cb: Optional[Callable[[str], None]]):
    if cb is None:
        return _VERBOSE()
    return _VERBOSE(lambda line: cb(line.decode("utf-8")))


class _Handle:
    def __init__(self, h: int):
        self._h = _ok(h)

    def release(self):
        """Frees it now (it is also freed when the object is garbage-collected)."""
        if getattr(self, "_h", 0):
            _lib.fs_release(self._h)
            self._h = 0

    def __del__(self):
        try:
            self.release()
        except Exception:
            pass

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.release()


# ---- library ---------------------------------------------------------------------------------------------------------

def version() -> str:
    """The SDK and engine versions."""
    return _text(_lib.fs_version)


def use_license(path_or_text: str) -> None:
    """Uses a license file for this process without installing it: the path of a .fslic file, or its text."""
    _ok(_lib.fs_use_license(_b(path_or_text)))


# ---- this computer's license (these work without a license) -----------------------------------------------------------

def license_activate(key: str, label: Optional[str] = None) -> None:
    """Activates this computer with a license key (needs the internet once; waits up to 30 s). label: the computer's name
    in the customer portal. On a computer without internet use `filmsense license offline-request` and license_install."""
    _needs("fs_license_activate")
    _ok(_lib.fs_license_activate(_b(key), _b(label)))


def license_checkin() -> None:
    """Checks in with Film Sense now (waits up to 30 s), first sending any deactivation not sent yet. Raises
    FilmSenseError when Film Sense couldn't be reached (nothing changes then)."""
    _needs("fs_license_checkin")
    _ok(_lib.fs_license_checkin())


def license_deactivate(number: Optional[str] = None) -> str:
    """Deactivates this computer's license (None: the one license it holds) and tells Film Sense, so its seat is free.
    Returns whether Film Sense was told (if not, it is sent the next time the library runs online). When the
    deactivation is queued but this computer's own steps couldn't be finished, it returns normally with the text saying
    it isn't finished; those steps are finished at the next start. Raises FilmSenseError when nothing was deactivated,
    or when Film Sense refused the deactivation for good (the computer is then deactivated here, and the error holds the
    final text: upload the deactivation file in the customer portal or, when Film Sense couldn't verify it, ask the
    license manager to remove this computer)."""
    _needs("fs_license_deactivate")
    _ok(_lib.fs_license_deactivate(_b(number)))
    return last_message()


def license_install(path_or_text: str) -> None:
    """Installs a license file for this user (the customer portal's answer to a request file): its path, or its text."""
    _needs("fs_license_install")
    _ok(_lib.fs_license_install(_b(path_or_text)))


def license_status() -> dict:
    """This computer's licensing, as `filmsense license status --json` gives it: status, id, licensee, expires (None for
    no end date), licenses, pendingDeactivations, lastCheckin, notice (None when there is none), ..."""
    _needs("fs_license_status_json")
    return json.loads(_text(_lib.fs_license_status_json))


def shutdown() -> None:
    """Stops the background check-in, waiting at most 2 s for one in flight (also done when Python exits). Does nothing
    with a library built before licensing v3, which has no background check-in."""
    if hasattr(_lib, "fs_shutdown"):
        _lib.fs_shutdown()


atexit.register(shutdown)


def cancel() -> None:
    """Stops whatever is running (AI fit, measurement, alignment, calibration)."""
    _lib.fs_cancel()


def last_message() -> str:
    """The latest progress line of any running operation."""
    return _text(_lib.fs_last_message)


# ---- measurements ----------------------------------------------------------------------------------------------------

class Measurement(_Handle):
    """Film Sense data: N, C, S at each LED wavelength, for one or more angles of incidence."""

    @staticmethod
    def open(path: str) -> "Measurement":
        """Opens a Film Sense data file (.fs)."""
        return Measurement(_lib.fs_measurement_open(_b(path)))

    @staticmethod
    def simulate(model: "Model", instrument: str = "FS-8", angle: float = 65.0, noise: float = 0.0) -> "Measurement":
        """The data the model would give on this instrument, with optional random noise (0.001 is typical)."""
        return Measurement(_lib.fs_measurement_simulate(model._h, _b(instrument), angle, noise))

    def save(self, path: str) -> None:
        """Saves as a Film Sense data file (.fs)."""
        _ok(_lib.fs_measurement_save(self._h, _b(path)))

    @property
    def angles(self) -> list[float]:
        """The angles of incidence, in degrees."""
        return [_lib.fs_measurement_angle(self._h, i) for i in range(_lib.fs_measurement_angle_count(self._h))]

    def data(self, angle_index: int = 0) -> dict[str, list[float]]:
        """{"wavelength": [...nm], "N": [...], "C": [...], "S": [...]} at one angle."""
        n = _ok(_lib.fs_measurement_data(self._h, angle_index, None, None, None, None, 0))
        arrs = [(C.c_double * n)() for _ in range(4)]
        _lib.fs_measurement_data(self._h, angle_index, *arrs, n)
        return {k: list(a) for k, a in zip(("wavelength", "N", "C", "S"), arrs)}


# ---- models ----------------------------------------------------------------------------------------------------------

class Model(_Handle):
    """A layer model: the substrate (layer 0), films 1, 2, ... upward. Methods that change it return it, so they chain."""

    @staticmethod
    def create(substrate: str = "Si") -> "Model":
        """A new model on a library substrate, with nothing on it."""
        return Model(_lib.fs_model_create(_b(substrate)))

    @staticmethod
    def prebuilt(name: str) -> "Model":
        """One of FS Studio's ready-made models: "Cauchy on Si", "Native Oxide on Si", "Thermal Oxide on Si",
        "Tauc-Lorentz on Si"."""
        return Model(_lib.fs_model_prebuilt(_b(name)))

    @staticmethod
    def load(path: str) -> "Model":
        """Opens an FS Studio model file (.mod) or a Film Sense FS-1 model."""
        return Model(_lib.fs_model_load(_b(path)))

    @staticmethod
    def from_json(text: str) -> "Model":
        return Model(_lib.fs_model_from_json(_b(text)))

    def clone(self) -> "Model":
        return Model(_lib.fs_model_clone(self._h))

    def save(self, path: str) -> "Model":
        """Saves as an FS Studio model file (.mod)."""
        _ok(_lib.fs_model_save(self._h, _b(path)))
        return self

    def save_fs1(self, path: str) -> "Model":
        """Saves in the Film Sense FS-1 software's format."""
        _ok(_lib.fs_model_save_fs1(self._h, _b(path)))
        return self

    def save_diagram(self, svg_path: str) -> "Model":
        """Saves FS Studio's layer stack diagram as an SVG picture."""
        _ok(_lib.fs_model_save_diagram(self._h, _b(svg_path)))
        return self

    def to_json(self) -> str:
        return _text(_lib.fs_model_json, self._h)

    # layers
    def add_library_layer(self, material: str, thickness_nm: float, fit_thickness: bool = True) -> "Model":
        """Adds a film from the material library ("SiO2", "Si3N4", "ITO", ...) on top."""
        _ok(_lib.fs_model_add_library_layer(self._h, _b(material), thickness_nm, int(fit_thickness)))
        return self

    def add_cauchy_layer(self, a: float, b: float, thickness_nm: float, fit: bool = True) -> "Model":
        """Adds a transparent Cauchy film (n = A + B/lambda^2, lambda in um) on top; fit fits A, B and the thickness."""
        _ok(_lib.fs_model_add_cauchy_layer(self._h, a, b, thickness_nm, int(fit)))
        return self

    def add_layer(self, material: dict, thickness_nm: float, fit_thickness: bool = True) -> "Model":
        """Adds a film described as a dict, e.g. {"kind": "tauclorentz", "amp": 100, "en": 3.5, "br": 1, "eg": 1.1}
        (see fs_model_add_layer_json in the reference for every kind)."""
        _ok(_lib.fs_model_add_layer_json(self._h, _b(json.dumps(material)), thickness_nm, int(fit_thickness)))
        return self

    def add_roughness(self, thickness_nm: float = 2.0, fit: bool = True) -> "Model":
        _ok(_lib.fs_model_add_roughness(self._h, thickness_nm, int(fit)))
        return self

    def remove_layer(self, number: int) -> "Model":
        _ok(_lib.fs_model_remove_layer(self._h, number))
        return self

    @property
    def layers(self) -> list[dict]:
        """The layers, top first: number, name, kind, material, thickness, fitThickness, color."""
        return json.loads(_text(_lib.fs_model_layers_json, self._h))

    # parameters
    def __getitem__(self, key: str) -> float:
        """model["Thickness.Layer1"]"""
        return _num(_lib.fs_model_get(self._h, _b(key)))

    def __setitem__(self, key: str, value: float) -> None:
        _ok(_lib.fs_model_set(self._h, _b(key), value))

    def set_fit(self, key: str, fit: bool = True) -> "Model":
        _ok(_lib.fs_model_set_fit(self._h, _b(key), int(fit)))
        return self

    @property
    def parameters(self) -> list[dict]:
        """Every parameter: key, name, value, fit, min, max, unit, layer."""
        return json.loads(_text(_lib.fs_model_parameters_json, self._h))

    def describe(self) -> str:
        return _text(_lib.fs_model_describe, self._h)

    def __str__(self) -> str:
        return self.describe()

    # calculating
    def rmse(self, data: Measurement) -> float:
        """The RMSE against the measurement as the model stands."""
        return _num(_lib.fs_rmse(self._h, data._h))

    def fit(self, data: Measurement, max_iterations: int = 100, verbose: Optional[Callable[[str], None]] = None) -> "FitResult":
        """Fits the parameters set to fit; the model holds the fitted values afterwards. verbose=print shows each
        iteration."""
        cb = _verbose(verbose)
        return FitResult(_lib.fs_fit(self._h, data._h, max_iterations, cb))

    def fit_nk(self, data: Measurement, layer: int, verbose: Optional[Callable[[str], None]] = None) -> "NkFitResult":
        """FS Studio's Raw NK Fit: the n and k of layer `layer` at each measured wavelength, the thickness and the rest of
        the model held; the layer becomes the fitted table. Start from a layer that is close (a fitted dispersion
        model, for example): its values there are the starting point."""
        cb = _verbose(verbose)
        return NkFitResult(_lib.fs_fit_nk(self._h, data._h, layer, cb))

    def smooth_curve(self, data: Measurement, angle_index: int = 0) -> dict[str, list[float]]:
        """FS Studio's smooth plot: the model on a 1 nm grid, {"wavelength", "N", "C", "S"}."""
        n = _ok(_lib.fs_smooth_curve(self._h, data._h, angle_index, None, None, None, None, 0))
        arrs = [(C.c_double * n)() for _ in range(4)]
        _lib.fs_smooth_curve(self._h, data._h, angle_index, *arrs, n)
        return {k: list(a) for k, a in zip(("wavelength", "N", "C", "S"), arrs)}


# ---- fit results -----------------------------------------------------------------------------------------------------

@dataclass
class FittedParameter:
    key: str
    value: float
    error: float          # 90 % error bar (nan when not determined)
    start: float
    unit: str
    at_limit: bool        # ended at the edge of its range
    sensitivity: float


class FitResult(_Handle):
    """A fit's outcome: RMSE, the fitted values with error bars, and the statistics (covariance, correlation)."""

    def __init__(self, h: int):
        super().__init__(h)
        j = json.loads(_text(_lib.fs_fit_json, self._h))
        nan = float("nan")
        f = lambda v: nan if v is None else v
        self.rmse: float = f(j["rmse"])
        self.rmse_before: float = f(j["rmseBefore"])
        self.iterations: int = j["iterations"]
        self.stop_reason: str = j["stopReason"]
        self.converged: bool = j["converged"]
        self.points: int = j["points"]
        self.degrees_of_freedom: int = j["degreesOfFreedom"]
        self.chi_square: float = f(j["chiSquare"])
        self.reduced_chi_square: float = f(j["reducedChiSquare"])
        self.seconds: float = f(j["seconds"])
        self.parameters = [FittedParameter(p["key"], f(p["value"]), f(p["error"]), f(p["start"]), p["unit"],
                                           p["atLimit"], f(p["sensitivity"])) for p in j["parameters"]]
        self.covariance: Optional[list[list[float]]] = j["covariance"]     # m x m, rows/columns in parameters order
        self.correlation: Optional[list[list[float]]] = j["correlation"]

    @property
    def names(self) -> list[str]:
        """The parameter keys, in the order of the matrices' rows and columns."""
        return [p.key for p in self.parameters]

    def strongly_correlated(self, threshold: float = 0.9) -> list[tuple[str, str, float]]:
        out = []
        if self.correlation:
            for i in range(len(self.parameters)):
                for k in range(i + 1, len(self.parameters)):
                    r = self.correlation[i][k]
                    if r is not None and abs(r) >= threshold:
                        out.append((self.parameters[i].key, self.parameters[k].key, r))
        return sorted(out, key=lambda t: -abs(t[2]))


class NkFitResult(_Handle):
    """An n,k fit's outcome: the RMSE, and the fitted n and k at each measured wavelength (nm)."""

    def __init__(self, h: int):
        super().__init__(h)
        self.rmse: float = _num(_lib.fs_nk_fit_rmse(self._h))
        count = _ok(_lib.fs_nk_fit_values(self._h, None, None, None, 0))
        arrs = [(C.c_double * count)() for _ in range(3)]
        _lib.fs_nk_fit_values(self._h, *arrs, count)
        self.wavelength: list[float] = list(arrs[0])
        self.n: list[float] = list(arrs[1])
        self.k: list[float] = list(arrs[2])


# ---- the AI fit ------------------------------------------------------------------------------------------------------

class AiResult(_Handle):
    """The AI fit's answer: the fitted model (Levenberg-Marquardt) and what describes it."""

    def __init__(self, h: int):
        super().__init__(h)
        j = json.loads(_text(_lib.fs_ai_json, self._h))
        self.substrate: str = j["substrate"]
        self.structure: str = j["structure"]
        self.thickness: str = j["thickness"]
        self.rmse: float = j["rmse"]
        # a warning about this result: the data looks like a film on a metal substrate (auto detection only)
        self.metal_substrate_suspected: bool = j.get("metalSubstrateSuspected", False)
        # another substrate the data can't rule out (or None): ask the user; to fit on it, run ai_fit with it
        self.other_possible_substrate: Optional[str] = j.get("otherPossibleSubstrate")

    @property
    def model(self) -> Model:
        """The fitted model (a new copy each time)."""
        return Model(_lib.fs_ai_model(self._h))


def ai_fit(data: Measurement, substrate: str = "auto", verbose: Optional[Callable[[str], None]] = None) -> AiResult:
    """Finds the model for a measurement and returns it fitted (Levenberg-Marquardt): substrate "si", "glass", "sio2" or
    "auto" (detect). verbose receives short progress lines and the final result (never intermediate results). A few
    seconds."""
    cb = _verbose(verbose)
    return AiResult(_lib.fs_ai_fit(data._h, _b(substrate), cb))


# ---- instruments -----------------------------------------------------------------------------------------------------

class Instrument(_Handle):
    """A Film Sense instrument (or the simulated one). Release it (or use `with`) to disconnect."""

    @staticmethod
    def connect(host: str) -> "Instrument":
        """Connects to the instrument at host (IP address or name). With firmware 9.10 and later this program then
        controls it (its web page is locked, other programs are refused) until the instrument is released."""
        return Instrument(_lib.fs_instrument_connect(_b(host)))

    @staticmethod
    def connect_simulated(sample: Optional[Model] = None) -> "Instrument":
        """A simulated FS-8 that measures `sample` (a built-in sample when None)."""
        return Instrument(_lib.fs_instrument_connect_simulated(sample._h if sample else 0))

    @property
    def info(self) -> dict:
        """model, serialNumber, firmware, leds, nominalAngle, canAlign, canCalibrate, simulated."""
        return json.loads(_text(_lib.fs_instrument_info_json, self._h))

    def measure(self, acquisition_seconds: float = 0) -> Measurement:
        return Measurement(_lib.fs_instrument_measure(self._h, acquisition_seconds))

    def align(self, on_reading: Optional[Callable[[float, float, float, bool], None]] = None, timeout: float = 120) -> None:
        """Live alignment until aligned and steady; on_reading(x, y, signal, aligned) gets each reading."""
        cb = _ALIGN() if on_reading is None else _ALIGN(lambda x, y, s, a: on_reading(x, y, s, bool(a)))
        _ok(_lib.fs_instrument_align(self._h, timeout, cb))

    def calibrate(self, confirm: Optional[Callable[[str, str], bool]] = None,
                  verbose: Optional[Callable[[str], None]] = None) -> dict:
        """System Calibration: confirm(title, message) asks the user to load the calibration wafer (None: go on),
        then alignment and calibration (about a minute). Returns its outcome, {succeeded, cancelled, message, rmse, ...},
        also when it failed or was cancelled (confirm returned False, or cancel()). Raises FilmSenseError when the call
        fails without an outcome: no license, not connected, the instrument busy at the alignment, the connection lost."""
        cc = _CONFIRM() if confirm is None else _CONFIRM(lambda t, m: int(bool(confirm(t.decode("utf-8"), m.decode("utf-8")))))
        cb = _verbose(verbose)
        buf = C.create_string_buffer(1 << 16)
        ok = _lib.fs_instrument_calibrate(self._h, cc, cb, buf, len(buf))
        result = json.loads(buf.value.decode("utf-8")) if buf.value else {}
        # the call failed without an outcome: "error" in the JSON, or no JSON (a library older than that field)
        if not ok and (not result or result.get("error")):
            raise _error()
        return result
