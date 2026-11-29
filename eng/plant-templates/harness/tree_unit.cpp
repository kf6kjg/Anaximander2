// Linden plant template generator harness (LGPL-2.1-only; see ../NOTICE).
//
// Compiles the viewer's own LLVOTree code, extracted verbatim from the pinned llvotree.cpp and
// llvotree.h by generate.py into the build directory, and records every appendMesh call that
// genBranchPipeline makes for a tree at rest. The recorded matrices are the viewer's segment and
// leaf-cluster transforms in unit-radius tree space.
#include "harness_stubs.h"

#include <cmath>
#include <cstdio>
#include <stdexcept>

// Class declaration assembled from llvotree.h: TreeSpeciesData, member and static declarations
// and method declarations, verbatim, plus the harness hooks below.
#include "llvotree_class.inc"

// Definitions extracted verbatim from llvotree.cpp: file constants, statics, initClass, the
// species load fragment of processUpdateMessage, updateGeometry, updateMesh, appendMesh
// (renamed appendMeshViewer), genBranchPipeline and calcNumVerts.
#include "llvotree_extract.inc"

LLVOTree::LLVOTree() {
    // Mirrors the viewer constructor's plain state (llvotree.cpp LLVOTree::LLVOTree): species 0,
    // frame count 0, trunk LOD 0. Wind is not sampled: the tree is generated at rest.
    mSpecies = 0;
    mFrameCount = 0;
    mTrunkLOD = 0;
    mDrawable = new LLDrawable();
}

void LLVOTree::appendMesh(LLStrider<LLVector3>& vertices, LLStrider<LLVector3>& normals,
                          LLStrider<LLVector2>& tex_coords, LLStrider<LLColor4U>& colors,
                          LLStrider<U16>& indices, U16& cur_idx, LLMatrix4& matrix, LLMatrix4& norm_mat,
                          S32 vert_start, S32 vert_count, S32 index_count, S32 index_offset) {
    mHarnessRecords.push_back({matrix, vert_start, vert_count});
    appendMeshViewer(vertices, normals, tex_coords, colors, indices, cur_idx, matrix, norm_mat,
                     vert_start, vert_count, index_count, index_offset);
}

namespace {
void fail(const char* message) { throw std::runtime_error(message); }

void printMatrix(FILE* out, const LLMatrix4& m) {
    for (int row = 0; row < 4; ++row) {
        if (m.mMatrix[row][3] != (row == 3 ? 1.f : 0.f)) fail("segment matrix is not affine");
        for (int col = 0; col < 3; ++col) std::fprintf(out, " %.9g", m.mMatrix[row][col]);
    }
}

LLVOTree* makeTree(U8 species, const LLVector3& position) {
    LLVOTree* tree = new LLVOTree();
    tree->mData = new U8[1]{species};
    tree->mHarnessPositionRegion = position;
    // updateMesh: radius = |scale| * 0.05. |(20,0,0)| = 20 exactly and 20 * 0.05f rounds to 1.0f.
    tree->mHarnessScale = LLVector3(20.f, 0.f, 0.f);
    if (tree->getScale().magVec() * 0.05f != 1.f) fail("unit radius is not exact");
    tree->harnessLoadSpecies();
    return tree;
}
} // namespace

void harnessTrees(FILE* out, const std::string& appSettings) {
    gDirUtilp = new LLDir();
    gDirUtilp->mAppSettings = appSettings;
    LLVOTree::initClass();

    std::fprintf(out, "tree_count %d %d\n", (int)LLVOTree::sSpeciesTable.size(), (int)LLVOTree::sMaxTreeSpecies);
    for (const auto& [id, s] : LLVOTree::sSpeciesTable) {
        std::fprintf(out, "species %u %s", id, s->mTextureID.asString().c_str());
        std::fprintf(out, " %.9g %.9g %.9g %.9g %d %.9g %d", s->mBranchLength, s->mDroop, s->mTwist, s->mBranches,
                     (int)s->mDepth, s->mScaleStep, (int)s->mTrunkDepth);
        std::fprintf(out, " %.9g %.9g %.9g %.9g %.9g %.9g %.9g %.9g %.9g %.9g %.9g", s->mLeafScale, s->mTrunkLength,
                     s->mBillboardScale, s->mBillboardRatio, s->mTrunkAspect, s->mBranchAspect, s->mRandomLeafRotate,
                     s->mNoiseScale, s->mNoiseMag, s->mTaper, s->mRepeatTrunkZ);
        std::fprintf(out, " name=%s\n", s->mName.c_str());
    }

    // An unknown species byte resolves through processUpdateMessage's own fallback.
    for (int unknown : {(int)LLVOTree::sMaxTreeSpecies, 255}) {
        LLVOTree* tree = makeTree((U8)unknown, LLVector3::zero);
        std::fprintf(out, "fallback %d %u\n", unknown, (unsigned)tree->mSpecies);
    }

    // Base offset: at prim position zero the root segment's translation is the viewer's
    // "plants tree underground" adjustment in metres (not scaled by radius).
    {
        LLVOTree* tree = makeTree((U8)LLVOTree::sSpeciesTable.begin()->first, LLVector3::zero);
        tree->mTrunkLOD = 1;
        tree->updateGeometry(tree->mDrawable);
        if (tree->mHarnessRecords.empty()) fail("no records");
        const LLMatrix4& m = tree->mHarnessRecords.front().mMatrix;
        std::fprintf(out, "base_offset %.9g %.9g %.9g\n", m.mMatrix[3][0], m.mMatrix[3][1], m.mMatrix[3][2]);
    }

    for (const auto& [id, s] : LLVOTree::sSpeciesTable) {
        // Place the prim at z = 0.1 so the -0.1 m base offset cancels exactly and the recorded
        // transforms are in tree space: origin at the prim position, unit radius, prim rotation identity.
        LLVOTree* tree = makeTree((U8)id, LLVector3(0.f, 0.f, 0.1f));
        if (tree->mSpecies != id) fail("species did not load");
        // LOD 1 is the viewer's 5-slice reference cylinder. Trunk LOD only selects which reference
        // range is copied; it does not change the transforms.
        tree->mTrunkLOD = 1;
        tree->updateGeometry(tree->mDrawable);

        const LLVertexBuffer* ref = tree->mReferenceBuffer.get();
        if (!ref) fail("reference buffer missing");
        const S32 slices = LLVOTree::sLODSlices[tree->mTrunkLOD];
        const S32 offset = LLVOTree::sLODVertexOffset[tree->mTrunkLOD];
        for (S32 ring = 0; ring < slices; ++ring) {
            const S32 v = offset + ring * slices; // angle 0: x is the ring radius, y is 0
            if (ref->mVertices[v].mV[VY] != 0.f) fail("ring vertex 0 is not at angle 0");
            std::fprintf(out, "ring %u %d %.9g %.9g %.9g\n", id, ring, ref->mVertices[v].mV[VZ], ref->mVertices[v].mV[VX],
                         ref->mTexCoords[v].mV[VY]);
        }
        int segments = 0, leaves = 0;
        for (const auto& record : tree->mHarnessRecords) {
            const LLMatrix4& m = record.mMatrix;
            if (record.mVertStart == 0 && record.mVertCount == LEAF_VERTICES) {
                // Derived values for the flat card: the cluster's middle, local (0,0,0.5), which is also
                // its bounding-box centre because the crossed quads are symmetric about it; the azimuth
                // of the cluster's local X axis; and the cluster side, |row 0| = scale * leaf_scale.
                LLVector3 center = LLVector3(0.f, 0.f, 0.5f) * m;
                LLVector3 x(m.mMatrix[0][0], m.mMatrix[0][1], m.mMatrix[0][2]);
                LLVector3 y(m.mMatrix[1][0], m.mMatrix[1][1], m.mMatrix[1][2]);
                F32 horizontal = std::sqrt(x.mV[VX] * x.mV[VX] + x.mV[VY] * x.mV[VY]);
                // A cluster whose X axis is vertical takes its heading from Y, a quarter turn back.
                F32 heading = horizontal > 1e-3f * x.magVec() ? std::atan2(x.mV[VY], x.mV[VX])
                                                              : std::atan2(y.mV[VY], y.mV[VX]) - F_PI_BY_TWO;
                std::fprintf(out, "leaf %u %d", id, leaves++);
                printMatrix(out, m);
                std::fprintf(out, " %.9g %.9g %.9g %.9g %.9g\n", center.mV[VX], center.mV[VY], center.mV[VZ], heading, x.magVec());
            } else if (record.mVertStart == LLVOTree::sLODVertexOffset[tree->mTrunkLOD] &&
                       record.mVertCount == LLVOTree::sLODVertexCount[tree->mTrunkLOD]) {
                LLVector3 x(m.mMatrix[0][0], m.mMatrix[0][1], m.mMatrix[0][2]);
                LLVector3 z(m.mMatrix[2][0], m.mMatrix[2][1], m.mMatrix[2][2]);
                std::fprintf(out, "segment %u %d", id, segments++);
                printMatrix(out, m);
                std::fprintf(out, " %.9g %.9g\n", z.magVec(), x.magVec());
            } else {
                fail("unrecognized appendMesh range");
            }
        }
        std::fprintf(out, "counts %u %d %d\n", id, segments, leaves);
    }
}
