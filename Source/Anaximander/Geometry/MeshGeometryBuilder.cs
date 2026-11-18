using System;
using System.Collections.Immutable;
using LibreMetaverse;

namespace Anaximander.Geometry;

/// <summary>
/// Turns a <see cref="SimplifiedMesh"/> into the shared immutable <see cref="GeometryMesh"/> and applies the per-instance
/// mirror/invert modifiers. This is the single place where encoded mesh UVs, which are native viewer bottom-origin
/// coordinates, become the shared image-row convention: <c>imageRowV = 1 - nativeV</c>, exactly once. The shared sampler
/// (<see cref="FaceTextureSampler"/>) conjugates the viewer's texture-entry transform into image-row space and must never
/// be fed native V. A vertex normal of exactly zero means "no reliable source normal": the asset has none, or one that is
/// not unit length; no map shading uses normals today, and the renderer omits planar-mapped faces that have none.
/// </summary>
internal static class MeshGeometryBuilder {
    /// <summary>Normals within this squared length are unit up to quantization error; anything else is not a usable direction.</summary>
    private const double MinimumNormalLength2 = 0.8, MaximumNormalLength2 = 1.2;

    internal static GeometryMesh Build(SimplifiedMesh mesh) {
        ArgumentNullException.ThrowIfNull(mesh);
        var vertices = ImmutableArray.CreateBuilder<MeshVertex>(mesh.Vertices);
        var triangles = ImmutableArray.CreateBuilder<MeshTriangle>(mesh.Triangles);
        foreach (var face in mesh.Faces) {
            int offset = vertices.Count;
            bool normalsUsable = face.HasNormals;
            var normals = new Vector3[face.VertexCount];
            if (normalsUsable)
                for (int v = 0; v < face.VertexCount && normalsUsable; ++v) {
                    double x = face.Normal[v * 3] / 65535d * 2 - 1, y = face.Normal[v * 3 + 1] / 65535d * 2 - 1, z = face.Normal[v * 3 + 2] / 65535d * 2 - 1;
                    double length2 = x * x + y * y + z * z;
                    normalsUsable = length2 >= MinimumNormalLength2 && length2 <= MaximumNormalLength2;
                    normals[v] = new Vector3((float)x, (float)y, (float)z);
                }
            for (int v = 0; v < face.VertexCount; ++v) {
                var position = new Vector3(
                    (float)Decode(face.Position[v * 3], face.PositionMin[0], face.PositionMax[0]),
                    (float)Decode(face.Position[v * 3 + 1], face.PositionMin[1], face.PositionMax[1]),
                    (float)Decode(face.Position[v * 3 + 2], face.PositionMin[2], face.PositionMax[2]));
                var uv = Vector2.Zero;
                if (face.TexMin != null) {
                    double nativeU = Decode(face.TexCoord[v * 2], face.TexMin[0], face.TexMax[0]);
                    double nativeV = Decode(face.TexCoord[v * 2 + 1], face.TexMin[1], face.TexMax[1]);
                    uv = new Vector2((float)nativeU, (float)(1d - nativeV)); // the one native -> image-row conversion
                }
                else uv = new Vector2(0f, 1f); // absent UVs are native (0,0): image-row (0,1)
                vertices.Add(new MeshVertex(position, normalsUsable ? normals[v] : Vector3.Zero, uv));
            }
            for (int t = 0; t < face.TriangleCount; ++t)
                triangles.Add(new MeshTriangle(offset + face.Triangles[t * 3], offset + face.Triangles[t * 3 + 1], offset + face.Triangles[t * 3 + 2], face.Ordinal));
        }
        return new GeometryMesh(vertices.MoveToImmutable(), triangles.MoveToImmutable());
    }

    private static double Decode(int sample, double min, double max) => min + sample / 65535d * (max - min);

    /// <summary>
    /// The pinned viewer's mesh modifiers (<c>llvolume.cpp</c> 2622-2675, <c>unpackVolumeFaces</c>): mirror negates every
    /// position and normal component (a point reflection, not the sculpt's X-only reflection); invert negates normals;
    /// mirror XOR invert swaps the second and third index of each triangle. UVs and face ordinals are unchanged. Returns
    /// the same instance when no flag is set and never mutates the cached base mesh.
    /// </summary>
    internal static GeometryMesh ApplyModifiers(GeometryMesh mesh, bool mirror, bool invert) {
        ArgumentNullException.ThrowIfNull(mesh);
        if (!mirror && !invert) return mesh;
        var vertices = ImmutableArray.CreateBuilder<MeshVertex>(mesh.Vertices.Length);
        foreach (var vertex in mesh.Vertices) {
            var position = mirror ? new Vector3(-vertex.Position.X, -vertex.Position.Y, -vertex.Position.Z) : vertex.Position;
            bool negateNormal = mirror != invert; // mirror negates and invert negates: both cancel
            var normal = negateNormal ? new Vector3(-vertex.Normal.X, -vertex.Normal.Y, -vertex.Normal.Z) : vertex.Normal;
            vertices.Add(new MeshVertex(position, normal, vertex.UV));
        }
        var triangles = ImmutableArray.CreateBuilder<MeshTriangle>(mesh.Triangles.Length);
        bool reverse = mirror != invert;
        foreach (var t in mesh.Triangles)
            triangles.Add(reverse ? new MeshTriangle(t.A, t.C, t.B, t.Face) : t);
        return new GeometryMesh(vertices.MoveToImmutable(), triangles.MoveToImmutable());
    }
}

/// <summary>
/// Pure, versioned, validated durable payload for a simplified mesh: the existing <see cref="GeometryCodec"/> (AXGM v1)
/// with the mesh limits, plus the mesh-specific invariants a decoded payload must satisfy. It does not change the
/// codec's format. The caller (the store wiring) owns key, kind, detail, checksum and processor version.
/// </summary>
internal static class MeshGeometryPayload {
    internal static byte[] Encode(GeometryMesh mesh, MeshLimits limits = null) {
        limits ??= MeshLimits.Default;
        var bytes = GeometryCodec.Encode(mesh, limits.GeometryLimits);
        if (!Valid(mesh, limits)) throw new ArgumentException("The mesh is outside the mesh invariants.", nameof(mesh));
        return bytes;
    }

    internal static bool TryDecode(ReadOnlySpan<byte> bytes, out GeometryMesh mesh, MeshLimits limits = null) {
        limits ??= MeshLimits.Default;
        if (!GeometryCodec.TryDecode(bytes, out mesh, limits.GeometryLimits) || !Valid(mesh, limits)) { mesh = null; return false; }
        return true;
    }

    private static bool Valid(GeometryMesh mesh, MeshLimits limits) {
        float extent = (float)limits.MaxPositionExtent;
        foreach (var vertex in mesh.Vertices) {
            var p = vertex.Position;
            if (Math.Abs(p.X) > extent || Math.Abs(p.Y) > extent || Math.Abs(p.Z) > extent) return false;
        }
        return true;
    }
}
