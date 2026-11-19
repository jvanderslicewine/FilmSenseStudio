// FilmSense SDK C++ example 2: Measurement.
//   • connect to an instrument (or the simulated one)
//   • live alignment: the readings as the stage is adjusted
//   • System Calibration as one action, with its prompt
//   • measure, then the AI fit analyses it at once; save the data and the model
//
//   measurement                  (the simulated instrument)
//   measurement 192.168.1.50     (your instrument's address)
//   measurement 192.168.1.50 calibrate
#include "filmsense.hpp"

#include <cstdio>
#include <filesystem>
#include <iostream>
#include <string>

namespace fsys = std::filesystem;

static void FS_CALL showReading(double x, double y, double signal, int aligned) {
    std::printf("\r  X %+.3f   Y %+.3f   signal %5.1f   %s      ", x, y, signal, aligned ? "aligned" : "adjust the stage");
    std::fflush(stdout);
}

static int FS_CALL askUser(const char* title, const char* message) {
    std::printf("\n%s\n%s\nPress Enter to go on, or type c and Enter to cancel: ", title, message);
    std::string answer;
    std::getline(std::cin, answer);
    return answer == "c" ? 0 : 1;
}

static void FS_CALL showProgress(const char* line) { std::printf("\n  %s", line); }

int main(int argc, char** argv) {
    const fsys::path output = fsys::absolute(argv[0]).parent_path() / "output";
    fsys::create_directories(output);
    try {
        auto instrument = argc > 1 ? fs::Instrument::connect(argv[1]) : fs::Instrument::connectSimulated();
        std::cout << "Connected: " << instrument.infoJson() << "\n";

        if (argc > 2 && std::string(argv[2]) == "calibrate") {
            std::cout << "System Calibration\n";
            std::cout << "\n" << instrument.calibrate(askUser, showProgress) << "\n";
        }

        std::cout << "Alignment (place the sample, adjust the stage):\n";
        instrument.align(showReading, 120);
        std::cout << "\n";

        auto data = instrument.measure();
        data.save((output / "measurement.fs").string());
        std::cout << "Measured; saved measurement.fs\n";

        auto ai = fs::aiFit(data, "auto");
        auto model = ai.model();
        std::cout << "\n" << model.describe();
        model.save((output / "measurement_model.mod").string());
        std::cout << "Saved measurement_model.mod in " << output.string() << "\n";
        return 0;
    } catch (const fs::Error& e) {
        std::cerr << "\nFilmSense: " << e.what() << "\n";
        return 1;
    }
}
