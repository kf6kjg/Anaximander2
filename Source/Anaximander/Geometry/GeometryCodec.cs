using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using LibreMetaverse;

namespace Anaximander.Geometry;

/// <summary>Largest geometry a codec call may encode or decode.</summary>
internal readonly record struct GeometryLimits(int Vertices, int Triangles, int MaximumFace, float MaximumCoordinate) {
    /// <summary>The bounds already enforced for coarse parametric meshes.</summary>
    internal static readonly GeometryLimits Default = new(ParametricMesher.MaximumVertices, ParametricMesher.MaximumTriangles, 63, 4f);
}

/// <summary>
/// Pure, versioned, bounded binary form of a <see cref="GeometryMesh"/>. Layout (little endian):
/// magic "AXGM", ushort version, ushort reserved zero, uint vertex count, uint triangle count,
/// vertices (8 float32: position, normal, UV), triangles (3 uint32 indices, byte face). The caller owns
/// framing and integrity (checksum, key, processor version); this codec never trusts a length it has not
/// compared with both its limits and the bytes actually present, and rejects trailing bytes.
/// It is deliberately not connected to the processed region store.
/// </summary>
internal static class GeometryCodec {
    internal const ushort Version = 1;
    private static ReadOnlySpan<byte> Magic => "AXGM"u8;
    private const int HeaderBytes = 16, VertexBytes = 32, TriangleBytes = 13;

    internal static byte[] Encode(GeometryMesh mesh, GeometryLimits? limits = null) {
        ArgumentNullException.ThrowIfNull(mesh);
        var bound = limits ?? GeometryLimits.Default;
        ValidateLimits(bound);
        if (mesh.Vertices.IsDefault || mesh.Triangles.IsDefault) throw new ArgumentException("Geometry arrays are not initialized.", nameof(mesh));
        int vertices = mesh.Vertices.Length, triangles = mesh.Triangles.Length;
        if (vertices < 3 || triangles < 1 || vertices > bound.Vertices || triangles > bound.Triangles)
            throw new ArgumentException("Geometry counts are outside the codec limits.", nameof(mesh));
        var bytes = new byte[checked(HeaderBytes + vertices * VertexBytes + triangles * TriangleBytes)];
        Magic.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)vertices);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), (uint)triangles);
        int position = HeaderBytes;
        void WriteFloat(float value) { BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(position), value); position += 4; }
        foreach (var vertex in mesh.Vertices) {
            if (!ValidVertex(vertex, bound)) throw new ArgumentException("Geometry contains a non-finite or out-of-range vertex.", nameof(mesh));
            WriteFloat(vertex.Position.X); WriteFloat(vertex.Position.Y); WriteFloat(vertex.Position.Z);
            WriteFloat(vertex.Normal.X); WriteFloat(vertex.Normal.Y); WriteFloat(vertex.Normal.Z);
            WriteFloat(vertex.UV.X); WriteFloat(vertex.UV.Y);
        }
        foreach (var triangle in mesh.Triangles) {
            if (!ValidTriangle(triangle, vertices, bound)) throw new ArgumentException("Geometry contains an invalid triangle.", nameof(mesh));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(position), (uint)triangle.A);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(position + 4), (uint)triangle.B);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(position + 8), (uint)triangle.C);
            bytes[position + 12] = (byte)triangle.Face; position += TriangleBytes;
        }
        return bytes;
    }

    /// <summary>Decodes or throws <see cref="InvalidDataException"/>; no allocation precedes validation of counts.</summary>
    internal static GeometryMesh Decode(ReadOnlySpan<byte> bytes, GeometryLimits? limits = null) {
        var bound = limits ?? GeometryLimits.Default;
        ValidateLimits(bound);
        Require(bytes.Length >= HeaderBytes && bytes[..4].SequenceEqual(Magic), "Invalid geometry header.");
        Require(BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) == Version, "Unsupported geometry version.");
        Require(BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]) == 0, "Reserved geometry field is not zero.");
        uint vertexCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        uint triangleCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        Require(vertexCount >= 3 && vertexCount <= (uint)bound.Vertices && triangleCount >= 1 && triangleCount <= (uint)bound.Triangles,
            "Geometry counts are outside the codec limits.");
        // Both counts are bounded far below overflow; compare with the bytes before any allocation.
        long expected = HeaderBytes + (long)vertexCount * VertexBytes + (long)triangleCount * TriangleBytes;
        Require(bytes.Length >= expected, "Truncated geometry.");
        Require(bytes.Length == expected, "Trailing geometry bytes.");
        var vertices = ImmutableArray.CreateBuilder<MeshVertex>((int)vertexCount);
        int position = HeaderBytes;
        Span<float> v = stackalloc float[8];
        for (uint i = 0; i < vertexCount; ++i) {
            for (int j = 0; j < 8; ++j) { v[j] = BinaryPrimitives.ReadSingleLittleEndian(bytes[position..]); position += 4; }
            var vertex = new MeshVertex(new Vector3(v[0], v[1], v[2]), new Vector3(v[3], v[4], v[5]), new Vector2(v[6], v[7]));
            Require(ValidVertex(vertex, bound), "Geometry contains a non-finite or out-of-range vertex.");
            vertices.Add(vertex);
        }
        var triangles = ImmutableArray.CreateBuilder<MeshTriangle>((int)triangleCount);
        for (uint i = 0; i < triangleCount; ++i) {
            uint a = BinaryPrimitives.ReadUInt32LittleEndian(bytes[position..]);
            uint b = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(position + 4)..]);
            uint c = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(position + 8)..]);
            Require(a < vertexCount && b < vertexCount && c < vertexCount, "Geometry index is outside the vertex array.");
            var triangle = new MeshTriangle((int)a, (int)b, (int)c, bytes[position + 12]);
            Require(ValidTriangle(triangle, (int)vertexCount, bound), "Geometry contains an invalid triangle.");
            triangles.Add(triangle); position += TriangleBytes;
        }
        return new GeometryMesh(vertices.MoveToImmutable(), triangles.MoveToImmutable());
    }

    internal static bool TryDecode(ReadOnlySpan<byte> bytes, out GeometryMesh mesh, GeometryLimits? limits = null) {
        try { mesh = Decode(bytes, limits); return true; }
        catch (InvalidDataException) { mesh = null; return false; }
    }

    private static bool ValidVertex(MeshVertex vertex, GeometryLimits limits) =>
        Bounded(vertex.Position, limits.MaximumCoordinate) && Bounded(vertex.Normal, 1.001f)
        && float.IsFinite(vertex.UV.X) && float.IsFinite(vertex.UV.Y);

    private static bool Bounded(Vector3 value, float maximum) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z)
        && Math.Abs(value.X) <= maximum && Math.Abs(value.Y) <= maximum && Math.Abs(value.Z) <= maximum;

    private static bool ValidTriangle(MeshTriangle triangle, int vertices, GeometryLimits limits) =>
        (uint)triangle.A < (uint)vertices && (uint)triangle.B < (uint)vertices && (uint)triangle.C < (uint)vertices
        && triangle.Face >= 0 && triangle.Face <= limits.MaximumFace;

    private static void ValidateLimits(GeometryLimits limits) {
        if (limits.Vertices < 3 || limits.Triangles < 1 || limits.MaximumFace is < 0 or > 255
            || !float.IsFinite(limits.MaximumCoordinate) || limits.MaximumCoordinate <= 0
            || limits.Vertices > 1 << 20 || limits.Triangles > 1 << 20)
            throw new ArgumentOutOfRangeException(nameof(limits));
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidDataException(message);
    }
}
