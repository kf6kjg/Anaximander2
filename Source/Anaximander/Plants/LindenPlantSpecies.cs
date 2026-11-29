using System;
using System.Collections.Generic;
using LibreMetaverse;

namespace Anaximander.Plants;

/// <summary>
/// One segment of a tree skeleton: the viewer's transform of its unit reference cylinder, in unit-radius tree
/// space (see <see cref="TreeSpeciesRecord"/>). Points map row-vector style: <c>p' = p.X*Row0 + p.Y*Row1 + p.Z*Row2 +
/// Origin</c>. The cylinder's local Z runs from the segment base (local 0) to its tip (local 1).
/// </summary>
internal readonly record struct TreeSegment(Vector3 Row0, Vector3 Row1, Vector3 Row2, Vector3 Origin, float Length, float Width) {
    /// <summary>Tip of the segment: local (0, 0, 1).</summary>
    internal Vector3 Tip => Origin + Row2;
}

/// <summary>
/// One leaf cluster at a branch tip. The frame is the viewer's cluster transform (its crossed quads span local x and
/// y -0.5..0.5 and z 0..1). <see cref="Center"/> is the cluster middle, local (0, 0, 0.5), which is also the centre
/// of its bounds; <see cref="Heading"/> is the azimuth (radians, counterclockwise from +X) of the frame's local X
/// axis; <see cref="Side"/> is the cluster size, scale x leaf_scale.
/// </summary>
internal readonly record struct LeafCluster(Vector3 Row0, Vector3 Row1, Vector3 Row2, Vector3 Origin, Vector3 Center, float Heading, float Side);

/// <summary>
/// A tree species from the committed <see cref="LindenPlantTable"/>, which the separately licensed generator in
/// eng/plant-templates produced by running the pinned viewer's own trees.xml parsing and genBranchPipeline at rest.
/// Values are the viewer's parsed values (integer fields as the viewer truncates them).
///
/// Tree space: origin at the prim position, prim rotation not applied, unit radius. It already contains the
/// viewer's 90 degree turn about Z. A plant is placed as <c>world = position + rotation * (radius * p) +
/// (0, 0, BaseOffsetZ)</c> with <c>radius = |prim scale| * 0.05</c>.
/// </summary>
internal sealed class TreeSpeciesRecord {
    internal const int SegmentStride = 14, LeafStride = 17, RingStride = 3;
    private readonly float[] _rings, _segments, _leaves;

    internal TreeSpeciesRecord(int species, string name, string textureId, float branchLength, float droop, float twist,
            float branches, int depth, float scaleStep, int trunkDepth, float leafScale, float trunkLength,
            float billboardScale, float billboardRatio, float trunkAspect, float branchAspect, float randomLeafRotate,
            float noiseScale, float noiseMag, float taper, float repeatTrunkZ, float[] rings, float[] segments, float[] leaves) {
        if (rings.Length % RingStride != 0 || segments.Length % SegmentStride != 0 || leaves.Length % LeafStride != 0)
            throw new ArgumentException("Malformed species table.");
        Species = species; Name = name; Texture = new UUID(textureId);
        BranchLength = branchLength; Droop = droop; Twist = twist; Branches = branches; Depth = depth;
        ScaleStep = scaleStep; TrunkDepth = trunkDepth; LeafScale = leafScale; TrunkLength = trunkLength;
        BillboardScale = billboardScale; BillboardRatio = billboardRatio; TrunkAspect = trunkAspect;
        BranchAspect = branchAspect; RandomLeafRotate = randomLeafRotate; NoiseScale = noiseScale; NoiseMag = noiseMag;
        Taper = taper; RepeatTrunkZ = repeatTrunkZ;
        _rings = rings; _segments = segments; _leaves = leaves;
    }

    internal int Species { get; }
    internal string Name { get; }
    /// <summary>The species texture (a viewer library asset); the prim's own texture entry is ignored.</summary>
    internal UUID Texture { get; }
    internal float BranchLength { get; }
    internal float Droop { get; }
    internal float Twist { get; }
    internal float Branches { get; }
    internal int Depth { get; }
    internal float ScaleStep { get; }
    internal int TrunkDepth { get; }
    internal float LeafScale { get; }
    internal float TrunkLength { get; }
    internal float BillboardScale { get; }
    internal float BillboardRatio { get; }
    internal float TrunkAspect { get; }
    internal float BranchAspect { get; }
    internal float RandomLeafRotate { get; }
    internal float NoiseScale { get; }
    internal float NoiseMag { get; }
    internal float Taper { get; }
    /// <summary>Bark texture repeats along a segment (the reference rings' V already include it).</summary>
    internal float RepeatTrunkZ { get; }

    internal int RingCount => _rings.Length / RingStride;
    internal int SegmentCount => _segments.Length / SegmentStride;
    internal int LeafCount => _leaves.Length / LeafStride;

    /// <summary>
    /// Ring <paramref name="i"/> of the viewer's 5-slice reference cylinder without noise, bottom to top: local Z,
    /// radius as a fraction of the segment width, and the native (bottom-origin) bark texture V. The first and last
    /// rings are the peaked end caps (radius 0).
    /// </summary>
    internal (float Z, float Radius, float NativeV) GetRing(int i) {
        ArgumentOutOfRangeException.ThrowIfNegative(i); ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(i, RingCount);
        int o = i * RingStride;
        return (_rings[o], _rings[o + 1], _rings[o + 2]);
    }

    internal TreeSegment GetSegment(int i) {
        ArgumentOutOfRangeException.ThrowIfNegative(i); ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(i, SegmentCount);
        int o = i * SegmentStride;
        return new TreeSegment(Row(_segments, o), Row(_segments, o + 3), Row(_segments, o + 6), Row(_segments, o + 9),
            _segments[o + 12], _segments[o + 13]);
    }

    internal LeafCluster GetLeaf(int i) {
        ArgumentOutOfRangeException.ThrowIfNegative(i); ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(i, LeafCount);
        int o = i * LeafStride;
        return new LeafCluster(Row(_leaves, o), Row(_leaves, o + 3), Row(_leaves, o + 6), Row(_leaves, o + 9),
            Row(_leaves, o + 12), _leaves[o + 15], _leaves[o + 16]);
    }

    private static Vector3 Row(float[] values, int offset) => new(values[offset], values[offset + 1], values[offset + 2]);
}

/// <summary>A grass species from the committed table: the viewer's grass.xml as parsed by the viewer.</summary>
internal sealed record GrassSpeciesRecord(int Species, string Name, string TextureId, float BladeSizeX, float BladeSizeY) {
    internal UUID Texture => new(TextureId);
}

internal static partial class LindenPlantTable {
    /// <summary>The tree species for a prim's species byte (<c>primshapes.State</c>), or null when it is not defined.</summary>
    internal static TreeSpeciesRecord FindTree(int species) => ById.Trees.GetValueOrDefault(species);

    /// <summary>The grass species for a prim's species byte, or null when it is not defined.</summary>
    internal static GrassSpeciesRecord FindGrass(int species) => ById.Grasses.GetValueOrDefault(species);

    /// <summary>
    /// The species the viewer draws for a species byte: an undefined value falls back to the lowest defined species
    /// (llvotree.cpp processUpdateMessage; the generator ran that fallback and recorded its result).
    /// </summary>
    internal static TreeSpeciesRecord ResolveTree(int species) => FindTree(species) ?? ById.Trees[UnknownTreeSpeciesFallback];

    /// <summary>As <see cref="ResolveTree"/> for grass (llvograss.cpp updateSpecies: the first entry of its sorted map).</summary>
    internal static GrassSpeciesRecord ResolveGrass(int species) => FindGrass(species) ?? ById.Grasses[UnknownGrassSpeciesFallback];

    // A nested holder so the indexes initialize only after the generated arrays in the other partial file.
    private static class ById {
        internal static readonly Dictionary<int, TreeSpeciesRecord> Trees = Index(LindenPlantTable.Trees, t => t.Species);
        internal static readonly Dictionary<int, GrassSpeciesRecord> Grasses = Index(LindenPlantTable.Grasses, g => g.Species);

        private static Dictionary<int, T> Index<T>(T[] items, Func<T, int> key) {
            var index = new Dictionary<int, T>();
            foreach (var item in items) index.Add(key(item), item);
            return index;
        }
    }
}
