// Linden plant template generator harness (LGPL-2.1-only; see ../NOTICE).
//
// Compiles the viewer's own LLVOGrass::initClass, extracted verbatim from the pinned llvograss.cpp
// by generate.py, and prints the parsed species table and the file's blade constants. The blade
// layout that initClass draws with ll_frand is not recorded: it is unseeded in the viewer, and the
// harness's ll_frand is a constant (see harness_stubs.cpp).
#include "harness_stubs.h"

#include <cstdio>

#include "llvograss_class.inc"
#include "llvograss_extract.inc"

void harnessGrass(FILE* out) {
    LLVOGrass::initClass();
    std::fprintf(out, "grass_count %d %d\n", (int)LLVOGrass::sSpeciesTable.size(), (int)LLVOGrass::sMaxGrassSpecies);
    for (const auto& [id, s] : LLVOGrass::sSpeciesTable)
        std::fprintf(out, "grass %u %s %.9g %.9g name=%s\n", id, s->mTextureID.asString().c_str(), s->mBladeSizeX, s->mBladeSizeY,
                     s->mName.c_str());
    std::fprintf(out, "grass_constants %d %.9g %.9g %.9g\n", (int)GRASS_MAX_BLADES, GRASS_BLADE_BASE, GRASS_BLADE_HEIGHT,
                 GRASS_DISTRIBUTION_SD);
}
