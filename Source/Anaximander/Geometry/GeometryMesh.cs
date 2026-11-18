using System.Collections.Immutable;
using LibreMetaverse;

namespace Anaximander.Geometry {
    /// <summary>Immutable normalized local mesh. UV V is image-row down; Face is the texture-entry ordinal.</summary>
    public sealed record GeometryMesh(ImmutableArray<MeshVertex> Vertices, ImmutableArray<MeshTriangle> Triangles);
    public readonly record struct MeshVertex(Vector3 Position, Vector3 Normal, Vector2 UV);
    public readonly record struct MeshTriangle(int A, int B, int C, int Face);
}
