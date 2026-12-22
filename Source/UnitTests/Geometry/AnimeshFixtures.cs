using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Geometry;

/// <summary>A box of a test rig, in the metres it is modelled in (the skeleton's root at the origin), every vertex following the same joints.</summary>
internal sealed record RigBox(Vector3 Min, Vector3 Max, params (int Joint, double Weight)[] Weights);

/// <summary>One joint's keys of a test animation; times in seconds.</summary>
internal sealed record RigTrack(string Joint, (float Time, Quaternion Rotation)[] Rotations = null, (float Time, Vector3 Position)[] Positions = null, int Priority = 3);

/// <summary>
/// Rigged meshes and keyframe animations written for tests from the formats' description (viewer <c>llmodel.cpp</c>, <c>llkeyframemotion.cpp</c>), apart from the production
/// readers. The bind positions are sums of the skeleton file's offsets, done by hand: the pelvis at 1.067 m, the torso 0.084 - 0.084 + 0.084 above it.
/// </summary>
internal static class AnimeshFixtures {
    internal const sbyte MeshAssetType = 49, AnimationAssetType = 20;
    internal static readonly Vector3 PelvisBind = new(0, 0, 1.067f), TorsoBind = new(0, 0, 1.151f), ChestBind = new(-0.015f, 0, 1.356f);

    internal static Quaternion About(char axis, double degrees) {
        float s = (float)Math.Sin(degrees * Math.PI / 360), c = (float)Math.Cos(degrees * Math.PI / 360);
        return new Quaternion(axis == 'x' ? s : 0, axis == 'y' ? s : 0, axis == 'z' ? s : 0, c);
    }

    internal static List<object> Matrix(params double[] numbers) => numbers.Cast<object>().ToList();
    internal static List<object> Translation(Vector3 t) => Matrix(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, t.X, t.Y, t.Z, 1);

    /// <summary>The skin block's map for a mesh modelled in <paramref name="min"/> to <paramref name="max"/>.</summary>
    internal static LlsdMap Skin(string[] joints, Vector3[] binds, Vector3 min, Vector3 max, Vector3[] overrides = null) {
        Vector3 size = max - min, centre = (min + max) * 0.5f;
        var skin = new LlsdMap()
            .With("joint_names", joints.Cast<object>().ToList())
            .With("inverse_bind_matrix", binds.Select(b => (object)Translation(-b)).ToList())
            .With("bind_shape_matrix", Matrix(size.X, 0, 0, 0, 0, size.Y, 0, 0, 0, 0, size.Z, 0, centre.X, centre.Y, centre.Z, 1));
        if (overrides != null) skin.With("alt_inverse_bind_matrix", overrides.Select(o => (object)Translation(o)).ToList()).With("pelvis_offset", 0.0);
        return skin;
    }

    internal static byte[] Weights(IEnumerable<(int Joint, double Weight)[]> vertices) {
        var bytes = new List<byte>();
        foreach (var influences in vertices) {
            foreach (var (joint, weight) in influences) {
                ushort w = (ushort)Math.Round(weight * 65535);
                bytes.AddRange([(byte)joint, (byte)w, (byte)(w >> 8)]);
            }
            if (influences.Length < 4) bytes.Add(0xFF);
        }
        return [.. bytes];
    }

    internal static (Vector3 Min, Vector3 Max) Bounds(IEnumerable<RigBox> boxes) => (boxes.Select(b => b.Min).Aggregate(Vector3.Min), boxes.Select(b => b.Max).Aggregate(Vector3.Max));

    private static readonly int[] BoxTriangles = [0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5];

    /// <summary>The boxes as one face, each closed and facing outwards, positions normalised into the unit box.</summary>
    internal static LlsdMap Face(IReadOnlyList<RigBox> boxes, bool weights = true) {
        var (min, max) = Bounds(boxes);
        var points = new List<(int, int, int)>(); var indices = new List<int>();
        int Sample(float v, float lo, float hi) => (int)Math.Round((v - lo) / (hi - lo) * 65535d);
        foreach (var box in boxes) {
            int first = points.Count;
            for (int i = 0; i < 8; ++i)
                points.Add((Sample((i & 1) == 0 ? box.Min.X : box.Max.X, min.X, max.X), Sample((i & 2) == 0 ? box.Min.Y : box.Max.Y, min.Y, max.Y),
                    Sample((i & 4) == 0 ? box.Min.Z : box.Max.Z, min.Z, max.Z)));
            foreach (int k in BoxTriangles) indices.Add(first + k);
        }
        var face = MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]);
        return weights ? face.With("Weights", Weights(boxes.SelectMany(b => Enumerable.Repeat(b.Weights, 8)))) : face;
    }

    /// <summary>A mesh asset with a skin block after its faces.</summary>
    internal static byte[] Asset(IEnumerable<object> faces, byte[] skinBlock) {
        var high = MeshTestAssets.Block(faces);
        return MeshTestAssets.Asset(high, new LlsdMap().With("skin", new LlsdMap().With("offset", high.Length).With("size", skinBlock.Length)), skinBlock);
    }
    internal static byte[] SkinBlock(LlsdMap skin) => MeshTestAssets.Compress([.. MeshTestAssets.Marker, .. MeshTestAssets.Llsd(skin)]);

    internal static byte[] Rigged(string[] joints, Vector3[] binds, IReadOnlyList<RigBox> boxes, Vector3[] overrides = null, Func<LlsdMap, LlsdMap> edit = null) {
        var (min, max) = Bounds(boxes);
        var skin = Skin(joints, binds, min, max, overrides);
        return Asset([Face(boxes)], SkinBlock(edit == null ? skin : edit(skin)));
    }

    /// <summary>The map with one value replaced, or removed when null.</summary>
    internal static LlsdMap With(LlsdMap map, string key, object value) {
        var copy = new LlsdMap();
        foreach (var entry in map) if (entry.Key != key) copy.Add(entry);
        return value == null ? copy : copy.With(key, value);
    }

    /// <summary>
    /// A creature 1 m square and 1 m high that is a quarter of the way up a plain avatar: a body at the pelvis and an arm 6 m along x that follows the torso. The bodies'
    /// middle is at the pelvis's height, so at rest the creature lies round its root prim.
    /// </summary>
    internal static readonly RigBox[] Creature = [
        new(new Vector3(-1, -1, 0.567f), new Vector3(1, 1, 1.567f), (0, 1)),
        new(new Vector3(1, -0.5f, 0.867f), new Vector3(7, 0.5f, 1.267f), (1, 1)),
    ];
    internal static readonly string[] CreatureJoints = ["mPelvis", "mTorso"];
    internal static readonly Vector3[] CreatureBinds = [PelvisBind, TorsoBind];
    internal static byte[] CreatureAsset(Vector3[] overrides = null) => Rigged(CreatureJoints, CreatureBinds, Creature, overrides);

    /// <summary>The boxes and, among their vertices, one that no triangle names and that a third joint, with a tenth of its weight, throws a tenth of <paramref name="down"/> metres down.</summary>
    internal static byte[] WithStrayVertex(RigBox[] boxes, double down) {
        var (min, max) = Bounds(boxes);
        var points = new List<(int, int, int)>(); var indices = new List<int>(); var weights = new List<(int, double)[]>();
        int Sample(float v, float lo, float hi) => (int)Math.Round((v - lo) / (hi - lo) * 65535d);
        foreach (var box in boxes) {
            int first = points.Count;
            for (int i = 0; i < 8; ++i) {
                points.Add((Sample((i & 1) == 0 ? box.Min.X : box.Max.X, min.X, max.X), Sample((i & 2) == 0 ? box.Min.Y : box.Max.Y, min.Y, max.Y), Sample((i & 4) == 0 ? box.Min.Z : box.Max.Z, min.Z, max.Z)));
                weights.Add(box.Weights);
            }
            foreach (int k in BoxTriangles) indices.Add(first + k);
            if (first == 0) { points.Add((9, 9, 9)); weights.Add([(2, 0.1), (0, 0.9)]); }
        }
        var face = MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]).With("Weights", Weights(weights));
        return Asset([face], SkinBlock(Skin([.. CreatureJoints, "mChest"], [.. CreatureBinds, new Vector3(0, 0, (float)down)], min, max)));
    }

    /// <summary>A mesh about as large as a rigged mesh may be, 131,040 triangles and 87,360 vertices: twice a row of 5,460 slabs, 8 m long and 2 m wide, on the pelvis.</summary>
    internal static byte[] LargestAsset() {
        RigBox[] row = [.. Enumerable.Range(0, 5460).Select(i => new RigBox(new(-4 + i * 8 / 5460f, -1, 0.8f + i % 7 * 0.01f), new(-4 + (i + 1) * 8 / 5460f, 1, 1.3f + i % 5 * 0.013f), (0, 1)))];
        var (min, max) = Bounds(row);
        var face = Face(row);
        return Asset([face, face], SkinBlock(Skin(["mPelvis"], [PelvisBind], min, max)));
    }

    // ---- Animations -------------------------------------------------------------------------------------------------------------

    private static ushort Quantize(double value, double lower, double upper) => (ushort)Math.Round((value - lower) / (upper - lower) * 65535);

    /// <summary>A version 1.0 animation; <paramref name="constraints"/> are appended as given after their count.</summary>
    internal static byte[] Animation(float duration, bool loop, float loopIn, IEnumerable<RigTrack> tracks, string emote = "", int constraintCount = 0, byte[] constraints = null,
            float loopOut = float.NaN, int handPose = 0, int priority = 3) {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Text(string text) { writer.Write(Encoding.ASCII.GetBytes(text)); writer.Write((byte)0); }
        var list = tracks.ToList();
        writer.Write((ushort)1); writer.Write((ushort)0); writer.Write(priority); writer.Write(duration); Text(emote);
        writer.Write(loopIn); writer.Write(float.IsNaN(loopOut) ? duration : loopOut); writer.Write(loop ? 1 : 0);
        writer.Write(0.3f); writer.Write(0.3f); writer.Write(handPose); writer.Write(list.Count);
        foreach (var track in list) {
            Text(track.Joint); writer.Write(track.Priority);
            writer.Write(track.Rotations?.Length ?? 0);
            foreach (var (time, q) in track.Rotations ?? []) {
                float sign = q.W < 0 ? -1 : 1;
                writer.Write(Quantize(time, 0, duration));
                writer.Write(Quantize(q.X * sign, -1, 1)); writer.Write(Quantize(q.Y * sign, -1, 1)); writer.Write(Quantize(q.Z * sign, -1, 1));
            }
            writer.Write(track.Positions?.Length ?? 0);
            foreach (var (time, p) in track.Positions ?? []) {
                writer.Write(Quantize(time, 0, duration));
                writer.Write(Quantize(p.X, -5, 5)); writer.Write(Quantize(p.Y, -5, 5)); writer.Write(Quantize(p.Z, -5, 5));
            }
        }
        writer.Write(constraintCount); writer.Write(constraints ?? []);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>An animation that holds the creature's arm turned about z by <paramref name="degrees"/> from its first key to its last.</summary>
    internal static byte[] ArmTurned(double degrees, bool loop = true) =>
        Animation(2, loop, 0, [new RigTrack("mTorso", [(0, About('z', degrees)), (2, About('z', degrees))])]);

    /// <summary>A prim's extra parameters: the mesh and, for a root, the animated mark.</summary>
    internal static byte[] ExtraParams(Guid? mesh, byte flags = 0, uint? mark = null) {
        var bytes = new List<byte> { (byte)((mesh == null ? 0 : 1) + (mark == null ? 0 : 1)) };
        if (mesh is Guid id) { bytes.AddRange([0x30, 0, 17, 0, 0, 0]); bytes.AddRange(id.ToByteArray(bigEndian: true)); bytes.Add((byte)(5 | flags)); }
        if (mark is uint word) {
            var value = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(value, word);
            bytes.AddRange([0x70, 0, 4, 0, 0, 0, .. value]);
        }
        return [.. bytes];
    }

    internal static AvatarSkeleton Skeleton => AvatarSkeleton.Standard;

    /// <summary>
    /// The linkset's meshes posed as the renderer poses them, bounds first and then their vertices; the bounds of what is drawn must hold it.
    /// </summary>
    internal static AnimeshPose[] PoseLinkset(IReadOnlyDictionary<Guid, RiggedMesh> meshes, RiggedMesh root, AnimationFrame frame, Vector3 place, Quaternion rotation,
            IReadOnlyList<(SculptReference Reference, RiggedMesh Mesh)> parts, float smallest = 1) {
        var bounded = AnimeshPose.PoseLinkset(Skeleton, meshes.ToDictionary(m => m.Key, m => m.Value.Rig), root?.Rig, frame, place, rotation,
            parts.Select(part => new AnimeshPose.Part(part.Reference, part.Mesh.Rig)).ToArray(), smallest, CancellationToken.None);
        return bounded.Select((pose, i) => {
            if (pose.Omitted) return pose;
            var exact = pose.Measured(parts[i].Mesh, smallest, CancellationToken.None);
            if (!exact.Omitted)
                Assert.That(Vector3.Min(pose.Min, exact.Min) == pose.Min && Vector3.Max(pose.Max, exact.Max) == pose.Max, Is.True, $"{pose.Min} to {pose.Max} does not hold {exact.Min} to {exact.Max}");
            return exact;
        }).ToArray();
    }
}
