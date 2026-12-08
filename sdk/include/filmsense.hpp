/*
 * filmsense.hpp - C++ classes over the FilmSense C interface (filmsense.h). Header-only, C++17.
 *
 *   #include "filmsense.hpp"
 *   auto data  = fs::Measurement::open("SiNx on Si.fs");
 *   auto ai    = fs::aiFit(data);
 *   auto model = ai.model();
 *   auto fit   = model.fit(data);
 *   for (auto& p : fit.parameters()) std::cout << p.key << " = " << p.value << " +/- " << p.error << "\n";
 *
 * Failures throw fs::Error with the reason. Objects free themselves (move-only).
 */
#ifndef FILMSENSE_HPP
#define FILMSENSE_HPP

#include "filmsense.h"

#include <cmath>
#include <functional>
#include <mutex>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

namespace fs {

/* A FilmSense call failed; what() says why. */
struct Error : std::runtime_error {
    using std::runtime_error::runtime_error;
};

namespace detail {
inline std::string lastError() {
    int n = fs_last_error(nullptr, 0);
    std::string s(n, '\0');
    fs_last_error(s.data(), n + 1);
    return s.empty() ? "The FilmSense call failed." : s;
}
inline fs_handle check(fs_handle h) {
    if (h == 0) throw Error(lastError());
    return h;
}
inline int check(int r) {
    if (r == 0) throw Error(lastError());
    return r;
}
inline double check(double v) {
    if (std::isnan(v)) {
        std::string e = lastError();
        if (e != "The FilmSense call failed.") throw Error(e);
    }
    return v;
}
/* Calls a text-out function twice: for the length, then for the text. */
template <class F>
std::string text(F f) {
    int n = f(nullptr, 0);
    std::string s(n, '\0');
    f(s.data(), n + 1);
    return s;
}
/* The verbose callback in flight: C callbacks can't capture, so it goes through a thread-local slot. */
inline thread_local const std::function<void(const std::string&)>* verboseTarget = nullptr;
inline void FS_CALL verboseTrampoline(const char* line) {
    if (verboseTarget && *verboseTarget) (*verboseTarget)(line);
}
struct VerboseScope {
    explicit VerboseScope(const std::function<void(const std::string&)>& f) { verboseTarget = &f; }
    ~VerboseScope() { verboseTarget = nullptr; }
};
}  // namespace detail

using Verbose = std::function<void(const std::string&)>;

inline std::string version() { return detail::text([](char* b, int n) { return fs_version(b, n); }); }
inline void useLicense(const std::string& pathOrText) { detail::check(fs_use_license(pathOrText.c_str())); }
inline void cancel() { fs_cancel(); }
inline std::string lastMessage() { return detail::text([](char* b, int n) { return fs_last_message(b, n); }); }

/* This computer's license (these work without a license; see filmsense.h). */
inline void licenseActivate(const std::string& key, const std::string& label = "") {
    detail::check(fs_license_activate(key.c_str(), label.empty() ? nullptr : label.c_str()));
}
/* Checks in with Film Sense now (waits up to 30 s); throws fs::Error when Film Sense couldn't be reached. */
inline void licenseCheckin() { detail::check(fs_license_checkin()); }
/* Deactivates this computer's license (empty: the one license it holds); returns whether Film Sense was told. When the
   deactivation is queued but this computer's own steps couldn't be finished, it returns normally with the text saying
   it isn't finished; those steps are finished at the next start. Throws fs::Error when nothing was deactivated, or when
   Film Sense refused the deactivation for good (the computer is then deactivated here, and the error holds the final
   text: upload the deactivation file in the customer portal or, when Film Sense couldn't verify it, ask the license
   manager to remove this computer). */
inline std::string licenseDeactivate(const std::string& number = "") {
    detail::check(fs_license_deactivate(number.empty() ? nullptr : number.c_str()));
    return lastMessage();
}
/* Installs a license file for this user (the customer portal's answer to a request file): its path, or its text. */
inline void licenseInstall(const std::string& pathOrText) { detail::check(fs_license_install(pathOrText.c_str())); }
/* This computer's licensing as JSON (the members of `filmsense license status --json`). */
inline std::string licenseStatusJson() { return detail::text([](char* b, int n) { return fs_license_status_json(b, n); }); }
/* Stops the background check-in, waiting at most 2 s for one in flight. */
inline void shutdown() { fs_shutdown(); }

/* Owns one handle. */
class Handle {
public:
    Handle() = default;
    explicit Handle(fs_handle h) : h_(detail::check(h)) {}
    Handle(Handle&& o) noexcept : h_(std::exchange(o.h_, 0)) {}
    Handle& operator=(Handle&& o) noexcept {
        if (this != &o) { reset(); h_ = std::exchange(o.h_, 0); }
        return *this;
    }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    ~Handle() { reset(); }
    fs_handle handle() const { return h_; }
    void reset() { if (h_) fs_release(std::exchange(h_, 0)); }

protected:
    fs_handle h_ = 0;
};

/* N, C, S at the measured wavelengths (or a smooth curve). */
struct Spectrum {
    std::vector<double> wavelength, n, c, s;
};

class Model;

class Measurement : public Handle {
public:
    using Handle::Handle;
    static Measurement open(const std::string& path) { return Measurement(fs_measurement_open(path.c_str())); }
    static Measurement simulate(const Model& model, const std::string& instrument = "FS-8", double angleDeg = 65,
                                double noise = 0);
    void save(const std::string& path) const { detail::check(fs_measurement_save(h_, path.c_str())); }
    std::vector<double> angles() const {
        std::vector<double> a;
        for (int i = 0, n = fs_measurement_angle_count(h_); i < n; i++) a.push_back(fs_measurement_angle(h_, i));
        return a;
    }
    Spectrum data(int angleIndex = 0) const {
        int n = detail::check(fs_measurement_data(h_, angleIndex, nullptr, nullptr, nullptr, nullptr, 0));
        Spectrum d{std::vector<double>(n), std::vector<double>(n), std::vector<double>(n), std::vector<double>(n)};
        fs_measurement_data(h_, angleIndex, d.wavelength.data(), d.n.data(), d.c.data(), d.s.data(), n);
        return d;
    }
};

struct FittedParameter {
    std::string key;
    double value = NAN, error = NAN;  // error: the 90 % error bar (NaN when not determined)
};

class FitResult : public Handle {
public:
    using Handle::Handle;
    double rmse() const { return fs_fit_rmse(h_); }
    std::vector<FittedParameter> parameters() const {
        std::vector<FittedParameter> list;
        for (int i = 0, m = fs_fit_parameter_count(h_); i < m; i++) {
            FittedParameter p;
            int n = fs_fit_parameter(h_, i, nullptr, 0, &p.value, &p.error);
            p.key.assign(n, '\0');
            fs_fit_parameter(h_, i, p.key.data(), n + 1, nullptr, nullptr);
            list.push_back(p);
        }
        return list;
    }
    /* m x m, row by row, rows and columns in parameters() order. */
    std::vector<double> covariance() const { return matrix(fs_fit_covariance); }
    std::vector<double> correlation() const { return matrix(fs_fit_correlation); }
    /* Everything (iterations, stopReason, chiSquare, ...) as JSON. */
    std::string json() const { return detail::text([&](char* b, int n) { return fs_fit_json(h_, b, n); }); }

private:
    std::vector<double> matrix(int (FS_CALL* f)(fs_handle, double*, int)) const {
        int m = detail::check(f(h_, nullptr, 0));
        std::vector<double> v(static_cast<size_t>(m) * m);
        f(h_, v.data(), static_cast<int>(v.size()));
        return v;
    }
};

/* The fitted n and k at each measured wavelength (nm). */
struct NkValues {
    std::vector<double> wavelength, n, k;
};

class NkFitResult : public Handle {
public:
    using Handle::Handle;
    double rmse() const { return fs_nk_fit_rmse(h_); }
    NkValues values() const {
        int count = detail::check(fs_nk_fit_values(h_, nullptr, nullptr, nullptr, 0));
        NkValues v{std::vector<double>(count), std::vector<double>(count), std::vector<double>(count)};
        fs_nk_fit_values(h_, v.wavelength.data(), v.n.data(), v.k.data(), count);
        return v;
    }
};

class Model : public Handle {
public:
    using Handle::Handle;
    static Model create(const std::string& substrate = "Si") { return Model(fs_model_create(substrate.c_str())); }
    static Model prebuilt(const std::string& name) { return Model(fs_model_prebuilt(name.c_str())); }
    static Model load(const std::string& path) { return Model(fs_model_load(path.c_str())); }
    static Model fromJson(const std::string& json) { return Model(fs_model_from_json(json.c_str())); }
    Model clone() const { return Model(fs_model_clone(h_)); }

    Model& save(const std::string& path) { detail::check(fs_model_save(h_, path.c_str())); return *this; }
    Model& saveFs1(const std::string& path) { detail::check(fs_model_save_fs1(h_, path.c_str())); return *this; }
    Model& saveDiagram(const std::string& svg) { detail::check(fs_model_save_diagram(h_, svg.c_str())); return *this; }
    std::string json() const { return detail::text([&](char* b, int n) { return fs_model_json(h_, b, n); }); }

    /* Each returns the new layer's number. */
    int addLibraryLayer(const std::string& material, double thicknessNm, bool fitThickness = true) {
        return detail::check(fs_model_add_library_layer(h_, material.c_str(), thicknessNm, fitThickness));
    }
    int addCauchyLayer(double a, double b, double thicknessNm, bool fit = true) {
        return detail::check(fs_model_add_cauchy_layer(h_, a, b, thicknessNm, fit));
    }
    int addLayer(const std::string& materialJson, double thicknessNm, bool fitThickness = true) {
        return detail::check(fs_model_add_layer_json(h_, materialJson.c_str(), thicknessNm, fitThickness));
    }
    int addRoughness(double thicknessNm = 2, bool fit = true) { return detail::check(fs_model_add_roughness(h_, thicknessNm, fit)); }
    void removeLayer(int number) { detail::check(fs_model_remove_layer(h_, number)); }
    int layerCount() const { return fs_model_layer_count(h_); }
    std::string layersJson() const { return detail::text([&](char* b, int n) { return fs_model_layers_json(h_, b, n); }); }

    double get(const std::string& key) const { return detail::check(fs_model_get(h_, key.c_str())); }
    void set(const std::string& key, double value) { detail::check(fs_model_set(h_, key.c_str(), value)); }
    void setFit(const std::string& key, bool fit = true) { detail::check(fs_model_set_fit(h_, key.c_str(), fit)); }
    std::string parametersJson() const { return detail::text([&](char* b, int n) { return fs_model_parameters_json(h_, b, n); }); }
    std::string describe() const { return detail::text([&](char* b, int n) { return fs_model_describe(h_, b, n); }); }

    double rmse(const Measurement& data) const { return detail::check(fs_rmse(h_, data.handle())); }
    FitResult fit(const Measurement& data, int maxIterations = 100, const Verbose& verbose = {}) {
        detail::VerboseScope scope(verbose);
        return FitResult(fs_fit(h_, data.handle(), maxIterations, verbose ? detail::verboseTrampoline : nullptr));
    }
    /* FS Studio's Raw NK Fit of layer `layer`: n and k at each measured wavelength, the thickness held. */
    NkFitResult fitNk(const Measurement& data, int layer, const Verbose& verbose = {}) {
        detail::VerboseScope scope(verbose);
        return NkFitResult(fs_fit_nk(h_, data.handle(), layer, verbose ? detail::verboseTrampoline : nullptr));
    }
    Spectrum smoothCurve(const Measurement& data, int angleIndex = 0) const {
        int n = detail::check(fs_smooth_curve(h_, data.handle(), angleIndex, nullptr, nullptr, nullptr, nullptr, 0));
        Spectrum d{std::vector<double>(n), std::vector<double>(n), std::vector<double>(n), std::vector<double>(n)};
        fs_smooth_curve(h_, data.handle(), angleIndex, d.wavelength.data(), d.n.data(), d.c.data(), d.s.data(), n);
        return d;
    }
};

inline Measurement Measurement::simulate(const Model& model, const std::string& instrument, double angleDeg, double noise) {
    return Measurement(fs_measurement_simulate(model.handle(), instrument.c_str(), angleDeg, noise));
}

class AiResult : public Handle {
public:
    using Handle::Handle;
    Model model() const { return Model(fs_ai_model(h_)); }
    /* substrate, structure, thickness, rmse, metalSubstrateSuspected, otherPossibleSubstrate. */
    std::string json() const { return detail::text([&](char* b, int n) { return fs_ai_json(h_, b, n); }); }
};

/* substrate "si", "glass", "sio2" or "auto". verbose receives short progress lines and the final result (on the
   calling thread, one at a time). One AI fit runs at a time (calls from several threads wait for each other). */
inline AiResult aiFit(const Measurement& data, const std::string& substrate = "auto", const Verbose& verbose = {}) {
    // a C callback has no context pointer: the target lives in a guarded static for the call
    static std::mutex busy;
    static const Verbose* target = nullptr;
    std::lock_guard<std::mutex> lock(busy);
    target = &verbose;
    auto cb = [](const char* line) { if (target && *target) (*target)(line); };
    fs_handle h = fs_ai_fit(data.handle(), substrate.c_str(), verbose ? static_cast<fs_verbose_fn>(cb) : nullptr);
    target = nullptr;
    return AiResult(h);
}

class Instrument : public Handle {
public:
    using Handle::Handle;
    static Instrument connect(const std::string& host) { return Instrument(fs_instrument_connect(host.c_str())); }
    static Instrument connectSimulated(const Model* sample = nullptr) {
        return Instrument(fs_instrument_connect_simulated(sample ? sample->handle() : 0));
    }
    std::string infoJson() const { return detail::text([&](char* b, int n) { return fs_instrument_info_json(h_, b, n); }); }
    Measurement measure(double acquisitionSeconds = 0) { return Measurement(fs_instrument_measure(h_, acquisitionSeconds)); }
    /* Blocks until aligned and steady; onReading(x, y, signal, aligned) for each reading (a plain function). */
    void align(fs_alignment_fn onReading = nullptr, double timeoutSeconds = 120) {
        detail::check(fs_instrument_align(h_, timeoutSeconds, onReading));
    }
    /* System Calibration; returns the result JSON (throws when it did not succeed). */
    std::string calibrate(fs_confirm_fn confirm = nullptr, fs_verbose_fn verbose = nullptr) {
        std::string json(1 << 16, '\0');
        int ok = fs_instrument_calibrate(h_, confirm, verbose, json.data(), static_cast<int>(json.size()));
        json.resize(json.find('\0'));
        if (!ok) throw Error(detail::lastError());
        return json;
    }
};

}  // namespace fs

#endif /* FILMSENSE_HPP */
