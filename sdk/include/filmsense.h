/*
 * filmsense.h - the FilmSense SDK's C interface.
 *
 * One library, machine code, no .NET needed: filmsense.dll (Windows) / libfilmsense.dylib (macOS), from the
 * FilmSense SDK's bin/<platform> folder. Keep the files next to it (layers/, Assets/, onnxruntime): the library
 * finds its material library and AI models in its own folder.
 *
 * Usable from C, C++, Python (ctypes), LabVIEW (Call Library Function Node), Java (JNA/FFM), C#, MATLAB, ...
 *
 * Conventions
 *   - Objects are handles (int64_t). 0 means the call failed: fs_last_error() says why (LabVIEW: fs_last_failure()). Free a handle with
 *     fs_release() when you are done with it.
 *   - Functions returning int return 1 on success and 0 on failure, unless they return a count, a length or a layer
 *     number (documented). Functions returning double return NaN on failure.
 *   - Text is UTF-8. Text out goes into your buffer: pass the buffer and its size; the function writes as much as fits
 *     (always 0-terminated) and returns the FULL length in bytes, so call once with (NULL, 0) to learn the size.
 *   - Arrays out: pass arrays of length len (NULL to skip one); the function fills up to len values and returns the
 *     full count.
 *   - Verbose: functions that take time accept a callback receiving one line of progress at a time (NULL for none).
 *     The latest line is also kept for fs_last_message(), for callers that poll from another thread (LabVIEW).
 *   - fs_cancel() stops whatever is running (AI fit, measurement, alignment, calibration): that call fails, an instrument
 *     call once the instrument has stopped (firmware before 9.x can't stop a measurement: it finishes first, then fails).
 *   - RMSE is Film Sense's goodness-of-fit number: the root-mean-square difference between measured and modelled N, C
 *     and S, scaled x1000 (0.222 = an RMS difference of 0.000222). Lower is better.
 *   - Layer numbers: 0 the substrate, 1, 2, ... the films upward (the roughness layer last), -1, -2, ... the backside
 *     films. Parameter keys: "{name}.Layer{n}" (Thickness.Layer1, A.Layer1, Amp.Osc1.Layer2) and model-wide keys
 *     (NonUniformityPct, AngleOffset, ...). fs_model_parameters_json() lists them all.
 */
#ifndef FILMSENSE_H
#define FILMSENSE_H

#include <stdint.h>

#ifdef _WIN32
#  define FS_CALL __cdecl
#  ifdef FILMSENSE_STATIC_DECL
#    define FS_API
#  else
#    define FS_API __declspec(dllimport)
#  endif
#else
#  define FS_CALL
#  define FS_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef int64_t fs_handle;

/* Receives one line of progress (UTF-8, valid only during the call). */
typedef void (FS_CALL *fs_verbose_fn)(const char* line);
/* Receives each live alignment reading: spot offsets x, y, the signal, and 1 when aligned. */
typedef void (FS_CALL *fs_alignment_fn)(double x, double y, double signal, int aligned);
/* Asks the user something (title, message); return 1 to go on, 0 to cancel. */
typedef int (FS_CALL *fs_confirm_fn)(const char* title, const char* message);

/* ---- library ----------------------------------------------------------------------------------------------------- */

/* The SDK and engine versions, e.g. "FilmSense SDK 0.2.0 (engine 1.0.0)". Returns the length. */
FS_API int FS_CALL fs_version(char* buf, int len);
/* Uses a license file for this process without installing it: the path of a .fslic file, or its text. */
FS_API int FS_CALL fs_use_license(const char* path_or_text);
/* Why this thread's last call failed (empty when it succeeded). Returns the length. */
FS_API int FS_CALL fs_last_error(char* buf, int len);
/* The most recent failure in any thread. For callers whose calls may switch threads (LabVIEW). Returns the length. */
FS_API int FS_CALL fs_last_failure(char* buf, int len);
/* The latest progress line of any running operation (fit, AI fit, alignment, calibration). Returns the length. */
FS_API int FS_CALL fs_last_message(char* buf, int len);
/* Stops the running AI fit, measurement, alignment or calibration, and returns at once. The stopped call fails with
   "Cancelled." (a calibration: "cancelled" in its result); an instrument call returns once the instrument has stopped.
   Firmware before 9.x can't stop a measurement: it finishes first, and its data is discarded. (A fit, fs_fit, and a
   connection attempt run to the end.) */
FS_API void FS_CALL fs_cancel(void);
/* Frees a handle (measurement, model, fit result, AI result, instrument: an instrument is disconnected, and a call still
   running on it fails). */
FS_API void FS_CALL fs_release(fs_handle handle);

/* This computer's license. The SDK needs a license on the computer: activate it once with the license key (that needs the
   internet once), or on a computer without internet use a request file (filmsense license offline-request, then
   fs_license_install with the license file from the customer portal). After activation the library never needs the
   internet; while online it checks in with Film Sense at most once a day, in the background. Without a license every
   function except these, fs_version, fs_use_license, fs_last_error, fs_last_failure, fs_last_message, fs_cancel and
   fs_release fails with "FS SDK is not activated on this computer; run filmsense license activate." */
/* Activates this computer with a license key; label is the computer's name in the customer portal (NULL for none).
   Waits up to 30 s. */
FS_API int FS_CALL fs_license_activate(const char* key, const char* label);
/* Checks in with Film Sense now, like `filmsense license checkin` (waits up to 30 s), first sending any deactivation not
   sent yet. Returns 1 when Film Sense answered; 0 when it couldn't be reached (fs_last_error says why; nothing changes). */
FS_API int FS_CALL fs_license_checkin(void);
/* Deactivates this computer's license number_or_null (NULL: the one license this computer holds) and tells Film Sense, so
   its seat is free (waits up to 30 s). Returns 1 when this computer is deactivated and Film Sense has it or will be told
   (fs_last_message says which: if not yet, it is sent the next time the library runs online), and when the deactivation
   is queued but this computer's own steps couldn't be finished yet (fs_last_message says that it isn't finished; those
   steps are finished at the next start); 0 when nothing was deactivated, or when Film Sense refused the deactivation
   for good: the computer is then deactivated here, and fs_last_error holds the final text: upload the deactivation file
   in the customer portal or, when Film Sense couldn't verify it, ask the license manager to remove this computer. */
FS_API int FS_CALL fs_license_deactivate(const char* number_or_null);
/* Installs a license file for this user: the path of a .fslic file (the customer portal's answer to a request file), or
   its text. It must be for this computer. */
FS_API int FS_CALL fs_license_install(const char* path_or_text);
/* This computer's licensing as JSON, the members of `filmsense license status --json`: status, id, licensee, product,
   features, expires (null for no end date), whiteLabel, thisComputer, searched, hardwareId, server, licenses,
   pendingDeactivations, lastCheckin {successUtc, attemptUtc, host, error}, notice {status, message, sinceUtc,
   stopsAfterUtc} (null when there is none) and marker. Returns the length. */
FS_API int FS_CALL fs_license_status_json(char* buf, int len);
/* Stops the background check-in and waits at most 2 s for one in flight. Call it before unloading the library. */
FS_API void FS_CALL fs_shutdown(void);

/* ---- measurements ------------------------------------------------------------------------------------------------ */

/* Opens a measurement file (.fs, Film Sense data). Returns a measurement handle. */
FS_API fs_handle FS_CALL fs_measurement_open(const char* path);
/* Calculates the data a model would give: instrument "FS-8" or "FS-4" (NULL = FS-8), at angle_deg (0 = 65), with
   random noise of this size added to N, C, S (0 = none; 0.001 is typical). Returns a measurement handle. */
FS_API fs_handle FS_CALL fs_measurement_simulate(fs_handle model, const char* instrument, double angle_deg, double noise);
/* Saves a measurement as a Film Sense data file (.fs). */
FS_API int FS_CALL fs_measurement_save(fs_handle measurement, const char* path);
/* How many angles of incidence the measurement has. */
FS_API int FS_CALL fs_measurement_angle_count(fs_handle measurement);
/* The angle of incidence (degrees) of angle_index. */
FS_API double FS_CALL fs_measurement_angle(fs_handle measurement, int angle_index);
/* The data at angle_index: wavelengths (nm) and N, C, S. Returns the number of wavelengths. */
FS_API int FS_CALL fs_measurement_data(fs_handle measurement, int angle_index, double* wavelengths, double* n, double* c,
                                       double* s, int len);

/* ---- models ------------------------------------------------------------------------------------------------------ */

/* A new model: a library substrate ("Si", "Glass", ...; NULL = Si) and nothing on it. Returns a model handle. */
FS_API fs_handle FS_CALL fs_model_create(const char* substrate);
/* One of FS Studio's ready-made models: "Cauchy on Si", "Native Oxide on Si", "Thermal Oxide on Si" or
   "Tauc-Lorentz on Si". Returns a model handle. */
FS_API fs_handle FS_CALL fs_model_prebuilt(const char* name);
/* Opens a model file (FS Studio .mod model, or a Film Sense FS-1 model). Returns a model handle. */
FS_API fs_handle FS_CALL fs_model_load(const char* path);
/* A copy of a model (fit one, keep the other). Returns a model handle. */
FS_API fs_handle FS_CALL fs_model_clone(fs_handle model);
/* A model from FS Studio model JSON (as fs_model_json gives). Returns a model handle. */
FS_API fs_handle FS_CALL fs_model_from_json(const char* json);
/* Saves the model as an FS Studio model file (.mod). */
FS_API int FS_CALL fs_model_save(fs_handle model, const char* path);
/* Saves the model in the Film Sense FS-1 software's format. */
FS_API int FS_CALL fs_model_save_fs1(fs_handle model, const char* path);
/* Saves FS Studio's layer stack diagram of the model as an SVG picture. */
FS_API int FS_CALL fs_model_save_diagram(fs_handle model, const char* svg_path);
/* The model as FS Studio model JSON. Returns the length. */
FS_API int FS_CALL fs_model_json(fs_handle model, char* buf, int len);

/* Adds a film from the material library ("SiO2", "Si3N4", "ITO", ...) on top. Returns its layer number. */
FS_API int FS_CALL fs_model_add_library_layer(fs_handle model, const char* material, double thickness_nm, int fit_thickness);
/* Adds a transparent Cauchy film, n = A + B/lambda^2 (lambda in um), on top; fit = 1 fits A, B and the thickness.
   Returns its layer number. */
FS_API int FS_CALL fs_model_add_cauchy_layer(fs_handle model, double a, double b, double thickness_nm, int fit);
/* Adds a film described in JSON on top. Returns its layer number. Examples:
     {"kind":"library","material":"SiO2"}            {"kind":"file","path":"C:/data/my.txt"}
     {"kind":"cauchy","a":1.9,"b":0.01,"kAmp":0}     {"kind":"cauchyfs","n633":2.0,"nSlope":0.02,"k633":0}
     {"kind":"tauclorentz","einf":1,"amp":100,"en":3.5,"br":1,"eg":1.1}
     {"kind":"oscillators","einf":1,"oscillators":[{"type":"gaussian","amp":1,"en":4,"br":0.5},
                                                   {"type":"drude","ep":9,"br":0.1}]}
     {"kind":"ema","material1":"SiO2","material2":"void","percent2":20}
   Add "name":"..." to name the layer. */
FS_API int FS_CALL fs_model_add_layer_json(fs_handle model, const char* material_json, double thickness_nm, int fit_thickness);
/* Adds surface roughness (50 % void with the top film) on top. Returns its layer number. */
FS_API int FS_CALL fs_model_add_roughness(fs_handle model, double thickness_nm, int fit);
/* Removes a layer (not the substrate). */
FS_API int FS_CALL fs_model_remove_layer(fs_handle model, int layer_number);
/* The number of front layers including the substrate (layer numbers 0 .. count-1). */
FS_API int FS_CALL fs_model_layer_count(fs_handle model);
/* The layers as JSON, top first: [{"number","name","kind","material","thickness","fitThickness","color"}, ...].
   Returns the length. */
FS_API int FS_CALL fs_model_layers_json(fs_handle model, char* buf, int len);

/* Sets a parameter's value ("Thickness.Layer1", "A.Layer1", ...). */
FS_API int FS_CALL fs_model_set(fs_handle model, const char* key, double value);
/* Sets whether a parameter is fitted. */
FS_API int FS_CALL fs_model_set_fit(fs_handle model, const char* key, int fit);
/* A parameter's value (NaN when there is no such parameter). */
FS_API double FS_CALL fs_model_get(fs_handle model, const char* key);
/* Every parameter as JSON: [{"key","name","value","fit","min","max","unit","layer"}, ...]. Returns the length. */
FS_API int FS_CALL fs_model_parameters_json(fs_handle model, char* buf, int len);
/* The model in words, one line per layer. Returns the length. */
FS_API int FS_CALL fs_model_describe(fs_handle model, char* buf, int len);

/* ---- fitting ----------------------------------------------------------------------------------------------------- */

/* The RMSE of the model as it stands against the measurement (no fitting). */
FS_API double FS_CALL fs_rmse(fs_handle model, fs_handle measurement);
/* Fits the model's fitted parameters to the measurement (max_iterations 0 = 100). The model holds the fitted values
   afterwards. verbose receives each iteration ("Iteration 3: RMSE 0.412 (Thickness 102.46, A 1.9871)") or NULL.
   Returns a fit result handle. */
FS_API fs_handle FS_CALL fs_fit(fs_handle model, fs_handle measurement, int max_iterations, fs_verbose_fn verbose);
/* The fit's RMSE. */
FS_API double FS_CALL fs_fit_rmse(fs_handle fit);
/* How many parameters were fitted (m). */
FS_API int FS_CALL fs_fit_parameter_count(fs_handle fit);
/* Fitted parameter i (0 .. m-1): its key into key/key_len, its value and its 90 % error bar (NaN when not determined).
   Returns the key's length. */
FS_API int FS_CALL fs_fit_parameter(fs_handle fit, int index, char* key, int key_len, double* value, double* error);
/* The m x m covariance matrix, row by row, rows and columns in fs_fit_parameter order (error bar = 1.65*sqrt(C[i][i])).
   Pass an array of m*m doubles. Returns m. */
FS_API int FS_CALL fs_fit_covariance(fs_handle fit, double* matrix, int len);
/* The m x m correlation matrix (rho near +-1: the two parameters trade against each other), row by row. Returns m. */
FS_API int FS_CALL fs_fit_correlation(fs_handle fit, double* matrix, int len);
/* Everything about the fit as JSON: rmse, rmseBefore, iterations, stopReason, converged, points, degreesOfFreedom,
   chiSquare, reducedChiSquare, seconds, parameters [{key, value, error, start, unit, atLimit, sensitivity}],
   covariance, correlation. Returns the length. */
FS_API int FS_CALL fs_fit_json(fs_handle fit, char* buf, int len);
/* FS Studio's smooth plot: the model's N, C, S on a 1 nm grid across the measurement's range at angle_index (the
   measured points sit on it when the fit is good). Returns the number of points (about 400). */
FS_API int FS_CALL fs_smooth_curve(fs_handle model, fs_handle measurement, int angle_index, double* wavelengths,
                                   double* n, double* c, double* s, int len);
/* FS Studio's Raw NK Fit: fits the n and k of layer `layer` (the substrate 0, the films 1, 2, ... upward; not the
   roughness layer) at each measured wavelength, with its thickness and everything else in the model held. The layer's
   material becomes the fitted table. With LED data the n and k at the measured wavelengths are fitted against the data
   averaged over each LED's band, started from the layer's own values there; between the measured wavelengths the
   fitted layer is a smooth curve through them. A finely tabulated layer (reference n and k) keeps its own shape
   between them, so a table that already describes the film stays as it is. The model's options (depolarization in the
   fit among them) are used as they are set. Start from a model whose layer is close, such as a fitted dispersion
   model. verbose receives short progress lines, or NULL. Returns an n,k fit result handle. */
FS_API fs_handle FS_CALL fs_fit_nk(fs_handle model, fs_handle measurement, int layer, fs_verbose_fn verbose);
/* The n,k fit's RMSE (after the fit). */
FS_API double FS_CALL fs_nk_fit_rmse(fs_handle nk_fit);
/* The fitted n and k at each measured wavelength (nm). Returns the number of wavelengths. */
FS_API int FS_CALL fs_nk_fit_values(fs_handle nk_fit, double* wavelengths, double* n, double* k, int len);

/* ---- the AI fit -------------------------------------------------------------------------------------------------- */

/* Finds the model for a measurement and returns it fitted (Levenberg-Marquardt). substrate "si", "glass", "sio2", or
   NULL / "auto" to detect it. A few seconds. verbose receives short progress lines and the final result (never
   intermediate results), or NULL. Returns an AI result handle. Not in the 32-bit Windows library (bin/win-x86): the
   AI's network runtime has no 32-bit build, so the call fails with a message there. */
FS_API fs_handle FS_CALL fs_ai_fit(fs_handle measurement, const char* substrate, fs_verbose_fn verbose);
/* The AI fit's fitted model (a new model handle). */
FS_API fs_handle FS_CALL fs_ai_model(fs_handle ai_result);
/* The AI fit's answer as JSON: substrate, structure, thickness, rmse, metalSubstrateSuspected (a warning: the data
   looks like a film on a metal substrate; auto detection only) and otherPossibleSubstrate (another substrate the data
   can't rule out, or null: ask the user, and to fit on it call fs_ai_fit again with that substrate). Returns the length. */
FS_API int FS_CALL fs_ai_json(fs_handle ai_result, char* buf, int len);

/* ---- instruments ------------------------------------------------------------------------------------------------- */

/* Connects to a Film Sense instrument at host (IP address or name). Returns an instrument handle. With firmware 9.10 and
   later this program then controls the instrument (its web page is locked, other programs are refused) until the
   handle is released; while another program controls it, the call fails with the reason in fs_last_error. */
FS_API fs_handle FS_CALL fs_instrument_connect(const char* host);
/* A simulated instrument for trying things without hardware: it measures sample_model (0 = a built-in sample). */
FS_API fs_handle FS_CALL fs_instrument_connect_simulated(fs_handle sample_model);
/* The instrument as JSON: model, serialNumber, firmware, leds, nominalAngle, canAlign, canCalibrate, simulated. */
FS_API int FS_CALL fs_instrument_info_json(fs_handle instrument, char* buf, int len);
/* Measures (acquisition_seconds 0 = the instrument's setting). Returns a measurement handle. */
FS_API fs_handle FS_CALL fs_instrument_measure(fs_handle instrument, double acquisition_seconds);
/* Live alignment until the sample is aligned and steady (X and Y within +-0.02 with signal) or timeout_seconds
   (0 = 120) pass. on_reading receives each reading, or NULL (poll fs_instrument_alignment instead). */
FS_API int FS_CALL fs_instrument_align(fs_handle instrument, double timeout_seconds, fs_alignment_fn on_reading);
/* The latest alignment reading of the running (or last) fs_instrument_align or fs_instrument_calibrate, for polling from
   another thread; each of those calls starts with none. Returns 1 aligned, 0 not aligned, -1 no reading yet (not a
   failure: fs_last_failure keeps its text). */
FS_API int FS_CALL fs_instrument_alignment(fs_handle instrument, double* x, double* y, double* signal);
/* System Calibration, as FS Studio runs it: confirm("Load the calibration wafer", ...) (NULL = go on: you have asked
   already), the alignment, then the calibration (about a minute). verbose receives alignment and progress lines.
   result_json receives {succeeded, cancelled, message, rmse, offSampleRmse, report, error}, also when the call fails:
   error is true when it failed without the calibration's outcome (no license, not connected, busy, connection lost), with
   its error as the message; a cancel is an outcome (cancelled true, error false). Pass a buffer of 65536 bytes: a smaller
   one cuts the JSON (the return value isn't its length). Returns 1 when it succeeded. */
FS_API int FS_CALL fs_instrument_calibrate(fs_handle instrument, fs_confirm_fn confirm, fs_verbose_fn verbose,
                                           char* result_json, int len);

#ifdef __cplusplus
}
#endif

#endif /* FILMSENSE_H */
