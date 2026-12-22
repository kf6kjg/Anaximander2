using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Anaximander.Eep;

namespace Anaximander.Geometry;

/// <summary>What a mesh asset is to an animated object (ADR 0092).</summary>
internal enum RigStatus {
    /// <summary>A mesh without a skin the viewer could use: drawn in its prim's place, by the ordinary path.</summary>
    NotRigged,
    Rigged,
    /// <summary>A rigged mesh that cannot be posed: omitted, never guessed.</summary>
    Damaged,
}

/// <param name="Detail">Why a rigged mesh is damaged, or why a declared skin is no skin; null when there is nothing to report.</param>
/// <param name="Mesh">The rigged mesh; null also when only its <see cref="Rig"/> was asked for.</param>
internal sealed record RiggedMeshResult(RigStatus Status, string Detail, RiggedMesh Mesh) {
    /// <summary>What a pose needs of a rigged mesh; null when it is not <see cref="RigStatus.Rigged"/>.</summary>
    internal Rig Rig { get; init; } = Mesh?.Rig;
    internal static RiggedMeshResult NotRigged(string detail) => new(RigStatus.NotRigged, detail, null);
    internal static RiggedMeshResult Damaged(string detail) => new(RigStatus.Damaged, detail, null);
    internal static RiggedMeshResult Rigged(RiggedMesh mesh) => new(RigStatus.Rigged, null, mesh);
}

/// <summary>
/// The skin of a rigged mesh (viewer <c>LLMeshSkinInfo::fromLLSD</c>, <c>llmodel.cpp</c>): the joints its weights name, each joint's inverse bind matrix, the bind shape
/// matrix that puts the stored unit-box positions where the mesh was modelled, and the joint positions the mesh brings with it. Matrices are 16 numbers, row by row, and
/// act on row vectors as the viewer's do. Numbers are taken in single precision, as the viewer takes them.
/// </summary>
internal sealed class MeshSkin {
    /// <summary>Most joints the viewer poses a mesh with (<c>LL_MAX_JOINTS_PER_MESH_OBJECT</c>, <c>lljoint.h</c>); a weight on a later joint counts for the last of them.</summary>
    internal const int MaxDrawnJoints = 110;

    internal ImmutableArray<string> JointNames { get; private init; }
    internal ImmutableArray<double[]> InverseBinds { get; private init; }
    internal double[] BindShape { get; private init; }
    /// <summary>Each joint's position relative to its parent (the translation of <c>alt_inverse_bind_matrix</c>), or empty when the mesh moves no joint.</summary>
    internal ImmutableArray<Vec3> JointPositions { get; private init; }
    /// <summary>The joints the weights may point at.</summary>
    internal int JointCount => Math.Min(JointNames.Length, MaxDrawnJoints);

    /// <summary>
    /// Reads one inflated skin block. The viewer drops the joints of a skin whose names and inverse bind matrices differ in number, which leaves nothing to pose the mesh
    /// with, so that, and a missing or malformed matrix, throw as damaged; joint positions of another number are ignored, as the viewer ignores them.
    /// </summary>
    internal static MeshSkin Read(byte[] data, int length, MeshLimits limits, MeshWork work) {
        var reader = new MeshLlsdReader(data, 0, length, limits with { MaxLlsdValues = limits.MaxSkinLlsdValues }, work, MeshStage.Skin);
        reader.SkipMarker();
        var names = new List<string>();
        var inverseBinds = new List<double[]>(); var positions = new List<double[]>();
        double[] bindShape = null;
        double[] Matrix() {
            var matrix = new double[16];
            int count = reader.ScanArray(16, i => {
                float value = (float)reader.ReadNumber();
                if (!float.IsFinite(value)) throw new MeshRejectedException(MeshStatus.Invalid, "a matrix of the skin is out of range");
                matrix[i] = value;
            });
            return count == 16 ? matrix : throw new MeshRejectedException(MeshStatus.Invalid, "a matrix of the skin does not have 16 numbers");
        }
        if (reader.PeekToken() != '{') throw new MeshRejectedException(MeshStatus.BadBlock, "not a map");
        reader.ScanMap(key => {
            if (key.SequenceEqual("joint_names"u8)) { reader.ScanArray(limits.MaxSkinJoints, _ => names.Add(reader.ReadString(limits.MaxJointNameBytes))); return true; }
            if (key.SequenceEqual("inverse_bind_matrix"u8)) { reader.ScanArray(limits.MaxSkinJoints, _ => inverseBinds.Add(Matrix())); return true; }
            if (key.SequenceEqual("alt_inverse_bind_matrix"u8)) { reader.ScanArray(limits.MaxSkinJoints, _ => positions.Add(Matrix())); return true; }
            if (key.SequenceEqual("bind_shape_matrix"u8)) { bindShape = Matrix(); return true; }
            return false; // pelvis_offset moves an avatar's camera and hover, never a mesh; the scale lock holds joints at the scale they have here anyway.
        });
        if (names.Count == 0 || inverseBinds.Count != names.Count) throw new MeshRejectedException(MeshStatus.Invalid, "its joints and inverse bind matrices do not match");
        if (bindShape == null) throw new MeshRejectedException(MeshStatus.Invalid, "its skin has no bind shape matrix");
        return new MeshSkin {
            JointNames = [.. names], InverseBinds = [.. inverseBinds], BindShape = bindShape,
            JointPositions = positions.Count == names.Count ? [.. positions.Select(m => new Vec3(m[12], m[13], m[14]))] : [],
        };
    }
}

/// <summary>The box of some points; <see cref="Empty"/> holds none.</summary>
internal readonly record struct PointBox(Vec3 Min, Vec3 Max) {
    internal static readonly PointBox Empty = new(new Vec3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity), new Vec3(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity));
    internal bool IsEmpty => Min.X > Max.X;
    internal PointBox With(Vec3 p) => new(new Vec3(Math.Min(Min.X, p.X), Math.Min(Min.Y, p.Y), Math.Min(Min.Z, p.Z)), new Vec3(Math.Max(Max.X, p.X), Math.Max(Max.Y, p.Y), Math.Max(Max.Z, p.Z)));
    internal double Longest => Math.Max(Max.X - Min.X, Math.Max(Max.Y - Min.Y, Max.Z - Min.Z));
}

/// <summary>
/// What a linkset's skeleton and the bounds of its meshes are worked out from, without a vertex: a few tens of kilobytes at most, where the mesh may be 9 MB. The boxes are
/// made once, when the asset is parsed.
/// </summary>
internal sealed class Rig {
    internal MeshSkin Skin { get; private init; }
    /// <summary>The vertices one pose of the mesh places.</summary>
    internal int Vertices { get; private init; }
    /// <summary>For each joint the weights may point at, the box of the stored positions that follow it at all. A vertex lies among the places its joints carry it to, so these
    /// boxes, each carried by its joint, hold the posed mesh.</summary>
    internal ImmutableArray<PointBox> Followers { get; private init; }
    /// <summary>For each joint of the skin (all of them, as in the viewer's own count) the box, in the joint's bind frame, of the vertices with over a fifth of their stored weight
    /// on it: what the viewer holds to its limits (<see cref="AnimeshPose"/>).</summary>
    internal ImmutableArray<PointBox> Main(bool mirror) => mirror ? _mirrored : _main;
    private ImmutableArray<PointBox> _main, _mirrored;

    internal static (RowMatrix Linear, Vec3 Offset) Affine(double[] m) =>
        (new RowMatrix(new Vec3(m[0], m[1], m[2]), new Vec3(m[4], m[5], m[6]), new Vec3(m[8], m[9], m[10])), new Vec3(m[12], m[13], m[14]));

    internal static Rig Of(MeshSkin skin, GeometryMesh mesh, byte[] joints, float[] weights, IReadOnlyList<byte> mainly, MeshWork work) {
        static PointBox[] Boxes(int count) { var boxes = new PointBox[count]; Array.Fill(boxes, PointBox.Empty); return boxes; }
        PointBox[] followers = Boxes(skin.JointCount), main = Boxes(skin.JointNames.Length), mirrored = Boxes(skin.JointNames.Length);
        var binds = new (RowMatrix Linear, Vec3 Offset)[skin.JointNames.Length];
        var (shape, shift) = Affine(skin.BindShape);
        for (int j = 0; j < binds.Length; ++j) {
            var (inverse, offset) = Affine(skin.InverseBinds[j]);
            binds[j] = (shape * inverse, inverse.Apply(shift) + offset);
        }
        for (int v = 0; v < mesh.Vertices.Length; ++v) {
            if ((v & 1023) == 0) work.Check(MeshStage.Weights, v);
            var p = mesh.Vertices[v].Position;
            Vec3 point = new(p.X, p.Y, p.Z), opposite = new(-p.X, -p.Y, -p.Z);
            for (int k = v * 4; k < v * 4 + 4; ++k) {
                if (weights[k] != 0) followers[joints[k]] = followers[joints[k]].With(point);
                int j = mainly[k];
                if (j >= main.Length) continue; // none, or a joint the skin does not have, which the viewer counts for no box
                main[j] = main[j].With(binds[j].Linear.Apply(point) + binds[j].Offset);
                mirrored[j] = mirrored[j].With(binds[j].Linear.Apply(opposite) + binds[j].Offset);
            }
        }
        return new Rig { Skin = skin, Vertices = mesh.Vertices.Length, Followers = [.. followers], _main = [.. main], _mirrored = [.. mirrored] };
    }
}

/// <summary>
/// A rigged mesh as the asset holds it: every triangle of the HIGH level of detail, unsimplified, each vertex's joints and weights, and the skin. It depends on the asset
/// alone, so it is what is remembered; a pose (<see cref="AnimeshPose"/>) also depends on the linkset and is not.
/// </summary>
internal sealed class RiggedMesh {
    internal GeometryMesh Mesh { get; private init; }
    /// <summary>Four joint indices a vertex of <see cref="Mesh"/>.</summary>
    internal byte[] Joints { get; private init; }
    /// <summary>Four weights a vertex, summing to 1.</summary>
    internal float[] Weights { get; private init; }
    internal Rig Rig { get; private init; }
    internal MeshSkin Skin => Rig.Skin;

    /// <summary>
    /// A face without weights is left out: the viewer binds no weights for it and its skinning divides by their sum, zero, so nothing of it shows. So is a vertex that no
    /// triangle names, which would otherwise count for bounds, limits and shadows though nothing of it is drawn: the viewer rebuilds a face's vertices from its triangles too
    /// (<c>LLVolumeFace::cacheOptimize</c>, <c>MikktData</c>).
    /// </summary>
    internal static RiggedMesh Build(ParsedMesh parsed, MeshSkin skin, MeshWork work) {
        var faces = ImmutableArray.CreateBuilder<SimplifiedFace>();
        var joints = new List<byte>(); var weights = new List<float>(); var mainly = new List<byte>();
        foreach (var slot in parsed.Slots) {
            if (slot?.SkinWeights is not { } skinned) continue;
            work.Check(MeshStage.Weights, slot.Ordinal);
            var (kept, triangles) = Used(slot);
            faces.Add(new SimplifiedFace(slot.Ordinal, slot.PositionMin, slot.PositionMax, slot.TexMin, slot.TexMax, Widen(Keep(slot.Position, 3)),
                slot.TexCoord == null ? null : Widen(Keep(slot.TexCoord, 2)), slot.Normal == null ? null : Widen(Keep(slot.Normal, 3)), slot.Normal != null, triangles));
            joints.AddRange(Keep(skinned.Joints, 4)); weights.AddRange(Keep(skinned.Weights, 4)); mainly.AddRange(Keep(skinned.Mainly, 4));

            T[] Keep<T>(T[] values, int width) {
                if (kept == null) return values;
                var copy = new T[kept.Count * width];
                for (int v = 0; v < kept.Count; ++v) Array.Copy(values, kept[v] * width, copy, v * width, width);
                return copy;
            }
        }
        if (faces.Count == 0) throw new MeshRejectedException(MeshStatus.BadWeights, "no face of it has weights");
        var mesh = MeshGeometryBuilder.Build(new SimplifiedMesh(faces.ToImmutable(), parsed.TotalTriangles, parsed.TotalTriangles, parsed.TotalVertices, 0, 0, 0, false));
        byte[] own = [.. joints]; float[] shares = [.. weights];
        return new RiggedMesh { Mesh = mesh, Joints = own, Weights = shares, Rig = Rig.Of(skin, mesh, own, shares, mainly, work) };
    }

    /// <summary>The vertices of a face that some triangle names, in their order (null when all are), and the triangles among them.</summary>
    private static (List<int> Kept, int[] Triangles) Used(MeshFaceData face) {
        var place = new int[face.VertexCount];
        foreach (ushort v in face.Indices) place[v] = 1;
        if (Array.IndexOf(place, 0) < 0) return (null, Widen(face.Indices));
        var kept = new List<int>();
        for (int v = 0; v < place.Length; ++v) if (place[v] != 0) { place[v] = kept.Count; kept.Add(v); }
        return (kept, Array.ConvertAll(face.Indices, v => place[v]));
    }

    private static int[] Widen(ushort[] samples) => Array.ConvertAll(samples, sample => (int)sample);
}
