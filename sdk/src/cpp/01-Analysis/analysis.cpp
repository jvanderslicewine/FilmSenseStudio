// FilmSense SDK C++ example 1: Analysis.
//   • open a measurement
//   • the AI fit finds the model (returned fitted)
//   • fit, with each iteration shown; the values, error bars and the correlation matrix
//   • FS Studio's smooth plot as a CSV (the model on a 1 nm grid, the data at the LEDs)
//   • save the model (FS Studio and FS-1 formats) and its layer stack diagram
//
//   analysis                    (the sample, data/SiNx on Si.fs)
//   analysis my-sample.fs
#include "filmsense.hpp"

#include <cstdio>
#include <filesystem>
#include <fstream>
#include <iostream>

namespace fsys = std::filesystem;

int main(int argc, char** argv) {
    const fsys::path here = fsys::absolute(argv[0]).parent_path();
    const fsys::path output = here / "output";
    fsys::create_directories(output);
    try {
        std::cout << fs::version() << "\n\n";
        auto data = fs::Measurement::open(argc > 1 ? argv[1] : (here / "data" / "SiNx on Si.fs").string());

        // 1. The AI fit: it detects the substrate and returns the fitted model (Levenberg-Marquardt).
        auto ai = fs::aiFit(data, "auto");
        std::cout << "AI result: " << ai.json() << "\n";   // substrate, structure, thickness, rmse (+ two notes)

        // 2. Fit the AI's model once more, showing each iteration (it is already fitted: this shows the statistics).
        auto model = ai.model();
        std::cout << model.describe() << "\n";
        auto fit = model.fit(data, 100, [](const std::string& line) { std::cout << "  Fit  | " << line << "\n"; });

        auto params = fit.parameters();
        std::printf("\nRMSE %.3f\n", fit.rmse());
        for (auto& p : params) std::printf("  %-18s %12.6g +/- %.3g\n", p.key.c_str(), p.value, p.error);

        auto rho = fit.correlation();  // m x m, row by row, in the order of params
        std::printf("Correlation:\n%20s", "");
        for (auto& p : params) std::printf("%18s", p.key.c_str());
        for (size_t i = 0; i < params.size(); i++) {
            std::printf("\n  %-18s", params[i].key.c_str());
            for (size_t j = 0; j < params.size(); j++) std::printf("%18.3f", rho[i * params.size() + j]);
        }
        std::printf("\n");

        // 3. The smooth plot, as FS Studio draws it: the model as a smooth curve, the data as points.
        auto curve = model.smoothCurve(data);
        auto points = data.data();
        std::ofstream csv(output / "smooth_plot.csv");
        csv << "wavelength_nm,N_model,C_model,S_model\n";
        for (size_t i = 0; i < curve.wavelength.size(); i++)
            csv << curve.wavelength[i] << "," << curve.n[i] << "," << curve.c[i] << "," << curve.s[i] << "\n";
        std::ofstream pts(output / "data_points.csv");
        pts << "wavelength_nm,N,C,S\n";
        for (size_t i = 0; i < points.wavelength.size(); i++)
            pts << points.wavelength[i] << "," << points.n[i] << "," << points.c[i] << "," << points.s[i] << "\n";

        // 4. Save the model and its picture.
        model.save((output / "model.mod").string())
             .saveFs1((output / "model_fs1.txt").string())
             .saveDiagram((output / "model.svg").string());
        std::cout << "Saved smooth_plot.csv, data_points.csv, model.mod, model_fs1.txt and model.svg in " << output.string() << "\n";
        return 0;
    } catch (const fs::Error& e) {
        std::cerr << "FilmSense: " << e.what() << "\n";
        return 1;
    }
}
