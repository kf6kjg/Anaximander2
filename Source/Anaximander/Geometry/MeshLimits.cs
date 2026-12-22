using System;
using System.Threading;

namespace Anaximander.Geometry;

/// <summary>Why a mesh asset was not turned into geometry. Everything except <see cref="Ok"/> omits the prim.</summary>
internal enum MeshStatus {
    Ok,
    /// <summary>The asset or a block exceeds a size limit.</summary>
    TooLarge,
    /// <summary>The header is not a binary LLSD map.</summary>
    BadHeader,
    /// <summary>No usable <c>high_lod</c> descriptor. Lower levels are never substituted.</summary>
    NoHighLod,
    /// <summary>The descriptor offset/size are not a block inside the asset.</summary>
    BadDescriptor,
    /// <summary>The selected block is not a complete, finite zlib stream (or exceeds the inflate bound).</summary>
    BadCompression,
    /// <summary>The inflated block is not the expected bounded binary LLSD.</summary>
    BadBlock,
    /// <summary>A configured processing limit was exceeded (nesting, counts, vertices, operation budget).</summary>
    LimitExceeded,
    /// <summary>Valid but unsupported content (unusable domain, unsupported version).</summary>
    Unsupported,
    /// <summary>Geometry buffers, domains or indices are inconsistent.</summary>
    Invalid,
    /// <summary>A face's skin weights do not cover its vertices. Only a parse that asks for weights meets it.</summary>
    BadWeights,
}

/// <summary>Stage names reported to <see cref="MeshLimits.Checkpoint"/> at every cancellation check.</summary>
internal enum MeshStage { Header, Inflate, Llsd, Decode, Index, Cleanup, Simplify, Skin, Weights, Animation }

/// <summary>Rejection of a mesh asset by the parser or simplifier. Carries the status only; never a partial result.</summary>
internal sealed class MeshRejectedException(MeshStatus status, string message) : Exception(message) {
    internal MeshStatus Status { get; } = status;
}

/// <summary>
/// One immutable set of mesh processing limits (ADRs 0024 to 0030).
/// The defaults are the contract maxima; tests may inject
/// smaller values with <c>with</c>, and <see cref="Validate"/> rejects anything larger than the defaults, except the output
/// budget, which <see cref="Unlimited"/> raises to the input bounds (ADR 0091).
/// A failed limit means omission and never a success cache entry.
/// </summary>
internal sealed record MeshLimits {
    internal const int MiB = 1024 * 1024;

    // Input sizes.
    public int MaxAssetBytes { get; init; } = 16 * MiB;
    public int MaxCompressedBlockBytes { get; init; } = 8 * MiB;
    public int MaxHeaderBytes { get; init; } = 64 * 1024;
    public int MaxInflatedBytes { get; init; } = 16 * MiB;
    /// <summary>Largest single read from the inflater, so cancellation and the bound are observed between chunks.</summary>
    public int InflateChunkBytes { get; init; } = 32 * 1024;

    // Binary LLSD.
    public int MaxLlsdDepth { get; init; } = 16;
    public int MaxLlsdValues { get; init; } = 4096;
    public int MaxMapEntries { get; init; } = 64;
    public int MaxKeyBytes { get; init; } = 128;
    public int MaxSkippedStringBytes { get; init; } = 4096;

    // Geometry input.
    public int MaxFaceSlots { get; init; } = 8;
    public int MaxVerticesPerFace { get; init; } = 65536;
    public int MaxTotalVertices { get; init; } = 131072;
    public int MaxTotalTriangles { get; init; } = 131072;
    public int MaxTotalIndices { get; init; } = 393216;

    // Geometry output (one simplified mesh).
    public int MaxOutputVertices { get; init; } = 16384;
    public int MaxOutputTriangles { get; init; } = 8192;

    // An animated object's mesh, drawn on its skeleton (ADR 0092). A collapse that is exact at rest is not once the mesh bends, so it is drawn as it is stored, and its
    // output budget is the input bound in both detail modes; a tile's share of asset triangles still applies.
    public int MaxPosedVertices { get; init; } = 131072;
    public int MaxPosedTriangles { get; init; } = 131072;

    // Skin block. A joint is one byte of a weight and 0xFF ends the list, so a mesh names at most 255; each has a name and at most two matrices of 16 numbers.
    public int MaxSkinCompressedBytes { get; init; } = 1 * MiB;
    public int MaxSkinInflatedBytes { get; init; } = 1 * MiB;
    public int MaxSkinLlsdValues { get; init; } = 16384;
    public int MaxSkinJoints { get; init; } = 255;
    public int MaxJointNameBytes { get; init; } = 128;

    // Keyframe animation: the viewer's own bound on joints, and sizes no uploader passes.
    public int MaxAnimationBytes { get; init; } = 4 * MiB;
    public int MaxAnimationJoints { get; init; } = 216;
    public int MaxAnimationStringBytes { get; init; } = 256;

    // Simplifier work.
    public int MaxCandidatePops { get; init; } = 524288;
    public long MaxPredicateSteps { get; init; } = 16_777_216;
    public int MaxLocalFan { get; init; } = 64;

    // Domains. The viewer normalizes mesh positions to the unit box, so a domain outside this is not an
    // exporter-format mesh; it is rejected rather than turned into huge bounds.
    public double MaxPositionExtent { get; init; } = 0.5001;
    public double MaxTexCoordExtent { get; init; } = 4096;

    /// <summary>Test seam: called with the stage and a running counter at every cancellation check, before the check.</summary>
    internal Action<MeshStage, int> Checkpoint { get; init; }

    internal static readonly MeshLimits Default = new();

    /// <summary>
    /// The limits without an output budget (ADR 0091): a mesh is kept however many triangles it has after exact simplification, up to what the
    /// parser itself accepts. Every input bound, which guards against malformed and hostile assets, is <see cref="Default"/>'s.
    /// </summary>
    internal static readonly MeshLimits Unlimited = new() { MaxOutputVertices = Default.MaxTotalVertices, MaxOutputTriangles = Default.MaxTotalTriangles };

    /// <summary>
    /// Whether a simplified mesh is within <see cref="Default"/>'s output budget. Only such a mesh goes to the processed store, whose format is
    /// bounded by it, so the store holds the same values in both detail modes.
    /// </summary>
    internal static bool WithinStoredBounds(GeometryMesh mesh) =>
        mesh.Vertices.Length <= Default.MaxOutputVertices && mesh.Triangles.Length <= Default.MaxOutputTriangles;

    /// <summary>The codec limits that bound one simplified mesh, for durable payloads.</summary>
    internal GeometryLimits GeometryLimits => new(MaxOutputVertices, MaxOutputTriangles, MaxFaceSlots - 1, 1f);

    /// <summary>Throws when any limit is not positive or exceeds the contract maximum (for the output budget, the parser's input bounds).</summary>
    internal MeshLimits Validate() {
        var max = Default;
        static void Check(string name, long value, long maximum) {
            if (value < 1 || value > maximum) throw new ArgumentOutOfRangeException(name, value, "Mesh limits must be positive and at most the contract maximum.");
        }
        Check(nameof(MaxAssetBytes), MaxAssetBytes, max.MaxAssetBytes);
        Check(nameof(MaxCompressedBlockBytes), MaxCompressedBlockBytes, max.MaxCompressedBlockBytes);
        Check(nameof(MaxHeaderBytes), MaxHeaderBytes, max.MaxHeaderBytes);
        Check(nameof(MaxInflatedBytes), MaxInflatedBytes, max.MaxInflatedBytes);
        Check(nameof(InflateChunkBytes), InflateChunkBytes, max.InflateChunkBytes);
        Check(nameof(MaxLlsdDepth), MaxLlsdDepth, max.MaxLlsdDepth);
        Check(nameof(MaxLlsdValues), MaxLlsdValues, max.MaxLlsdValues);
        Check(nameof(MaxMapEntries), MaxMapEntries, max.MaxMapEntries);
        Check(nameof(MaxKeyBytes), MaxKeyBytes, max.MaxKeyBytes);
        Check(nameof(MaxSkippedStringBytes), MaxSkippedStringBytes, max.MaxSkippedStringBytes);
        Check(nameof(MaxFaceSlots), MaxFaceSlots, max.MaxFaceSlots);
        Check(nameof(MaxVerticesPerFace), MaxVerticesPerFace, max.MaxVerticesPerFace);
        Check(nameof(MaxTotalVertices), MaxTotalVertices, max.MaxTotalVertices);
        Check(nameof(MaxTotalTriangles), MaxTotalTriangles, max.MaxTotalTriangles);
        Check(nameof(MaxTotalIndices), MaxTotalIndices, max.MaxTotalIndices);
        Check(nameof(MaxOutputVertices), MaxOutputVertices, max.MaxTotalVertices);
        Check(nameof(MaxOutputTriangles), MaxOutputTriangles, max.MaxTotalTriangles);
        Check(nameof(MaxPosedVertices), MaxPosedVertices, max.MaxPosedVertices);
        Check(nameof(MaxPosedTriangles), MaxPosedTriangles, max.MaxPosedTriangles);
        Check(nameof(MaxSkinCompressedBytes), MaxSkinCompressedBytes, max.MaxSkinCompressedBytes);
        Check(nameof(MaxSkinInflatedBytes), MaxSkinInflatedBytes, max.MaxSkinInflatedBytes);
        Check(nameof(MaxSkinLlsdValues), MaxSkinLlsdValues, max.MaxSkinLlsdValues);
        Check(nameof(MaxSkinJoints), MaxSkinJoints, max.MaxSkinJoints);
        Check(nameof(MaxJointNameBytes), MaxJointNameBytes, max.MaxJointNameBytes);
        Check(nameof(MaxAnimationBytes), MaxAnimationBytes, max.MaxAnimationBytes);
        Check(nameof(MaxAnimationJoints), MaxAnimationJoints, max.MaxAnimationJoints);
        Check(nameof(MaxAnimationStringBytes), MaxAnimationStringBytes, max.MaxAnimationStringBytes);
        Check(nameof(MaxCandidatePops), MaxCandidatePops, max.MaxCandidatePops);
        Check(nameof(MaxPredicateSteps), MaxPredicateSteps, max.MaxPredicateSteps);
        Check(nameof(MaxLocalFan), MaxLocalFan, max.MaxLocalFan);
        if (!(MaxPositionExtent > 0 && MaxPositionExtent <= max.MaxPositionExtent)) throw new ArgumentOutOfRangeException(nameof(MaxPositionExtent));
        if (!(MaxTexCoordExtent > 0 && MaxTexCoordExtent <= max.MaxTexCoordExtent)) throw new ArgumentOutOfRangeException(nameof(MaxTexCoordExtent));
        return this;
    }
}

/// <summary>Cancellation plus the test checkpoint, passed through every bounded loop of the mesh pipeline.</summary>
internal readonly struct MeshWork {
    private readonly CancellationToken _token;
    private readonly Action<MeshStage, int> _checkpoint;

    internal MeshWork(CancellationToken token, Action<MeshStage, int> checkpoint) { _token = token; _checkpoint = checkpoint; }

    /// <summary>Observes the checkpoint (which a test may use to cancel) and then throws if cancellation was requested.</summary>
    internal void Check(MeshStage stage, int counter) {
        _checkpoint?.Invoke(stage, counter);
        _token.ThrowIfCancellationRequested();
    }
}
