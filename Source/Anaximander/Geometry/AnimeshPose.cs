using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Anaximander.Eep;
using DataReader;
using LibreMetaverse;

namespace Anaximander.Geometry;

/// <summary>
/// How one rigged mesh of an animated object is drawn (ADR 0092): the matrices that carry its stored vertices to the skeleton's frame at the map's frame, and what they
/// span. The prim's own place and scale do not enter it, as in the viewer: the skeleton stands at the root prim. It holds matrices, not vertices, so a region full of
/// animated objects costs a few kilobytes each until one is drawn.
/// </summary>
internal sealed class AnimeshPose : IPrimPose {
    /// <summary>Part of the 3D reuse key of a region with a posed prim, and of no other: raise it when a change draws the same matrices differently.</summary>
    internal const int Version = 1;

    /// <summary>True when the prim is not drawn at all; nothing else is then set.</summary>
    internal bool Omitted => Palette == null;
    internal static readonly AnimeshPose NotDrawn = new();
    /// <summary>A prim posed too far from the region that asked to reach it: not drawn for it either, but another region may ask again.</summary>
    internal static readonly AnimeshPose Elsewhere = new();

    internal SculptReference Reference { get; private init; }
    /// <summary>The root prim's place, which stands for the prim's in the altitude rule and for its owner's square.</summary>
    internal Vector3 Position { get; private init; }
    /// <summary><see cref="Position"/> in the frame of the region that owns the linkset (<see cref="DataReader.Prim.StoredGroupPosition"/>).</summary>
    internal Vector3 StoredPosition { get; private init; }
    internal Quaternion Rotation { get; private init; }
    /// <summary>For each joint of the skin a 4 x 3 matrix by rows, from the asset's unit box to metres from <see cref="Position"/>.</summary>
    private double[] Palette { get; init; }
    /// <summary>What the drawn vertices span, region metres; before <see cref="Measured"/> no less than that.</summary>
    internal Vector3 Min { get; private init; }
    internal Vector3 Max { get; private init; }

    /// <summary>The mesh's vertices where the pose puts them, region metres, in the order of <see cref="RiggedMesh.Mesh"/>.</summary>
    /// <param name="stored">In the frame of the region that owns the linkset instead (<see cref="StoredPosition"/>).</param>
    internal Vector3[] Place(RiggedMesh rigged, CancellationToken cancellationToken, bool stored = false) {
        var (mirror, palette, position, vertices) = (Reference.Mirror, Palette, stored ? StoredPosition : Position, rigged.Mesh.Vertices);
        var placed = new Vector3[vertices.Length];
        double sign = mirror ? -1 : 1; // the mesh modifier applies to the stored positions (MeshGeometryBuilder.ApplyModifiers), before the skin
        for (int v = 0; v < placed.Length; ++v) {
            if ((v & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var p = vertices[v].Position;
            double px = p.X * sign, py = p.Y * sign, pz = p.Z * sign, x = 0, y = 0, z = 0;
            for (int k = v * 4; k < v * 4 + 4; ++k) {
                double weight = rigged.Weights[k];
                if (weight == 0) continue;
                int m = rigged.Joints[k] * 12;
                x += weight * (px * palette[m] + py * palette[m + 3] + pz * palette[m + 6] + palette[m + 9]);
                y += weight * (px * palette[m + 1] + py * palette[m + 4] + pz * palette[m + 7] + palette[m + 10]);
                z += weight * (px * palette[m + 2] + py * palette[m + 5] + pz * palette[m + 8] + palette[m + 11]);
            }
            placed[v] = new Vector3((float)(position.X + x), (float)(position.Y + y), (float)(position.Z + z));
        }
        return placed;
    }

    /// <summary>
    /// The unit normals of <paramref name="modified"/>, the mesh of <paramref name="rigged"/> with its mirror and invert modifiers applied, where the pose turns them: each by the
    /// cofactors of its vertex's blended matrix, so a joint or bind shape that stretches the skin leaves them square to it. Zero for a vertex without one.
    /// </summary>
    internal Vector3[] PlaceNormals(RiggedMesh rigged, GeometryMesh modified, CancellationToken cancellationToken) {
        var normals = new Vector3[modified.Vertices.Length];
        Span<double> m = stackalloc double[9];
        for (int v = 0; v < normals.Length; ++v) {
            if ((v & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var n = modified.Vertices[v].Normal;
            if (n == Vector3.Zero) continue;
            m.Clear();
            for (int k = v * 4; k < v * 4 + 4; ++k) {
                double weight = rigged.Weights[k];
                if (weight == 0) continue;
                int joint = rigged.Joints[k] * 12;
                for (int i = 0; i < 9; ++i) m[i] += weight * Palette[joint + i];
            }
            normals[v] = SmoothNormals.Unit(new Vector3(
                (float)(n.X * (m[4] * m[8] - m[5] * m[7]) + n.Y * (m[7] * m[2] - m[8] * m[1]) + n.Z * (m[1] * m[5] - m[2] * m[4])),
                (float)(n.X * (m[5] * m[6] - m[3] * m[8]) + n.Y * (m[8] * m[0] - m[6] * m[2]) + n.Z * (m[2] * m[3] - m[0] * m[5])),
                (float)(n.X * (m[3] * m[7] - m[4] * m[6]) + n.Y * (m[6] * m[1] - m[7] * m[0]) + n.Z * (m[0] * m[4] - m[1] * m[3]))));
        }
        return normals;
    }

    /// <summary>The pose with the extents of its vertices, for which it places them; <see cref="NotDrawn"/> when the mesh is too small, not finite or out of reach.</summary>
    /// <param name="smallest">As for <see cref="PoseLinkset"/>.</param>
    internal AnimeshPose Measured(RiggedMesh rigged, float smallest, CancellationToken cancellationToken) {
        Vector3 min = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity), max = -min;
        foreach (var v in Place(rigged, cancellationToken)) {
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) return NotDrawn;
            min = Vector3.Min(min, v); max = Vector3.Max(max, v);
        }
        var reach = Vector3.Max(max - Position, Position - min);
        return !(Longest(min, max) > smallest) || !(Math.Max(reach.X, Math.Max(reach.Y, reach.Z)) <= MaxReach) ? NotDrawn
            : new AnimeshPose { Reference = Reference, Position = Position, StoredPosition = StoredPosition, Rotation = Rotation, Palette = Palette, Min = min, Max = max };
    }

    private static float Longest(Vector3 min, Vector3 max) => Math.Max(max.X - min.X, Math.Max(max.Y - min.Y, max.Z - min.Z));

    /// <summary>
    /// Bounds of the posed mesh from its joints' boxes (<see cref="Rig.Followers"/>), without its vertices: never less than the vertices span, more where a vertex follows
    /// several joints or a joint turns its box. Null when a vertex is not finite.
    /// </summary>
    private static (Vector3 Min, Vector3 Max)? Bounds(Rig rig, bool mirror, double[] palette, Vector3 position) {
        Span<double> min = stackalloc double[3], max = stackalloc double[3], at = [position.X, position.Y, position.Z];
        min.Fill(double.PositiveInfinity); max.Fill(double.NegativeInfinity);
        double largest = 0;
        for (int j = 0; j < rig.Followers.Length; ++j) {
            var box = rig.Followers[j];
            if (box.IsEmpty) continue;
            var (low, high) = mirror ? (box.Max * -1, box.Min * -1) : (box.Min, box.Max);
            var matrix = palette.AsSpan(j * 12, 12);
            foreach (double value in matrix) if (!double.IsFinite(value)) return null;
            for (int axis = 0; axis < 3; ++axis) {
                double least = matrix[9 + axis], most = least, size = Math.Abs(least);
                foreach (var (from, to, row) in (ReadOnlySpan<(double, double, int)>)[(low.X, high.X, 0), (low.Y, high.Y, 3), (low.Z, high.Z, 6)]) {
                    double a = from * matrix[row + axis], b = to * matrix[row + axis];
                    least += Math.Min(a, b); most += Math.Max(a, b); size += Math.Max(Math.Abs(a), Math.Abs(b));
                }
                min[axis] = Math.Min(min[axis], least); max[axis] = Math.Max(max[axis], most); largest = Math.Max(largest, size);
            }
        }
        // The weights sum to 1, and a place is rounded, to single precision: some 2^-22 of the numbers added up.
        for (int axis = 0; axis < 3; ++axis) {
            double room = 1e-6 * (1 + largest + Math.Abs(at[axis]));
            min[axis] += at[axis] - room; max[axis] += at[axis] + room;
        }
        return (new Vector3((float)min[0], (float)min[1], (float)min[2]), new Vector3((float)max[0], (float)max[1], (float)max[2]));
    }

    /// <summary>
    /// The pose in a reuse key: the matrices themselves, so whatever changes the picture (the animation, another mesh's joint positions, the skeleton, the viewer's limits)
    /// changes the key, and nothing else does. The mesh is in the prim's own row.
    /// </summary>
    internal void WriteKey(Action<string> text, Action<long> number) {
        text("animesh"); number(Version);
        void Single(float value) => number(BitConverter.SingleToInt32Bits(value));
        Single(Position.X); Single(Position.Y); Single(Position.Z);
        if (StoredPosition != Position) { text("stored"); Single(StoredPosition.X); Single(StoredPosition.Y); Single(StoredPosition.Z); }
        number(Palette.Length);
        foreach (double value in Palette) number(BitConverter.DoubleToInt64Bits(value));
    }

    // ---- The linkset ------------------------------------------------------------------------------------------------------------

    /// <summary>The viewer's limits on an animated object that is not worn (<c>LLControlAvatar::getNewConstraintFixups</c>; the defaults of <c>AnimatedObjectsMaxLegalOffset</c> and
    /// <c>AnimatedObjectsMaxLegalSize</c>): its box is brought within this many metres of the root prim, and shrunk to this many on its longest side.</summary>
    internal const double MaxOffset = 3, MaxSize = 64;
    /// <summary>
    /// The viewer's limits hold the box of what each joint mainly moves, so a hostile skin can still throw vertices anywhere. A mesh that reaches farther than this from its
    /// root is not drawn: a region reads only the prims of its eight neighbours, so no picture of it would be whole.
    /// </summary>
    internal const double MaxReach = 256;
    /// <summary>A joint position nearer than this to the skeleton's own moves nothing (<c>LL_JOINT_TRESHOLD_POS_OFFSET</c>), and the viewer's padding of the box at the pelvis.</summary>
    private const double JointThreshold = 0.0001, BoxPadding = 0.25;

    /// <summary>One prim of the linkset with a rigged mesh.</summary>
    internal sealed record Part(SculptReference Reference, Rig Rig);

    private readonly record struct Placed(RowMatrix Matrix, Vec3 Position);

    /// <summary>
    /// Poses every rigged mesh of one linkset on one skeleton, from the rigs alone: no vertex is read. In the viewer's order: the skeleton at rest with its pelvis at the root (<c>LLAvatarAppearance::buildCharacter</c>),
    /// each joint moved to the position the linkset's meshes give it, of several meshes the one with the greatest id (<c>LLVector3OverrideMap::findActiveOverride</c>); the
    /// animation's frame, whose positions win over those (<c>LLJointStateBlender::blendJointStates</c>); the root at the root prim, turned by the inverse of the root mesh's bind
    /// shape rotation and then the prim's (<c>LLControlAvatar::matchVolumeTransform</c>); the two limits above; and each mesh through its bind shape, its inverse bind matrices
    /// and the joints, the weights blending. A joint the skeleton does not have is its first, the pelvis (<c>LLSkinningUtil::initJointNums</c>).
    /// </summary>
    /// <param name="rigs">Every distinct rigged mesh of the linkset, the root's included, by asset id: they share the skeleton.</param>
    /// <param name="root">The root prim's rigged mesh, or null when it has none.</param>
    /// <param name="frame">The animation's frame; null for the rest pose.</param>
    /// <param name="smallest">A mesh is drawn when its longest side passes this many metres: the size rule of a tile's prims (ADR 0044), on what is drawn.</param>
    /// <param name="stored"><paramref name="rootPosition"/> in the frame of the linkset's own region (<see cref="StoredPosition"/>); null where it is the same.</param>
    /// <returns>A pose for each of <paramref name="parts"/>, its extents only bounds until it is <see cref="Measured"/>; <see cref="NotDrawn"/> for one that the bounds
    /// already show to be too small or not finite.</returns>
    internal static AnimeshPose[] PoseLinkset(AvatarSkeleton skeleton, IReadOnlyDictionary<Guid, Rig> rigs, Rig root, AnimationFrame frame, Vector3 rootPosition,
            Quaternion rootRotation, IReadOnlyList<Part> parts, float smallest, CancellationToken cancellationToken, Vector3? stored = null) {
        int count = skeleton.Joints.Length;
        var positions = skeleton.Joints.Select(joint => joint.Position).ToArray();
        var rotations = skeleton.Joints.Select(joint => joint.Rotation).ToArray();
        positions[skeleton.Pelvis] = default;
        foreach (var (_, rig) in rigs.OrderBy(pair => pair.Key)) {
            var skin = rig.Skin;
            for (int i = 0; i < skin.JointPositions.Length; ++i)
                if (skeleton.Find(skin.JointNames[i]) is >= 0 and int joint && (skin.JointPositions[i] - skeleton.Joints[joint].Position).Length > JointThreshold)
                    positions[joint] = skin.JointPositions[i];
        }
        foreach (var joint in frame?.Joints ?? []) {
            if (joint.Rotation is { } rotation) rotations[joint.Joint] = RowMatrix.From(rotation);
            if (joint.Position is { } position) positions[joint.Joint] = position;
        }
        var facing = RowMatrix.From(new Quat(rootRotation.X, rootRotation.Y, rootRotation.Z, rootRotation.W));
        if (root != null) facing = InverseBindRotation(root.Skin.BindShape) * facing;

        // Joints from the root prim's place, the whole skeleton scaled from the pelvis down. A child's offset takes its parent's scale; its own scale is not inherited.
        Placed[] Joints(double scale) {
            var turned = new RowMatrix[count];
            var placed = new Placed[count];
            for (int j = 0; j < count; ++j) {
                var joint = skeleton.Joints[j];
                turned[j] = rotations[j] * (joint.Parent < 0 ? facing : turned[joint.Parent]);
                var at = joint.Parent < 0 ? facing.Apply(positions[j])
                    : turned[joint.Parent].Apply(positions[j] * (skeleton.Joints[joint.Parent].Scale * scale)) + placed[joint.Parent].Position;
                placed[j] = new Placed(turned[j].ScaledFirst(joint.Scale * scale), at);
            }
            return placed;
        }

        // The box the viewer holds to its limits: round the pelvis, and round each joint's own box of the vertices it mainly moves.
        var jointBoxes = JointBoxes(skeleton, parts);
        PointBox Extent(Placed[] placed) {
            var pelvis = placed[skeleton.Pelvis].Position;
            var padding = new Vec3(BoxPadding, BoxPadding, BoxPadding);
            var box = PointBox.Empty.With(pelvis - padding).With(pelvis + padding);
            foreach (var (joint, inner) in jointBoxes)
                for (int corner = 0; corner < 8; ++corner)
                    box = box.With(placed[joint].Matrix.Apply(new Vec3((corner & 1) == 0 ? inner.Min.X : inner.Max.X, (corner & 2) == 0 ? inner.Min.Y : inner.Max.Y,
                        (corner & 4) == 0 ? inner.Min.Z : inner.Max.Z)) + placed[joint].Position);
            return box;
        }
        double shrink = 1;
        var world = Joints(shrink);
        var extent = Extent(world);
        // The viewer corrects itself frame by frame; it settles at once but for the padding, which does not shrink.
        for (int i = 0; i < 4 && extent.Longest / shrink > MaxSize; ++i) {
            double next = shrink * MaxSize / extent.Longest;
            if (!double.IsFinite(next) || next == shrink) break;
            world = Joints(shrink = next);
            extent = Extent(world);
        }
        static double Beyond(double min, double max) => min > 0 ? -min : max < 0 ? -max : 0; // from the box's nearest side to the root prim
        var away = new Vec3(Beyond(extent.Min.X, extent.Max.X), Beyond(extent.Min.Y, extent.Max.Y), Beyond(extent.Min.Z, extent.Max.Z));
        double distance = away.Length;
        var pulled = distance > MaxOffset ? away * ((distance - MaxOffset) / distance) : default;

        var poses = new AnimeshPose[parts.Count];
        for (int i = 0; i < poses.Length; ++i) {
            cancellationToken.ThrowIfCancellationRequested();
            var (reference, rig) = parts[i];
            var palette = Combine(skeleton, rig.Skin, world, pulled);
            poses[i] = Bounds(rig, reference.Mirror, palette, rootPosition) is not var (min, max) || !(Longest(min, max) > smallest) ? NotDrawn
                : new AnimeshPose { Reference = reference, Position = rootPosition, StoredPosition = stored ?? rootPosition, Rotation = rootRotation, Palette = palette, Min = min, Max = max };
        }
        return poses;
    }

    /// <summary>For each joint of the skeleton that mainly moves a vertex, the box of those vertices and of the joint's own place in its bind frame: the viewer's boxes begin as a
    /// point there, not empty (<c>LLJointRiggingInfo</c>'s constructor), and a merge keeps it.</summary>
    private static Dictionary<int, PointBox> JointBoxes(AvatarSkeleton skeleton, IReadOnlyList<Part> parts) {
        var boxes = new Dictionary<int, PointBox>();
        foreach (var (reference, rig) in parts) {
            var main = rig.Main(reference.Mirror);
            for (int j = 0; j < main.Length; ++j) {
                if (main[j].IsEmpty) continue;
                int joint = JointOf(skeleton, rig.Skin, j);
                boxes[joint] = boxes.GetValueOrDefault(joint, new PointBox(default, default)).With(main[j].Min).With(main[j].Max);
            }
        }
        return boxes;
    }

    private static int JointOf(AvatarSkeleton skeleton, MeshSkin skin, int j) => skeleton.Find(skin.JointNames[j]) is >= 0 and int joint ? joint : skeleton.Pelvis;

    /// <summary>Bind shape, inverse bind matrix and posed joint as one 4 x 3 matrix a joint of the skin.</summary>
    private static double[] Combine(AvatarSkeleton skeleton, MeshSkin skin, Placed[] world, Vec3 pulled) {
        var palette = new double[skin.JointCount * 12];
        var (shape, shift) = Rig.Affine(skin.BindShape);
        for (int j = 0; j < skin.JointCount; ++j) {
            var joint = world[JointOf(skeleton, skin, j)];
            var inverse = skin.InverseBinds[j];
            // The viewer multiplies whole 4 x 4 matrices, so a last column that is not 0, 0, 0, 1 brings the joint's position in.
            Vec3 Row(int r) => joint.Matrix.X * inverse[r] + joint.Matrix.Y * inverse[r + 1] + joint.Matrix.Z * inverse[r + 2] + joint.Position * inverse[r + 3];
            var skinning = new RowMatrix(Row(0), Row(4), Row(8));
            var rows = shape * skinning;
            var offset = skinning.Apply(shift) + Row(12) + pulled;
            int at = j * 12;
            foreach (var row in (ReadOnlySpan<Vec3>)[rows.X, rows.Y, rows.Z, offset]) { palette[at++] = row.X; palette[at++] = row.Y; palette[at++] = row.Z; }
        }
        return palette;
    }

    /// <summary>
    /// The inverse of a bind shape matrix's rotation, its scale taken out row by row (<c>LLSkinningUtil::getUnscaledQuaternion</c>: a matrix that is too flat to invert is left
    /// as it is, and one that mirrors gives whatever the conversion to a quaternion gives).
    /// </summary>
    internal static RowMatrix InverseBindRotation(double[] bindShape) {
        static Vec3 Unit(Vec3 row) => row.Length > 0 ? row * (1 / row.Length) : row;
        static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        var (linear, _) = Rig.Affine(bindShape);
        Vec3 x = Unit(linear.X), y = Unit(linear.Y), z = Unit(linear.Z);
        double determinant = x.Dot(Cross(y, z));
        var m = new RowMatrix(x, y, z);
        if (Math.Abs(determinant) > 1e-6) {
            Vec3 a = Cross(y, z) * (1 / determinant), b = Cross(z, x) * (1 / determinant), c = Cross(x, y) * (1 / determinant);
            m = new RowMatrix(new Vec3(a.X, b.X, c.X), new Vec3(a.Y, b.Y, c.Y), new Vec3(a.Z, b.Z, c.Z));
        }
        return RowMatrix.From(ToQuaternion(m));
    }

    private static Quat ToQuaternion(RowMatrix m) {
        double trace = m.X.X + m.Y.Y + m.Z.Z;
        double x, y, z, w;
        if (trace > 0) (x, y, z, w) = (m.Y.Z - m.Z.Y, m.Z.X - m.X.Z, m.X.Y - m.Y.X, trace + 1);
        else if (m.X.X >= m.Y.Y && m.X.X >= m.Z.Z) (x, y, z, w) = (1 + m.X.X - m.Y.Y - m.Z.Z, m.X.Y + m.Y.X, m.X.Z + m.Z.X, m.Y.Z - m.Z.Y);
        else if (m.Y.Y >= m.Z.Z) (x, y, z, w) = (m.X.Y + m.Y.X, 1 + m.Y.Y - m.X.X - m.Z.Z, m.Y.Z + m.Z.Y, m.Z.X - m.X.Z);
        else (x, y, z, w) = (m.X.Z + m.Z.X, m.Y.Z + m.Z.Y, 1 + m.Z.Z - m.X.X - m.Y.Y, m.X.Y - m.Y.X);
        return Quat.TryNormalize(x, y, z, w) ?? Quat.Identity;
    }
}
