// Linden plant template generator harness (LGPL-2.1-only; see ../NOTICE).
//
// Link-time stand-ins for viewer services outside the compiled sources. None of them affects a
// recorded number: they log, notify, fetch textures or draw random grass layouts.
#include "harness_stubs.h"

#include <cstdio>
#include <stdexcept>

LLDir* gDirUtilp = nullptr;

LLViewerFetchedTexture* LLViewerTextureManager::getFetchedTexture(const LLUUID&, FTextureType, bool, S32, S32) {
    static LLViewerFetchedTexture texture;
    return &texture;
}

void LLNotificationsUtil::add(const std::string& name, const LLSD&) {
    // The viewer shows ErrorUndefinedTrees / ErrorUndefinedGrasses for a gap in the species ids.
    throw std::runtime_error("viewer notification " + name + ": species table has undefined ids");
}

// Grass initClass draws its blade layout from the unseeded viewer RNG. That layout is discarded.
F32 ll_frand() { return 0.5f; }
F32 ll_frand(F32 val) { return 0.5f * val; }

// Logging: every viewer message goes to standard error; LL_ERRS still crashes through the macro.
namespace LLError {
CallSite::CallSite(ELevel level, const char* file, int line, const std::type_info& class_info, const char* function,
                   bool print_once, const char** tags, size_t tag_count)
    : mLevel(level), mFile(file), mLine(line), mClassInfo(class_info), mFunction(function), mTags(tags),
      mTagCount(tag_count), mPrintOnce(print_once), mLevelString(""), mCached(true), mShouldLog(true) {}
CallSite::~CallSite() = default;
bool Log::shouldLog(CallSite&) { return true; }
void Log::flush(const std::ostringstream& out, const CallSite& site) {
    std::fprintf(stderr, "viewer log (level %d) %s: %s\n", (int)site.mLevel, site.mFunction, out.str().c_str());
}
} // namespace LLError

// llxmltree parseFile opens the settings file through LLFile.
LLFILE* LLFile::fopen(const std::filesystem::path& file_path, const fopen_flags_t* accessmode, int) {
    return std::fopen(file_path.c_str(), accessmode);
}

// LLSD only carries the arguments of the undefined-species notification above.
LLSD::LLSD() : impl(nullptr) { throw std::runtime_error("species table has undefined ids"); }
LLSD::~LLSD() {}
LLSD& LLSD::operator[](std::string_view) { throw std::runtime_error("LLSD is not available in the harness"); }
void LLSD::assign(const std::string&) { throw std::runtime_error("LLSD is not available in the harness"); }
