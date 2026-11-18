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
        ushort[] indices, double[] positionMin, double[] positionMax, double[] texMin, double[] texMax) {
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
/// and Halcyon's <c>SceneObjectPartMeshCost</c> (see docs/execution/brief-01-mesh-material-contract.md). The asset is a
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
            var (offset, size) = ReadHeader(asset, limits, work);
            int length;
            (inflated, length) = Inflate(asset, offset, size, limits, work, onInflateChunk);
            return new MeshParseResult(MeshStatus.Ok, null, ReadFaces(inflated, length, limits, work));
        }
        catch (MeshRejectedException rejected) { return Fail(rejected.Status, rejected.Message); }
        finally { if (inflated != null) ArrayPool<byte>.Shared.Return(inflated); }
    }

    private static MeshParseResult Fail(MeshStatus status, string detail) => new(status, detail, null);

    private static MeshRejectedException Reject(MeshStatus status, string message) => new(status, message);

    // ---- Header -----------------------------------------------------------------------------------------------

    /// <summary>Returns the absolute offset and size of the compressed high LOD block, checked against the asset.</summary>
    private static (int Offset, int Size) ReadHeader(byte[] asset, MeshLimits limits, MeshWork work) {
        int end = Math.Min(asset.Length, limits.MaxHeaderBytes);
        var reader = new MeshLlsdReader(asset, 0, end, limits, work, MeshStage.Header);
        try {
            reader.SkipMarker();
            if (reader.PeekToken() != '{') throw Reject(MeshStatus.BadHeader, "The asset does not start with a binary LLSD map.");
            bool haveHigh = false, skinned = false;
            int offset = 0, size = 0;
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
                    // A skin block descriptor means the mesh is rigged; its pose is not part of the persisted prim.
                    if (reader.PeekToken() != '{') return false;
                    reader.ScanMap(inner => {
                        if (!inner.SequenceEqual("size"u8)) return false;
                        skinned |= reader.ReadInt32() > 0;
                        return true;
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
            if (skinned) throw Reject(MeshStatus.Unsupported, "Skinned (rigged) meshes are not supported.");
            // The offset origin is the exact position after the closing delimiter: no whitespace is skipped.
            long origin = reader.Position;
            if (offset < 0 || size <= 0) throw Reject(MeshStatus.BadDescriptor, "Descriptor offset/size out of range.");
            long start = origin + offset;
            if (start > asset.Length || size > asset.Length - start) throw Reject(MeshStatus.BadDescriptor, "Descriptor extends beyond the asset.");
            if (size > limits.MaxCompressedBlockBytes) throw Reject(MeshStatus.TooLarge, "The compressed block exceeds its limit.");
            return ((int)start, size);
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

    private static ParsedMesh ReadFaces(byte[] data, int length, MeshLimits limits, MeshWork work) {
        var reader = new MeshLlsdReader(data, 0, length, limits, work, MeshStage.Llsd);
        reader.SkipMarker();
        if (reader.PeekToken() != '[') throw Reject(MeshStatus.BadBlock, "The block is not an LLSD array.");
        var slots = new List<MeshFaceData>();
        int vertices = 0, triangles = 0, indices = 0;
        int count = reader.ScanArray(limits.MaxFaceSlots, i => {
            var slot = new Slot();
            reader.ScanMap(key => ReadSlotEntry(reader, key, slot));
            slots.Add(DecodeSlot(data, slot, i, limits, work, ref vertices, ref triangles, ref indices));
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

    private static MeshFaceData DecodeSlot(byte[] data, Slot slot, int ordinal, MeshLimits limits, MeshWork work,
            ref int totalVertices, ref int totalTriangles, ref int totalIndices) {
        if (slot.NoGeometry) return null; // empty slot: keeps its ordinal, draws nothing
        // A slot without a usable index list is skipped and keeps its ordinal while the other faces draw: viewer llvolume.cpp
        // 2444-2448 `if (idx.empty() || face.mNumIndices < 3) { ...; continue; }` (fewer than three 16-bit indices).
        if (slot.Triangles is not { Length: >= 6 } triangles) return null;
        if (slot.Weights is { Length: > 0 }) throw Reject(MeshStatus.Unsupported, "Rigged (weighted) meshes are not supported.");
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
        return new MeshFaceData(ordinal, vertexCount, positionSamples, normal, texCoord, indexSamples,
            slot.PositionMin, slot.PositionMax, texMin, texMax);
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
