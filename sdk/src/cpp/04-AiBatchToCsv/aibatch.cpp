// FilmSense SDK C++ example 4: AI fit every measurement in a folder and write the results to a CSV file.
//
//   aibatch                      (the sample folder; the AI detects the substrate)
//   aibatch D:\Wafers glass      (or name it: si, glass, sio2)
#include "filmsense.hpp"

#include <algorithm>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <vector>

namespace fsys = std::filesystem;

// a field of the AI result's JSON (enough for these flat string and number fields)
static std::string field(const std::string& json, const std::string& name) {
    auto at = json.find("\"" + name + "\"");
    if (at == std::string::npos) return "";
    at = json.find(':', at) + 1;
    while (json[at] == ' ') at++;
    if (json[at] == '"') return json.substr(at + 1, json.find('"', at + 1) - at - 1);
    return json.substr(at, json.find_first_of(",\r\n}", at) - at);
}

int main(int argc, char** argv) {
    const fsys::path here = fsys::absolute(argv[0]).parent_path();
    const fsys::path folder = argc > 1 ? fsys::path(argv[1]) : here / "data";
    const std::string substrate = argc > 2 ? argv[2] : "auto";
    const fsys::path output = here / "output";
    fsys::create_directories(output);

    std::vector<fsys::path> files;
    for (auto& e : fsys::directory_iterator(folder))
        if (e.path().extension() == ".fs" || e.path().extension() == ".txt") files.push_back(e.path());
    std::sort(files.begin(), files.end());

    std::ofstream csv(output / "results.csv");
    // files made from SDK results keep the credit (the stamp the SDK writes into its own files)
    const std::string version = fs::version();
    csv << "# Powered by Film Sense (" << version.substr(0, version.find(" (")) << ")\n";
    // two notes: the data looks like a film on a metal substrate; another substrate the data can't rule out (ask)
    csv << "file,substrate,structure,thickness,rmse,metal_substrate_suspected,other_possible_substrate\n";
    for (auto& file : files) {
        try {
            auto data = fs::Measurement::open(file.string());
            auto json = fs::aiFit(data, substrate).json();
            char rmse[32];
            std::snprintf(rmse, sizeof rmse, "%.3f", std::stod(field(json, "rmse")));
            std::cout << file.filename().string() << ": " << field(json, "structure") << ", " << field(json, "thickness")
                      << " on " << field(json, "substrate") << ", RMSE " << rmse << "\n";
            std::string other = field(json, "otherPossibleSubstrate");
            if (other == "null") other.clear();
            csv << "\"" << file.filename().string() << "\",\"" << field(json, "substrate") << "\",\"" << field(json, "structure")
                << "\",\"" << field(json, "thickness") << "\"," << rmse << "," << field(json, "metalSubstrateSuspected")
                << ",\"" << other << "\"\n";
        } catch (const fs::Error& e) {
            std::cout << file.filename().string() << ": " << e.what() << "\n";
        }
    }
    std::cout << "Wrote results.csv in " << output.string() << "\n";
    return 0;
}
