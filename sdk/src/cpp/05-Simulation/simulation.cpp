// FilmSense SDK C++ example 5: Simulation.
//   • simulate an FS-8 measurement from a model (with instrument-like noise) and save it as a .fs file
//   • see how strongly the data responds to a parameter, and whether a fit can recover the model
//   • make a series of data files (for example to test your own software)
//
//   simulation
#include "filmsense.hpp"

#include <cstdio>
#include <filesystem>
#include <iostream>

namespace fsys = std::filesystem;

int main(int argc, char** argv) {
    const fsys::path output = fsys::absolute(argv[0]).parent_path() / "output";
    fsys::create_directories(output);
    try {
        // 1. A model: a 50 nm absorbing film (one Tauc-Lorentz oscillator) on silicon.
        auto model = fs::Model::create("Si");
        model.addLibraryLayer("SiO2 (Native - Herzinger)", 1.5, false);
        int film = model.addLayer(R"({"kind":"tauclorentz","einf":1.5,"amp":60,"en":4.5,"br":1.8,"eg":2.2,"name":"a-SiC"})", 50);
        std::cout << model.describe() << "\n";
        const std::string thickness = "Thickness.Layer" + std::to_string(film);

        // 2. An FS-8 measurement at 65 degrees, with noise like the instrument's, saved for FS Studio.
        auto data = fs::Measurement::simulate(model, "FS-8", 65, 0.001);
        data.save((output / "simulated.fs").string());
        std::printf("Saved simulated.fs: RMSE of the true model on it %.2f (the noise)\n", model.rmse(data));

        // 3. How strongly does the data see the thickness? The RMSE with the thickness off by a little.
        std::printf("Thickness off by:\n");
        for (double dd : {0.1, 0.3, 1.0, 3.0}) {
            auto off = model.clone();
            off.set(thickness, model.get(thickness) + dd);
            std::printf("  %4.1f nm -> RMSE %6.2f\n", dd, off.rmse(data));
        }

        // 4. Can a fit recover the model from a wrong start? Compare with the truth (the error bars say how well).
        auto start = model.clone();
        start.set(thickness, 60);
        auto fit = start.fit(data);
        std::printf("Fit from a wrong start: RMSE %.2f\n", fit.rmse());
        for (auto& p : fit.parameters())
            std::printf("  %-18s truth %9.5g   fitted %9.5g +/- %.2g\n", p.key.c_str(), model.get(p.key), p.value, p.error);

        // 5. A thickness series, one file each.
        for (double d : {20.0, 50.0, 100.0, 200.0}) {
            auto m = model.clone();
            m.set(thickness, d);
            fs::Measurement::simulate(m, "FS-8", 65, 0.001).save((output / ("film_" + std::to_string(int(d)) + "nm.fs")).string());
        }
        std::cout << "Saved simulated.fs and film_20nm.fs ... film_200nm.fs in " << output.string() << "\n";
        return 0;
    } catch (const fs::Error& e) {
        std::cerr << "FilmSense: " << e.what() << "\n";
        return 1;
    }
}
