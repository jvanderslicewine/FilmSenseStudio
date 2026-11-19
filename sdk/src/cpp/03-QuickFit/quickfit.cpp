// FilmSense SDK C++ example 3: Quick fit.
//   • build a model in code, layer by layer
//   • fit it and print the values, error bars and the fit statistics (covariance and correlation matrices)
//   • save the model and its layer stack diagram
//
//   quickfit                     (the sample, data/SiNx on Si.fs)
//   quickfit my-sample.fs
#include "filmsense.hpp"

#include <cstdio>
#include <filesystem>
#include <iostream>

namespace fsys = std::filesystem;

int main(int argc, char** argv) {
    const fsys::path here = fsys::absolute(argv[0]).parent_path();
    const fsys::path output = here / "output";
    fsys::create_directories(output);
    try {
        auto data = fs::Measurement::open(argc > 1 ? argv[1] : (here / "data" / "SiNx on Si.fs").string());

        // 1. The model: silicon, its native oxide (fixed), a Cauchy film (thickness, A and B fitted).
        //    For an unknown or thick film, start from the AI fit instead: auto model = fs::aiFit(data).model();
        auto model = fs::Model::create("Si");
        model.addLibraryLayer("SiO2 (Native - Herzinger)", 1.5, false);
        model.addLayer(R"({"kind":"cauchy","a":1.9,"b":0.01,"name":"SiNx"})", 100);
        std::cout << model.describe() << "\n";

        // 2. Fit.
        double before = model.rmse(data);
        auto fit = model.fit(data);
        auto params = fit.parameters();
        std::printf("RMSE %.3f -> %.3f\n", before, fit.rmse());
        for (auto& p : params) std::printf("  %-18s %12.6g +/- %.3g\n", p.key.c_str(), p.value, p.error);

        // 3. The statistics: m x m matrices, row by row, rows and columns in the order of params.
        auto print = [&](const char* title, const std::vector<double>& m, const char* fmt) {
            std::printf("%s:\n%20s", title, "");
            for (auto& p : params) std::printf("%18s", p.key.c_str());
            for (size_t i = 0; i < params.size(); i++) {
                std::printf("\n  %-18s", params[i].key.c_str());
                for (size_t j = 0; j < params.size(); j++) std::printf(fmt, m[i * params.size() + j]);
            }
            std::printf("\n");
        };
        print("Covariance", fit.covariance(), "%18.3e");
        print("Correlation", fit.correlation(), "%18.3f");
        std::cout << "All statistics as JSON:\n" << fit.json() << "\n";

        // 4. Save.
        model.save((output / "quickfit.mod").string()).saveDiagram((output / "quickfit.svg").string());
        std::cout << "Saved quickfit.mod and quickfit.svg in " << output.string() << "\n";
        return 0;
    } catch (const fs::Error& e) {
        std::cerr << "FilmSense: " << e.what() << "\n";
        return 1;
    }
}
