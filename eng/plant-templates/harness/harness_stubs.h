// Linden plant template generator harness (LGPL-2.1-only; see ../NOTICE).
//
// Minimal stand-ins for the viewer classes that the extracted llvotree.cpp and llvograss.cpp
// functions touch but whose behavior does not reach the recorded output: drawables, faces,
// vertex buffers, textures, notifications and the settings directory. Everything that does
// reach the output (XML parsing, string conversion, matrices, quaternions, the recursion and
// the reference geometry) is the viewer's own code, compiled unmodified from the pinned checkout.
#pragma once

#include "linden_common.h"

#include <map>
#include <string>
#include <vector>

#include "llstrider.h"
#include "lluuid.h"
#include "llrand.h"
#include "m4math.h"
#include "llquaternion.h"
#include "v2math.h"
#include "v3math.h"
#include "v4math.h"
#include "v4coloru.h"
#include "llsd.h"
#include "llxmltree.h"

#include "glm/mat4x4.hpp"
#include "glm/matrix.hpp"
#include "glm/gtc/type_ptr.hpp"

#define LL_PROFILE_ZONE_SCOPED

// Intrusive pointer with the few operations the extracted code uses (isNull, ->, assignment).
template <class T> class LLPointer {
public:
    LLPointer() = default;
    LLPointer(T* p) : mPointer(p) {}
    LLPointer& operator=(T* p) { mPointer = p; return *this; }
    T* operator->() const { return mPointer; }
    T* get() const { return mPointer; }
    bool isNull() const { return mPointer == nullptr; }
    bool notNull() const { return mPointer != nullptr; }
private:
    T* mPointer = nullptr; // harness objects live until process exit
};

// Vertex buffer backed by plain vectors so the reference geometry and the generated mesh can be read back.
class LLVertexBuffer {
public:
    explicit LLVertexBuffer(U32 /*typemask*/) {}
    bool allocateBuffer(S32 vertices, S32 indices) {
        mVertices.assign(vertices, LLVector3::zero); mNormals.assign(vertices, LLVector3::zero);
        mTexCoords.assign(vertices, LLVector2::zero); mColors.assign(vertices, LLColor4U::white);
        mIndices.assign(indices, 0);
        return true;
    }
    bool getVertexStrider(LLStrider<LLVector3>& s) { s = mVertices.data(); return true; }
    bool getNormalStrider(LLStrider<LLVector3>& s) { s = mNormals.data(); return true; }
    bool getTexCoord0Strider(LLStrider<LLVector2>& s) { s = mTexCoords.data(); return true; }
    bool getColorStrider(LLStrider<LLColor4U>& s) { s = mColors.data(); return true; }
    bool getIndexStrider(LLStrider<U16>& s) { s = mIndices.data(); return true; }
    void unmapBuffer() {}
    U8* getMappedData() { return reinterpret_cast<U8*>(mVertices.data()); }
    U8* getMappedIndices() { return reinterpret_cast<U8*>(mIndices.data()); }
    S32 getSize() const { return 0; }
    S32 getIndicesSize() const { return 0; }

    std::vector<LLVector3> mVertices, mNormals;
    std::vector<LLVector2> mTexCoords;
    std::vector<LLColor4U> mColors;
    std::vector<U16> mIndices;
};

class LLFace {
public:
    LLVertexBuffer* getVertexBuffer() const { return mVertexBuffer; }
    void setVertexBuffer(LLVertexBuffer* buffer) { mVertexBuffer = buffer; }
    void setSize(S32, S32) {}
    LLVector3 mCenterAgent, mCenterLocal;
private:
    LLVertexBuffer* mVertexBuffer = nullptr;
};

class LLDrawable {
public:
    LLFace* getFace(S32 index) { return index == 0 ? &mFace : nullptr; }
private:
    LLFace mFace;
};

struct LLDrawPoolTree { enum { VERTEX_DATA_MASK = 0 }; };

// Texture lookups only fetch the species texture by UUID; the harness records the UUID from the species table.
class LLViewerFetchedTexture {
public:
    void setMaxVirtualSizeResetInterval(S32) {}
};
enum FTextureType { FTT_DEFAULT = 0 };
struct LLGLTexture { enum { BOOST_NONE = 0 }; };
struct LLViewerTexture { enum { LOD_TEXTURE = 0 }; };
struct LLViewerTextureManager {
    static LLViewerFetchedTexture* getFetchedTexture(const LLUUID&, FTextureType, bool, S32, S32);
};

// Settings directory: initClass asks for app_settings/<name>; the harness answers from the pinned checkout.
enum ELLPath { LL_PATH_APP_SETTINGS = 1 };
class LLDir {
public:
    std::string getExpandedFilename(ELLPath, const std::string& filename) const { return mAppSettings + "/" + filename; }
    std::string mAppSettings;
};
extern LLDir* gDirUtilp;

// The viewer reports undefined species ids through a notification. The harness fails instead.
struct LLNotificationsUtil {
    static void add(const std::string& name, const LLSD& args);
};

// Wind and radius noise are dropped (Brief 05): the reference cylinder is built without turbulence.
inline F32 turbulence3(F32* /*v*/, F32 /*freq*/) { return 0.f; }

// Object state the extracted functions read. Position is chosen by the driver; see main.cpp.
class LLViewerObject {
public:
    const LLVector3& getPositionRegion() const { return mHarnessPositionRegion; }
    LLVector3 getPositionAgent() const { return mHarnessPositionRegion; }
    const LLQuaternion& getRotation() const { return mHarnessRotation; }
    const LLVector3& getScale() const { return mHarnessScale; }

    LLDrawable* mDrawable = nullptr;
    U8* mData = nullptr;
    LLVector3 mHarnessPositionRegion;
    LLQuaternion mHarnessRotation;
    LLVector3 mHarnessScale;
};

class LLAlphaObject : public LLViewerObject {};
