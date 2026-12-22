using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;

namespace Anaximander.Geometry;

/// <summary>
/// One decoded face slot of a mesh's HIGH level of detail, kept as the encoded 16-bit samples so the simplifier can
/// decide equality and planarity exactly. Domains are the finite, ordered, bounded <c>Min</c>/<c>Max</c> triples/pairs.
/// </summary>
internal sealed class MeshFaceData(int ordinal, int vertexCount, ushort[] position, ushort[] normal, ushort[] texCoord,
        ushort[] indices, double[] positionMin, double[] positionMax, double[] texMin, double[] texMax, SkinWeights skinWeights = null) {
    /// <summary>Position in the asset's face array: the texture-entry face index. Empty slots keep their ordinal.</summary>
    internal int Ordinal { get; } = ordinal;
    internal int VertexCount { get; } = vertexCount;
    /// <summary>3 samples per vertex.</summary>
    internal ushort[] Position { get; } = position;
    /// <summary>3 samples per vertex, or null when the asset has no normals.</summary>
    internal ushort[] Normal { get; } = normal;
    /// <summary>2 samples per vertex (native bottom-origin U, V), or null when the asset has no UVs.</summary>
    internal ushort[] TexCoord { get; } = texCoord;
    /// <summary>3 indices per triangle, each below <see cref="VertexCount"/>.</summary>
    internal ushort[] Indices { get; } = indices;
    internal double[] PositionMin { get; } = positionMin;
    internal double[] PositionMax { get; } = positionMax;
    internal double[] TexMin { get; } = texMin;
    internal double[] TexMax { get; } = texMax;
    /// <summary>The joints each vertex follows, when the parse asked for them and the face has them; else null.</summary>
    internal SkinWeights SkinWeights { get; } = skinWeights;
}

/// <summary>Four joints and weights a vertex (ADR 0092): indices into the skin's joint list, weights that sum to 1, unused ones 0.</summary>
/// <param name="Mainly">Four joints a vertex as the asset names them, not brought within the list, where the vertex counts for the joint's box (<see cref="Rig.Main"/>); else 0xFF.</param>
internal sealed record SkinWeights(byte[] Joints, float[] Weights, byte[] Mainly) {
    internal const byte None = 0xFF;
    /// <summary>
    /// Whether a stored weight, clamped but not yet divided by its vertex's sum, makes the vertex count for the joint's box: over a fifth, in the viewer's single precision
    /// with the joint's number added and taken off again (<c>LLSkinningUtil::updateRiggingInfo</c>).
    /// </summary>
    internal static bool CountsForBox(byte joint, float weight) { float packed = joint + weight; return packed - joint > 0.2f; }
}

/// <summary>The validated high LOD of one mesh asset: one entry per array slot, null for an empty (<c>NoGeometry</c>) slot.</summary>
internal sealed class ParsedMesh(ImmutableArray<MeshFaceData> slots, int vertices, int triangles) {
    internal ImmutableArray<MeshFaceData> Slots { get; } = slots;
    internal int TotalVertices { get; } = vertices;
    internal int TotalTriangles { get; } = triangles;
}

internal readonly record struct MeshParseResult(MeshStatus Status, string Detail, ParsedMesh Mesh) {
    internal bool Ok => Status == MeshStatus.Ok;
}

/// <summary>
/// Bounded reader for the HIGH level of detail of an uploaded mesh asset (asset type 49), following the pinned
/// Firestorm <c>LLMeshRepoThread::headerReceived</c> / <c>LLVolume::unpackVolumeFaces</c> / <c>LLUZipHelper::unzip_llsd</c>
/// and Halcyon's <c>SceneObjectPartMeshCost</c> (see docs/evidence/mesh-and-material-limits.md). The asset is a
/// binary LLSD header map whose end is the offset origin, then zlib blocks. Only <c>high_lod</c> is read; it is never
/// replaced by another level. The selected block must be a complete zlib stream; trailing bytes after the end of the
/// stream, and after the closing array delimiter, are ignored exactly as the viewer ignores them.
/// Never returns a partial mesh: any invalid, unsupported, over-limit or inconsistent input yields a failed result.
/// Cancellation is checked inside every loop and throws <see cref="OperationCanceledException"/>.
/// </summary>
internal static class MeshAssetParser {
    private const int MaxVersion = 999; // viewer MAX_MESH_VERSION (llmeshrepository.cpp 382)

    internal static MeshParseResult Parse(byte[] asset, MeshLimits limits, System.Threading.CancellationToken cancellationToken) =>
        Parse(asset, limits, cancellationToken, null);

    /// <remarks>
    /// The skin and weights of a rigged mesh are passed over: outside an animated object the viewer draws it as an ordinary mesh (ADR 0092).
    /// </remarks>
    /// <param name="onInflateChunk">Test seam: bytes produced by each inflater read.</param>
    internal static MeshParseResult Parse(byte[] asset, MeshLimits limits, System.Threading.CancellationToken cancellationToken, Action<int> onInflateChunk) {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        var work = new MeshWork(cancellationToken, limits.Checkpoint);
        work.Check(MeshStage.Header, 0);
        if (asset == null || asset.Length == 0) return Fail(MeshStatus.BadHeader, "Empty asset.");
        if (asset.Length > limits.MaxAssetBytes) return Fail(MeshStatus.TooLarge, "Asset exceeds the input limit.");
        byte[] inflated = null;
        try {
            var (high, _) = ReadHeader(asset, limits, work);
            int length;
            (inflated, length) = Inflate(asset, high.Offset, high.Length, limits, work, onInflateChunk);
            return new MeshParseResult(MeshStatus.Ok, null, ReadFaces(inflated, length, limits, work));
        }
        catch (MeshRejectedException rejected) { return Fail(rejected.Status, rejected.Message); }
        finally { if (inflated != null) ArrayPool<byte>.Shared.Return(inflated); }
    }

    /// <summary>
    /// A mesh of an animated object with its skin (ADR 0092), within the same bounds. The skin block is judged as the viewer judges it
    /// (<c>LLMeshRepoThread::skinInfoReceived</c>, <c>LLVOVolume::notifySkinInfoUnavailable</c>): without one, or with one that cannot be fetched, inflated or read, the
    /// mesh is not rigged. A skin that reads but makes no sense is damaged. A mesh the ordinary path refuses is reported as not rigged, for that path to refuse and name.
    /// </summary>
    internal static RiggedMeshResult ParseRigged(byte[] asset, MeshLimits limits, System.Threading.CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        var work = new MeshWork(cancellationToken, limits.Checkpoint);
        work.Check(MeshStage.Header, 0);
        if (asset == null || asset.Length == 0 || asset.Length > limits.MaxAssetBytes) return RiggedMeshResult.NotRigged(null);
        Blob high, skinBlock;
        try {
            (high, var declared) = ReadHeader(asset, limits, work);
            if (declared == null) return RiggedMeshResult.NotRigged(null);
            skinBlock = declared.Value;
        }
        catch (MeshRejectedException) { return RiggedMeshResult.NotRigged(null); }
        if (skinBlock.Offset < 0 || skinBlock.Length > asset.Length - skinBlock.Offset) return RiggedMeshResult.NotRigged("its skin block lies outside the asset");

        MeshSkin skin;
        byte[] inflated = null;
        try {
            if (skinBlock.Length > limits.MaxSkinCompressedBytes) throw Reject(MeshStatus.TooLarge, "the skin block exceeds its limit");
            int length;
            (inflated, length) = Inflate(asset, skinBlock.Offset, skinBlock.Length, limits with { MaxInflatedBytes = limits.MaxSkinInflatedBytes }, work);
            skin = MeshSkin.Read(inflated, length, limits, work);
        }
        catch (MeshRejectedException rejected) when (rejected.Status is MeshStatus.BadCompression or MeshStatus.BadBlock) {
            return RiggedMeshResult.NotRigged($"its skin block cannot be read ({rejected.Message})");
        }
        catch (MeshRejectedException rejected) { return RiggedMeshResult.Damaged(rejected.Message); }
        finally { if (inflated != null) { ArrayPool<byte>.Shared.Return(inflated); inflated = null; } }

        try {
            int length;
            (inflated, length) = Inflate(asset, high.Offset, high.Length, limits, work);
            var mesh = ReadFaces(inflated, length, limits, work, skin.JointCount);
            return mesh.TotalTriangles > limits.MaxPosedTriangles || mesh.TotalVertices > limits.MaxPosedVertices
                ? RiggedMeshResult.Damaged("the mesh exceeds the output budget of a posed mesh") : RiggedMeshResult.Rigged(RiggedMesh.Build(mesh, skin, work));
        }
        catch (MeshRejectedException rejected) when (rejected.Status == MeshStatus.BadWeights) { return RiggedMeshResult.Damaged(rejected.Message); }
        catch (MeshRejectedException) { return RiggedMeshResult.NotRigged(null); }
        finally { if (inflated != null) ArrayPool<byte>.Shared.Return(inflated); }
    }

    private static MeshParseResult Fail(MeshStatus status, string detail) => new(status, detail, null);

    private static MeshRejectedException Reject(MeshStatus status, string message) => new(status, message);

    // ---- Header -----------------------------------------------------------------------------------------------

    /// <summary>
    /// The absolute offset and size of the compressed high LOD block, checked against the asset, and of the skin block, which is not (its offset is -1 when it starts past
    /// the asset's end); null when the header declares no skin.
    /// </summary>
    private static (Blob High, Blob? Skin) ReadHeader(byte[] asset, MeshLimits limits, MeshWork work) {
        int end = Math.Min(asset.Length, limits.MaxHeaderBytes);
        var reader = new MeshLlsdReader(asset, 0, end, limits, work, MeshStage.Header);
        try {
            reader.SkipMarker();
            if (reader.PeekToken() != '{') throw Reject(MeshStatus.BadHeader, "The asset does not start with a binary LLSD map.");
            bool haveHigh = false;
            int offset = 0, size = 0, skinOffset = -1, skinSize = 0;
            reader.ScanMap(key => {
                if (key.SequenceEqual("high_lod"u8)) {
                    haveHigh = true; bool haveOffset = false, haveSize = false;
                    try {
                        reader.ScanMap(inner => {
                            if (inner.SequenceEqual("offset"u8)) { offset = reader.ReadInt32(); haveOffset = true; return true; }
                            if (inner.SequenceEqual("size"u8)) { size = reader.ReadInt32(); haveSize = true; return true; }
                            return false;
                        });
                    }
                    catch (MeshRejectedException e) when (e.Status == MeshStatus.BadBlock) { throw Reject(MeshStatus.BadDescriptor, "high_lod is not a descriptor map of integers."); }
                    if (!haveOffset || !haveSize) throw Reject(MeshStatus.BadDescriptor, "high_lod needs integer offset and size.");
                    return true;
                }
                if (key.SequenceEqual("skin"u8)) {
                    if (reader.PeekToken() != '{') return false;
                    reader.ScanMap(inner => {
                        if (reader.PeekToken() != 'i') return false;
                        if (inner.SequenceEqual("offset"u8)) { skinOffset = reader.ReadInt32(); return true; }
                        if (inner.SequenceEqual("size"u8)) { skinSize = reader.ReadInt32(); return true; }
                        return false;
                    });
                    return true;
                }
                if (key.SequenceEqual("version"u8)) {
                    if (reader.PeekToken() != 'i') return false;
                    if (reader.ReadInt32() > MaxVersion) throw Reject(MeshStatus.Unsupported, "Unsupported mesh version.");
                    return true;
                }
                return false;
            });
            if (!haveHigh) throw Reject(MeshStatus.NoHighLod, "The asset has no high_lod block.");
            // The offset origin is the exact position after the closing delimiter: no whitespace is skipped.
            long origin = reader.Position;
            if (offset < 0 || size <= 0) throw Reject(MeshStatus.BadDescriptor, "Descriptor offset/size out of range.");
            long start = origin + offset;
            if (start > asset.Length || size > asset.Length - start) throw Reject(MeshStatus.BadDescriptor, "Descriptor extends beyond the asset.");
            if (size > limits.MaxCompressedBlockBytes) throw Reject(MeshStatus.TooLarge, "The compressed block exceeds its limit.");
            // The viewer asks for a skin only when the header gives it an offset and a size (LLMeshRepoThread::headerReceived).
            Blob? skin = skinOffset >= 0 && skinSize > 0 ? new Blob(origin + skinOffset <= asset.Length ? (int)(origin + skinOffset) : -1, skinSize) : null;
            return (new Blob((int)start, size), skin);
        }
        catch (MeshRejectedException e) when (e.Status == MeshStatus.BadBlock) {
            throw Reject(MeshStatus.BadHeader, e.Message);
        }
    }

    // ---- Strict zlib ------------------------------------------------------------------------------------------

    /// <summary>
    /// Finite seekable input for exactly one block. A nonempty read at its physical end throws instead of returning 0,
    /// so a zlib stream that is cut anywhere before its final checksum fails rather than ending early. (A plain
    /// <c>ZLibStream</c> over a truncated block can return every byte and report a normal end.) The pinned viewer's
    /// <c>unzip_llsd</c> likewise fails unless zlib returns <c>Z_STREAM_END</c>.
    /// </summary>
    private sealed class FiniteInput(byte[] data, int start, int length) : Stream {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = checked((int)value); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) {
            if (buffer.IsEmpty) return 0;
            if (_position >= length) throw new EndOfStreamException("The compressed block ended before the zlib stream did.");
            int n = Math.Min(buffer.Length, length - _position);
            data.AsSpan(start + _position, n).CopyTo(buffer);
            _position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) {
            long target = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => length + offset };
            if (target < 0 || target > length) throw new IOException("Seek outside the block.");
            _position = (int)target;
            return target;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Inflates one complete zlib stream into a rented buffer of at most <see cref="MeshLimits.MaxInflatedBytes"/>.
    /// Reads are bounded chunks with a cancellation check before each, so a bomb is rejected inside the inflater after
    /// producing at most one chunk past the bound. The caller returns the buffer to <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    internal static (byte[] Buffer, int Length) Inflate(byte[] source, int offset, int count, MeshLimits limits, MeshWork work, Action<int> onChunk = null) {
        int cap = limits.MaxInflatedBytes;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(cap, Math.Max(4096L, Math.Min(count * 4L, 1 << 20))));
        int total = 0;
        try {
            using var input = new FiniteInput(source, offset, count);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
            byte[] probe = null;
            while (true) {
                work.Check(MeshStage.Inflate, total);
                if (total == cap) {
                    // Full at the bound: any further byte is over the limit; a clean end here is still valid.
                    probe ??= new byte[1];
                    if (zlib.Read(probe, 0, 1) == 0) break;
                    throw Reject(MeshStatus.TooLarge, "The inflated block exceeds its limit.");
                }
                if (total == buffer.Length) {
                    int grown = (int)Math.Min(cap, Math.Max(buffer.Length * 2L, 4096L));
                    var bigger = ArrayPool<byte>.Shared.Rent(grown);
                    Buffer.BlockCopy(buffer, 0, bigger, 0, total);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }
                int room = (int)Math.Min(Math.Min(buffer.Length, cap) - total, limits.InflateChunkBytes);
                int n = zlib.Read(buffer, total, room);
                if (n == 0) break;
                total += n;
                onChunk?.Invoke(n);
            }
            return (buffer, total);
        }
        catch (InvalidDataException) { ArrayPool<byte>.Shared.Return(buffer); throw Reject(MeshStatus.BadCompression, "The block is not a valid zlib stream."); }
        catch (EndOfStreamException) { ArrayPool<byte>.Shared.Return(buffer); throw Reject(MeshStatus.BadCompression, "The zlib stream is incomplete."); }
        catch (IOException) { ArrayPool<byte>.Shared.Return(buffer); throw Reject(MeshStatus.BadCompression, "The zlib stream cannot be read."); }
        catch { ArrayPool<byte>.Shared.Return(buffer); throw; }
    }

    // ---- Faces ------------------------------------------------------------------------------------------------

    private readonly record struct Blob(int Offset, int Length);

    private static Blob ReadBlob(MeshLlsdReader reader) {
        var (offset, length) = reader.ReadBinary();
        return new Blob(offset, length);
    }

    private sealed class Slot {
        internal bool NoGeometry;
        internal Blob? Position, Normal, TexCoord, Triangles, Weights;
        internal double[] PositionMin, PositionMax, TexMin, TexMax;
    }

    /// <param name="joints">The joints of the mesh's skin, to read each face's weights against; null passes the weights over.</param>
    private static ParsedMesh ReadFaces(byte[] data, int length, MeshLimits limits, MeshWork work, int? joints = null) {
        var reader = new MeshLlsdReader(data, 0, length, limits, work, MeshStage.Llsd);
        reader.SkipMarker();
        if (reader.PeekToken() != '[') throw Reject(MeshStatus.BadBlock, "The block is not an LLSD array.");
        var slots = new List<MeshFaceData>();
        int vertices = 0, triangles = 0, indices = 0;
        int count = reader.ScanArray(limits.MaxFaceSlots, i => {
            var slot = new Slot();
            reader.ScanMap(key => ReadSlotEntry(reader, key, slot));
            slots.Add(DecodeSlot(data, slot, i, limits, work, joints, ref vertices, ref triangles, ref indices));
        });
        if (count == 0) throw Reject(MeshStatus.BadBlock, "The mesh has no face slots.");
        // Bytes after the array's closing delimiter are ignored, as the viewer does.
        if (slots.TrueForAll(slot => slot == null)) throw Reject(MeshStatus.Invalid, "The mesh has no geometry.");
        return new ParsedMesh([.. slots], vertices, triangles);
    }

    private static bool ReadSlotEntry(MeshLlsdReader reader, ReadOnlySpan<byte> key, Slot slot) {
        if (key.SequenceEqual("NoGeometry"u8)) { slot.NoGeometry = true; return false; } // presence, not value (llvolume.cpp 2423)
        if (key.SequenceEqual("Position"u8)) { slot.Position = ReadBlob(reader); return true; }
        if (key.SequenceEqual("Normal"u8)) { slot.Normal = ReadBlob(reader); return true; }
        if (key.SequenceEqual("TexCoord0"u8)) { slot.TexCoord = ReadBlob(reader); return true; }
        if (key.SequenceEqual("TriangleList"u8)) { slot.Triangles = ReadBlob(reader); return true; }
        if (key.SequenceEqual("Weights"u8)) { slot.Weights = ReadBlob(reader); return true; }
        if (key.SequenceEqual("PositionDomain"u8)) { (slot.PositionMin, slot.PositionMax) = ReadDomain(reader, 3); return true; }
        if (key.SequenceEqual("TexCoord0Domain"u8)) { (slot.TexMin, slot.TexMax) = ReadDomain(reader, 2); return true; }
        return false; // TexCoord1, tangents and unknown metadata are bounded-skipped
    }

    private static (double[] Min, double[] Max) ReadDomain(MeshLlsdReader reader, int components) {
        double[] min = null, max = null;
        reader.ScanMap(key => {
            double[] target;
            if (key.SequenceEqual("Min"u8)) target = min = new double[components];
            else if (key.SequenceEqual("Max"u8)) target = max = new double[components];
            else return false;
            int n = reader.ScanArray(16, i => { double value = reader.ReadNumber(); if (i < components) target[i] = value; });
            if (n != components) throw Reject(MeshStatus.Invalid, "A domain needs exactly the expected components.");
            return true;
        });
        if (min == null || max == null) throw Reject(MeshStatus.Invalid, "A domain needs Min and Max.");
        for (int i = 0; i < components; ++i)
            if (min[i] > max[i]) throw Reject(MeshStatus.Invalid, "A domain is not ordered.");
        return (min, max);
    }

    private static MeshFaceData DecodeSlot(byte[] data, Slot slot, int ordinal, MeshLimits limits, MeshWork work, int? joints,
            ref int totalVertices, ref int totalTriangles, ref int totalIndices) {
        if (slot.NoGeometry) return null; // empty slot: keeps its ordinal, draws nothing
        // A slot without a usable index list is skipped and keeps its ordinal while the other faces draw: viewer llvolume.cpp
        // 2444-2448 `if (idx.empty() || face.mNumIndices < 3) { ...; continue; }` (fewer than three 16-bit indices).
        if (slot.Triangles is not { Length: >= 6 } triangles) return null;
        if (slot.Position is not { Length: > 0 } position || slot.PositionMin == null)
            throw Reject(MeshStatus.Invalid, "A face needs Position, TriangleList and PositionDomain.");
        if (position.Length % 6 != 0 || triangles.Length % 6 != 0) throw Reject(MeshStatus.Invalid, "Buffer lengths are not whole vertices/triangles.");
        int vertexCount = position.Length / 6, indexCount = triangles.Length / 2;
        if (vertexCount < 3) throw Reject(MeshStatus.Invalid, "A face needs at least three vertices.");
        if (vertexCount > limits.MaxVerticesPerFace) throw Reject(MeshStatus.LimitExceeded, "Too many vertices in one face.");
        long vertices = (long)totalVertices + vertexCount, indices = (long)totalIndices + indexCount, tris = (long)totalTriangles + indexCount / 3;
        if (vertices > limits.MaxTotalVertices || indices > limits.MaxTotalIndices || tris > limits.MaxTotalTriangles)
            throw Reject(MeshStatus.LimitExceeded, "The mesh exceeds the vertex/triangle limits.");
        totalVertices = (int)vertices; totalIndices = (int)indices; totalTriangles = (int)tris;

        for (int i = 0; i < 3; ++i)
            if (Math.Abs(slot.PositionMin[i]) > limits.MaxPositionExtent || Math.Abs(slot.PositionMax[i]) > limits.MaxPositionExtent)
                throw Reject(MeshStatus.Unsupported, "The position domain is outside the unit box.");

        ushort[] normal = null, texCoord = null;
        if (slot.Normal is { Length: > 0 } n) { // an empty blob is absent (viewer llvolume.cpp 2502 `if (!norm.empty())`)
            if (n.Length != vertexCount * 6) throw Reject(MeshStatus.Invalid, "Normal does not hold one triple per vertex.");
            normal = ReadUShorts(data, n, MeshStage.Decode, work);
        }
        double[] texMin = slot.TexMin, texMax = slot.TexMax;
        if (slot.TexCoord is { Length: > 0 } t) { // empty is absent (viewer llvolume.cpp 2526 `if (!tc.empty())`)
            if (t.Length != vertexCount * 4) throw Reject(MeshStatus.Invalid, "TexCoord0 does not hold one pair per vertex.");
            if (texMin == null) throw Reject(MeshStatus.Invalid, "TexCoord0 needs TexCoord0Domain.");
            for (int i = 0; i < 2; ++i)
                if (Math.Abs(texMin[i]) > limits.MaxTexCoordExtent || Math.Abs(texMax[i]) > limits.MaxTexCoordExtent)
                    throw Reject(MeshStatus.Unsupported, "The texture domain is out of range.");
            texCoord = ReadUShorts(data, t, MeshStage.Decode, work);
        }
        else { texMin = texMax = null; } // absent UVs are (0,0), as in the viewer; no box projection is invented

        var positionSamples = ReadUShorts(data, position, MeshStage.Decode, work);
        var indexSamples = ReadUShorts(data, triangles, MeshStage.Decode, work);
        for (int i = 0; i < indexSamples.Length; ++i) {
            if ((i & 1023) == 0) work.Check(MeshStage.Index, i);
            if (indexSamples[i] >= vertexCount) throw Reject(MeshStatus.Invalid, "A triangle index is outside the vertex array.");
        }
        var weights = joints is int count && slot.Weights is { Length: > 0 } w ? ReadWeights(data, w, vertexCount, count, work) : null;
        return new MeshFaceData(ordinal, vertexCount, positionSamples, normal, texCoord, indexSamples,
            slot.PositionMin, slot.PositionMax, texMin, texMax, weights);
    }

    /// <summary>
    /// A face's weights (viewer <c>LLVolume::unpackVolumeFacesInternal</c>): for each vertex up to four influences of a joint byte and a little-endian 16-bit weight,
    /// ended by 0xFF when there are fewer. As in the viewer each weight is clamped to 0.001 to 0.999, the four are divided by their sum, a joint past the skin's list is
    /// its last one, and a vertex without influences follows the first joint. Weights that end before the vertices do are damaged; bytes after them are ignored.
    /// </summary>
    private static SkinWeights ReadWeights(byte[] data, Blob blob, int vertexCount, int jointCount, MeshWork work) {
        var joints = new byte[vertexCount * 4];
        var weights = new float[vertexCount * 4];
        var mainly = new byte[vertexCount * 4];
        Array.Fill(mainly, SkinWeights.None);
        int at = blob.Offset, end = blob.Offset + blob.Length;
        for (int v = 0; v < vertexCount; ++v) {
            if ((v & 1023) == 0) work.Check(MeshStage.Weights, v);
            double sum = 0;
            int influences = 0;
            for (; influences < 4; ++influences) {
                if (at >= end) throw Reject(MeshStatus.BadWeights, "its weights end before its vertices do");
                byte joint = data[at++];
                if (joint == 0xFF) break;
                if (end - at < 2) throw Reject(MeshStatus.BadWeights, "its weights end inside a weight");
                double weight = Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at, 2)) / 65535d, 0.001, 0.999);
                at += 2;
                joints[v * 4 + influences] = (byte)Math.Min(joint, jointCount - 1);
                weights[v * 4 + influences] = (float)weight;
                if (SkinWeights.CountsForBox(joint, (float)weight)) mainly[v * 4 + influences] = joint;
                sum += weight;
            }
            if (influences == 0) { weights[v * 4] = 1; mainly[v * 4] = 0; }
            for (int i = 0; i < influences; ++i) weights[v * 4 + i] = (float)(weights[v * 4 + i] / sum);
        }
        return new SkinWeights(joints, weights, mainly);
    }

    private static ushort[] ReadUShorts(byte[] data, Blob span, MeshStage stage, MeshWork work) {
        var samples = new ushort[span.Length / 2];
        for (int i = 0; i < samples.Length; ++i) {
            if ((i & 1023) == 0) work.Check(stage, i);
            samples[i] = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(span.Offset + i * 2, 2));
        }
        return samples;
    }
}
