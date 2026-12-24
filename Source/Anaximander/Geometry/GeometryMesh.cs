using System.Collections.Immutable;
using LibreMetaverse;

namespace Anaximander.Geometry {
    /// <summary>Immutable normalized local mesh. UV V is image-row down; Face is the texture-entry ordinal.</summary>
    public sealed record GeometryMesh(ImmutableArray<MeshVertex> Vertices, ImmutableArray<MeshTriangle> Triangles) {
        /// <summary>
        /// The vertex normals a parametric prim is lit with (ADR 0099), one per vertex; not set for a mesh or sculpt, whose <see cref="MeshVertex.Normal"/> is its asset's own. A
        /// parametric prim's <see cref="MeshVertex.Normal"/> stays its triangle's, which planar texture mapping reads. Never stored: parametric prims are made again.
        /// </summary>
        internal ImmutableArray<Vector3> Shading { get; init; }
        internal Vector3 NormalForLight(int vertex) => Shading.IsDefault ? Vertices[vertex].Normal : Shading[vertex];
    }
    public readonly record struct MeshVertex(Vector3 Position, Vector3 Normal, Vector2 UV);
    public readonly record struct MeshTriangle(int A, int B, int C, int Face);
}
