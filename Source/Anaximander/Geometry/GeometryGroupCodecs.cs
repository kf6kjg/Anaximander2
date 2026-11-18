using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;

namespace Anaximander.Geometry;

/// <summary>Identity of one sculpt variant inside a per-asset group: sculpt type, modifier flags and grid detail.</summary>
internal readonly record struct SculptVariantKey(byte Type, bool Mirror, bool Invert, int Sides) : IComparable<SculptVariantKey> {
    internal byte Flags => (byte)((Mirror ? 1 : 0) | (Invert ? 2 : 0));
    public int CompareTo(SculptVariantKey other) {
        int order = Type.CompareTo(other.Type);
        if (order == 0) order = Flags.CompareTo(other.Flags);
        return order == 0 ? Sides.CompareTo(other.Sides) : order;
    }
}

/// <summary>
/// Pure, versioned, bounded durable payload for every used sculpt geometry variant of ONE sculpt asset in a region
/// (processed-store kind "sculpt group"). Layout (little endian): magic "AXSG", version byte, variant count byte (1..48), then
/// per variant, strictly ascending by (type, flags, sides): type byte (1..4), flags byte (bit 0 mirror, bit 1 invert, other
/// bits zero), sides byte (one of <see cref="SculptMesher.DetailSides"/>), payload length uint32, and exactly that many bytes
/// of an unchanged <see cref="GeometryCodec"/> (AXGM v1) payload with the sculpt limits below. Every count and length is
/// checked against the bytes present and the fixed bounds BEFORE anything is allocated; trailing bytes and a total over the
/// store's per-value cap are rejected. The caller owns key, checksum and processor version.
/// </summary>
internal static class SculptGeometryGroupCodec {
    internal const byte Version = 1;
    internal const int MaximumVariants = 4 * 4 * 3; // types 1-4, four flag combinations, three grid details
    private static ReadOnlySpan<byte> Magic => "AXSG"u8;
    private const int HeaderBytes = 6, EntryHeaderBytes = 7;

    /// <summary>
    /// Inner payload limits. A live sculpt has coordinates byte/255 - .5 (so within +-.5; mirror only negates X), one face ordinal
    /// (0), and a grid of at most 325 vertices and 512 triangles (largest viewer grid for 16 sides: 5 x 65 points, 2 x 4 x 64 triangles).
    /// On top of these, <see cref="LiveValid"/> ties each payload to its key and to the ranges the live mesher can emit.
    /// </summary>
    internal static readonly GeometryLimits Limits = new(512, 1024, 0, 0.5001f);

    internal static byte[] Encode(IReadOnlyList<(SculptVariantKey Key, GeometryMesh Mesh)> variants) {
        ArgumentNullException.ThrowIfNull(variants);
        if (variants.Count < 1 || variants.Count > MaximumVariants) throw new ArgumentException("Variant count is outside 1..48.", nameof(variants));
        var payloads = new byte[variants.Count][];
        long size = HeaderBytes;
        for (int i = 0; i < variants.Count; ++i) {
            var key = variants[i].Key;
            if (!ValidKey(key) || i > 0 && key.CompareTo(variants[i - 1].Key) <= 0)
                throw new ArgumentException("Sculpt variants must be valid and strictly ascending.", nameof(variants));
            if (variants[i].Mesh != null && !LiveValid(key, variants[i].Mesh)) throw new ArgumentException("A sculpt variant is outside what the live mesher produces for its key.", nameof(variants));
            payloads[i] = GeometryCodec.Encode(variants[i].Mesh, Limits);
            size += EntryHeaderBytes + payloads[i].Length;
        }
        if (size > RegionTable.MaxValueBytes) throw new ArgumentException("Encoded sculpt group exceeds the store's value cap.", nameof(variants));
        var bytes = new byte[size];
        Magic.CopyTo(bytes); bytes[4] = Version; bytes[5] = (byte)variants.Count;
        int cursor = HeaderBytes;
        for (int i = 0; i < variants.Count; ++i) {
            var key = variants[i].Key;
            bytes[cursor++] = key.Type; bytes[cursor++] = key.Flags; bytes[cursor++] = (byte)key.Sides;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(cursor), (uint)payloads[i].Length); cursor += 4;
            payloads[i].CopyTo(bytes.AsSpan(cursor)); cursor += payloads[i].Length;
        }
        return bytes;
    }

    /// <summary>Decodes or throws <see cref="InvalidDataException"/>.</summary>
    internal static ImmutableArray<(SculptVariantKey Key, GeometryMesh Mesh)> Decode(ReadOnlySpan<byte> bytes) {
        Require(bytes.Length >= HeaderBytes + EntryHeaderBytes && bytes.Length <= RegionTable.MaxValueBytes && bytes[..4].SequenceEqual(Magic), "Invalid sculpt group header.");
        Require(bytes[4] == Version, "Unsupported sculpt group version.");
        int count = bytes[5];
        Require(count >= 1 && count <= MaximumVariants, "Invalid sculpt variant count.");
        var result = ImmutableArray.CreateBuilder<(SculptVariantKey, GeometryMesh)>(count);
        int cursor = HeaderBytes; SculptVariantKey previous = default;
        for (int i = 0; i < count; ++i) {
            Require(bytes.Length - cursor >= EntryHeaderBytes, "Truncated sculpt variant header.");
            byte flags = bytes[cursor + 1];
            Require((flags & ~3) == 0, "Reserved sculpt flag bits are set.");
            var key = new SculptVariantKey(bytes[cursor], (flags & 1) != 0, (flags & 2) != 0, bytes[cursor + 2]);
            Require(ValidKey(key) && (i == 0 || key.CompareTo(previous) > 0), "Sculpt variants are invalid or out of order.");
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(cursor + 3)..]);
            cursor += EntryHeaderBytes;
            Require(length <= (uint)(bytes.Length - cursor), "Truncated sculpt geometry payload.");
            var mesh = GeometryCodec.Decode(bytes.Slice(cursor, (int)length), Limits);
            Require(LiveValid(key, mesh), "A stored sculpt variant is outside what the live mesher produces for its key.");
            result.Add((key, mesh));
            cursor += (int)length; previous = key;
        }
        Require(cursor == bytes.Length, "Trailing sculpt group bytes.");
        return result.MoveToImmutable();
    }

    /// <summary>
    /// No looser than the live path (<see cref="SculptMesher"/>): positions within +-.5 (decoded byte/255 - .5), UVs within [0, 1]
    /// (column/(columns-1), 1 - row/(rows-1), optionally reversed), normals unit length (a degenerate sum falls back to +Z), and a
    /// vertex/triangle count that is some grid of at least 5 x 5 points whose cells number at most sides^2 (the viewer's vertex budget
    /// for the key's grid detail) with at most two triangles per cell. Face ordinal 0 is enforced by <see cref="Limits"/>.
    /// </summary>
    internal static bool LiveValid(SculptVariantKey key, GeometryMesh mesh) {
        const float Tolerance = 0.0001f;
        foreach (var v in mesh.Vertices) {
            if (Math.Abs(v.Position.X) > .5f + Tolerance || Math.Abs(v.Position.Y) > .5f + Tolerance || Math.Abs(v.Position.Z) > .5f + Tolerance) return false;
            if (!(v.UV.X >= -Tolerance && v.UV.X <= 1 + Tolerance && v.UV.Y >= -Tolerance && v.UV.Y <= 1 + Tolerance)) return false;
            float length2 = v.Normal.X * v.Normal.X + v.Normal.Y * v.Normal.Y + v.Normal.Z * v.Normal.Z;
            if (!(length2 >= .998f && length2 <= 1.002f)) return false;
        }
        int vertices = mesh.Vertices.Length;
        for (int rows = 5; rows * 5 <= vertices; ++rows) {
            if (vertices % rows != 0) continue;
            long cells = (long)(rows - 1) * (vertices / rows - 1);
            if (cells <= (long)key.Sides * key.Sides && mesh.Triangles.Length <= 2 * cells) return true;
        }
        return false;
    }

    private static bool ValidKey(SculptVariantKey key) =>
        key.Type is >= SculptMesher.Sphere and <= SculptMesher.Cylinder && Array.IndexOf(SculptMesher.DetailSides, key.Sides) >= 0;

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidDataException(message);
    }
}

/// <summary>
/// Pure, versioned, bounded durable payload for every used simplification detail of ONE mesh asset in a region
/// (processed-store kind "mesh group"). Layout (little endian): magic "AXMG", version byte, variant count byte (1..4), then per
/// variant, strictly ascending by detail: detail byte (an index into <see cref="MeshSimplifier.DetailTriangles"/>), payload
/// length uint32 and exactly that many bytes of a <see cref="MeshGeometryPayload"/> (the unchanged AXGM v1 codec with the mesh
/// limits and the mesh invariants). Per-instance mirror/invert are never part of the key: they are applied after loading, to a
/// copy. The same bounds, validation order and rejection rules as <see cref="SculptGeometryGroupCodec"/> apply.
/// <para>
/// Size model (review 05c F3): the simplifier's per-tier triangle target is ADVISORY (only exact planar collapses reduce a mesh),
/// so a curved mesh keeps its full size at every tier. One simplified mesh is at most 16,384 vertices and 8,192 triangles, i.e.
/// 32 * 16,384 + 13 * 8,192 + 16 = 630,800 payload bytes, and a group of n tiers costs 6 + n * (5 + payload). Two tiers of such a
/// mesh exceed the store's 1 MiB value cap, so the group is not stored (the encoder throws; the commit drops it whole and the mesh is
/// recomputed next time). That is deliberate behavior, not a defect: it never loses the commit.
/// </para>
/// </summary>
internal static class MeshGeometryGroupCodec {
    internal const byte Version = 1;
    internal static int MaximumVariants => MeshSimplifier.DetailTriangles.Length;
    private static ReadOnlySpan<byte> Magic => "AXMG"u8;
    private const int HeaderBytes = 6, EntryHeaderBytes = 5;

    internal static byte[] Encode(IReadOnlyList<(int Detail, GeometryMesh Mesh)> variants) {
        ArgumentNullException.ThrowIfNull(variants);
        if (variants.Count < 1 || variants.Count > MaximumVariants) throw new ArgumentException("Variant count is outside the detail tiers.", nameof(variants));
        var payloads = new byte[variants.Count][];
        long size = HeaderBytes;
        for (int i = 0; i < variants.Count; ++i) {
            int detail = variants[i].Detail;
            if ((uint)detail >= (uint)MaximumVariants || i > 0 && detail <= variants[i - 1].Detail)
                throw new ArgumentException("Mesh details must be valid and strictly ascending.", nameof(variants));
            if (variants[i].Mesh != null && !LiveValid(variants[i].Mesh)) throw new ArgumentException("A mesh variant is outside what the live mesh path produces.", nameof(variants));
            payloads[i] = MeshGeometryPayload.Encode(variants[i].Mesh);
            size += EntryHeaderBytes + payloads[i].Length;
        }
        if (size > RegionTable.MaxValueBytes) throw new ArgumentException("Encoded mesh group exceeds the store's value cap.", nameof(variants));
        var bytes = new byte[size];
        Magic.CopyTo(bytes); bytes[4] = Version; bytes[5] = (byte)variants.Count;
        int cursor = HeaderBytes;
        for (int i = 0; i < variants.Count; ++i) {
            bytes[cursor++] = (byte)variants[i].Detail;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(cursor), (uint)payloads[i].Length); cursor += 4;
            payloads[i].CopyTo(bytes.AsSpan(cursor)); cursor += payloads[i].Length;
        }
        return bytes;
    }

    /// <summary>Decodes or throws <see cref="InvalidDataException"/>.</summary>
    internal static ImmutableArray<(int Detail, GeometryMesh Mesh)> Decode(ReadOnlySpan<byte> bytes) {
        Require(bytes.Length >= HeaderBytes + EntryHeaderBytes && bytes.Length <= RegionTable.MaxValueBytes && bytes[..4].SequenceEqual(Magic), "Invalid mesh group header.");
        Require(bytes[4] == Version, "Unsupported mesh group version.");
        int count = bytes[5];
        Require(count >= 1 && count <= MaximumVariants, "Invalid mesh variant count.");
        var result = ImmutableArray.CreateBuilder<(int, GeometryMesh)>(count);
        int cursor = HeaderBytes, previous = -1;
        for (int i = 0; i < count; ++i) {
            Require(bytes.Length - cursor >= EntryHeaderBytes, "Truncated mesh variant header.");
            int detail = bytes[cursor];
            Require(detail < MaximumVariants && detail > previous, "Mesh details are invalid or out of order.");
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(cursor + 1)..]);
            cursor += EntryHeaderBytes;
            Require(length <= (uint)(bytes.Length - cursor), "Truncated mesh geometry payload.");
            Require(MeshGeometryPayload.TryDecode(bytes.Slice(cursor, (int)length), out var mesh), "Invalid mesh geometry payload.");
            Require(LiveValid(mesh), "A stored mesh variant is outside what the live mesh path produces.");
            result.Add((detail, mesh));
            cursor += (int)length; previous = detail;
        }
        Require(cursor == bytes.Length, "Trailing mesh group bytes.");
        return result.MoveToImmutable();
    }

    /// <summary>
    /// No looser than the live path (<see cref="MeshAssetParser"/>, <see cref="MeshGeometryBuilder"/>): image-row UVs are
    /// 1 - native V with native components within +-<see cref="MeshLimits.MaxTexCoordExtent"/> (so U within +-4096, V within
    /// [-4095, 4097]; absent UVs are (0, 1)); a vertex normal is exactly zero ("no reliable normal") or has squared length within
    /// the builder's [0.8, 1.2]; positions and the 8-face ordinal limit are enforced by <see cref="MeshGeometryPayload"/> and the
    /// mesh limits. A variant cannot be tied to its detail tier by size (see the size model above).
    /// </summary>
    internal static bool LiveValid(GeometryMesh mesh) {
        double extent = MeshLimits.Default.MaxTexCoordExtent + 0.001;
        foreach (var v in mesh.Vertices) {
            if (Math.Abs(v.UV.X) > extent || v.UV.Y < -extent + 1 || v.UV.Y > extent + 1) return false;
            float length2 = v.Normal.X * v.Normal.X + v.Normal.Y * v.Normal.Y + v.Normal.Z * v.Normal.Z;
            if (length2 != 0 && !(length2 >= .79f && length2 <= 1.21f)) return false;
        }
        return true;
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidDataException(message);
    }
}
