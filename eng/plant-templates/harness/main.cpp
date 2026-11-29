// Linden plant template generator harness (LGPL-2.1-only; see ../NOTICE).
//
// Usage: plant-harness <viewer app_settings directory>
// Writes a line-oriented record of the viewer's tree and grass species tables and tree skeletons
// to standard output. generate.py turns it into the committed species table.
#include <cstdio>
#include <exception>
#include <string>

void harnessTrees(FILE* out, const std::string& appSettings);
void harnessGrass(FILE* out);

int main(int argc, char** argv) {
    if (argc != 2) {
        std::fprintf(stderr, "usage: %s APP_SETTINGS_DIR\n", argv[0]);
        return 2;
    }
    try {
        harnessTrees(stdout, argv[1]);
        harnessGrass(stdout);
    } catch (const std::exception& e) {
        std::fprintf(stderr, "plant-harness: %s\n", e.what());
        return 1;
    }
    return std::fflush(stdout) == 0 ? 0 : 1;
}
