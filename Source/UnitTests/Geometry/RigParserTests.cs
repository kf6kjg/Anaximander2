using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Anaximander.Eep;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;
using static UnitTests.Geometry.AnimeshFixtures;

namespace UnitTests.Geometry;

/// <summary>
/// ADR 0092: the two readers of what an animated object is posed from, on hostile and damaged input as well as good, and the skeleton file. Both keep their bounds with
/// the limits of a cell size asked for (ADR 0093), which change no input limit.
/// </summary>
[TestFixture]
public class RigParserTests {
    private static RiggedMeshResult Parse(byte[] asset, MeshLimits limits = null, CancellationToken token = default) => MeshAssetParser.ParseRigged(asset, limits ?? MeshLimits.Default, token);
    private static AnimationFrame Read(byte[] asset, MeshLimits limits = null, CancellationToken token = default) =>
        KeyframeAnimation.ReadLoopStart(asset, Skeleton, limits ?? MeshLimits.Default, token);
    private static RiggedMeshResult ParseEdited(Func<LlsdMap, LlsdMap> edit) => Parse(Rigged(CreatureJoints, CreatureBinds, Creature, edit: edit));

    // ---- The skeleton -----------------------------------------------------------------------------------------------------------

    [Test]
    public void TheSkeletonFileStandsBesideTheApplicationAndHoldsTheViewersSkeleton() {
        Assert.That(File.Exists(Path.Combine(AppContext.BaseDirectory, "linden", "character", "avatar_skeleton.xml")), Is.True, "the LibreMetaverse package's content file is copied to the output");
        var joints = Skeleton.Joints;
        Assert.That((joints.Count(j => j.IsBone), joints.Count(j => !j.IsBone)), Is.EqualTo((133, 26)));
        Assert.That(Skeleton.Pelvis, Is.Zero, "the viewer numbers the pelvis first, which is where a joint it does not know goes");
        Assert.That(joints[Skeleton.Find("mPelvis")].Position, Is.EqualTo(new Vec3(0, 0, 1.067)));
        Assert.That(joints[joints[Skeleton.Find("mTorso")].Parent].Name, Is.EqualTo("mSpine2"));
        Assert.That(joints.Select((j, i) => j.Parent < i), Has.All.True, "parents first");
        Assert.That(Skeleton.Find("hip"), Is.EqualTo(Skeleton.Pelvis), "an alias");
        Assert.That(Skeleton.Find("avatar_mTorso"), Is.EqualTo(Skeleton.Find("mTorso")));
        Assert.That(joints[Skeleton.Find("PELVIS")], Has.Property("IsBone").False.And.Property("Scale").EqualTo(new Vec3(0.12, 0.16, 0.17)));
        Assert.That(new[] { "", "mRoot", "Chest", "nothing" }.Select(Skeleton.Find), Has.All.EqualTo(-1));
    }

    [TestCase("<linden_skeleton/>")]
    [TestCase("<other/>")]
    [TestCase("<linden_skeleton><bone name='mPelvis' pos='0 0' rot='0 0 0' scale='1 1 1'/></linden_skeleton>")]
    [TestCase("<linden_skeleton><bone name='mPelvis' pos='0 0 NaN' rot='0 0 0' scale='1 1 1'/></linden_skeleton>")]
    public void AnUnusableSkeletonFileIsRefused(string xml) =>
        Assert.Throws<InvalidDataException>(() => AvatarSkeleton.Load(new MemoryStream(Encoding.UTF8.GetBytes(xml))));

    // ---- Skin and weights -------------------------------------------------------------------------------------------------------

    [Test]
    public void ARiggedMeshKeepsEveryVertexItsWeightsAndItsSkin() {
        var result = Parse(CreatureAsset([new(0, 0, 1.067f), new(3, 0, 0)]));
        Assert.That((result.Status, result.Detail), Is.EqualTo((RigStatus.Rigged, (string)null)));
        var rig = result.Mesh;
        Assert.That((rig.Mesh.Vertices.Length, rig.Mesh.Triangles.Length), Is.EqualTo((16, 24)), "nothing is simplified");
        Assert.That(rig.Joints.Chunk(4).Select(j => j[0]), Is.EqualTo(Enumerable.Repeat((byte)0, 8).Concat(Enumerable.Repeat((byte)1, 8))));
        Assert.That(rig.Weights.Chunk(4).Select(w => w.Sum()), Has.All.EqualTo(1).Within(1e-6));
        Assert.That(rig.Skin.JointNames, Is.EqualTo(CreatureJoints));
        Assert.That(rig.Skin.JointPositions, Is.EqualTo(new[] { new Vec3(0, 0, 1.067f), new Vec3(3, 0, 0) }));
        Assert.That(rig.Skin.BindShape[..3], Is.EqualTo(new double[] { 8, 0, 0 }));
    }

    [Test]
    public void WeightsAreReadAsTheViewerReadsThem() {
        // Four influences need no end mark, a weight is clamped to 0.001 to 0.999 and divided by the sum, a joint past the list is the last, no influence is the first joint.
        byte[] weights = [
            0, 0xFF, 0x3F, 1, 0xFF, 0x3F, 2, 0xFF, 0x3F, 1, 0xFF, 0x3F,
            1, 0, 0, 2, 0, 0, 0xFF,
            200, 0xFF, 0xFF, 0xFF,
            0xFF,
        ];
        var points = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (65535, 65535, 0), (0, 65535, 0) };
        var face = MeshTestAssets.Face(points, [0, 1, 2, 0, 2, 3]).With("Weights", (byte[])[.. weights, 7, 7]); // bytes after the last vertex are ignored
        var skin = Skin(["mPelvis", "mTorso", "mChest"], [PelvisBind, TorsoBind, ChestBind], Vector3.Zero, Vector3.One);
        var rig = Parse(Asset([face], SkinBlock(skin))).Mesh;
        Assert.That(rig.Joints, Is.EqualTo(new byte[] { 0, 1, 2, 1, 1, 2, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.That(rig.Weights, Is.EqualTo(new[] { .25f, .25f, .25f, .25f, .5f, .5f, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }).Within(1e-6));
        // Cut anywhere, the weights no longer cover the vertices.
        for (int cut = 1; cut < weights.Length; ++cut) {
            var damaged = Parse(Asset([With(face, "Weights", weights[..cut])], SkinBlock(skin)));
            Assert.That((damaged.Status, damaged.Mesh), Is.EqualTo((RigStatus.Damaged, (RiggedMesh)null)), $"weights cut at {cut}");
        }
        // A face without weights shows nothing in the viewer and is left out; a mesh with no other is damaged.
        var bare = MeshTestAssets.Face(points, [0, 1, 2]);
        var two = Parse(Asset([bare, face], SkinBlock(skin))).Mesh;
        Assert.That(two.Mesh.Triangles.Select(t => t.Face), Is.EqualTo(new[] { 1, 1 }));
        Assert.That(Parse(Asset([bare], SkinBlock(skin))).Status, Is.EqualTo(RigStatus.Damaged));
    }

    [Test]
    public void AMeshWithoutASkinTheViewerCanReadIsNotRigged() {
        var face = Face(Creature);
        Assert.That(Parse(MeshTestAssets.Asset([face])), Is.EqualTo(RiggedMeshResult.NotRigged(null)), "weights without a skin");
        Assert.That(Parse(MeshTestAssets.Asset([MeshTestAssets.Quad()])).Status, Is.EqualTo(RigStatus.NotRigged));
        var good = SkinBlock(Skin(CreatureJoints, CreatureBinds, Vector3.Zero, Vector3.One));
        foreach (var (name, block) in new (string, byte[])[] {
            ("cut zlib", good[..^6]), ("no zlib", [1, 2, 3, 4]), ("not a map", MeshTestAssets.Compress(MeshTestAssets.Llsd(new List<object> { 1 }))),
            ("cut map", MeshTestAssets.Compress(MeshTestAssets.Llsd(Skin(CreatureJoints, CreatureBinds, Vector3.Zero, Vector3.One))[..^40])),
        }) {
            var result = Parse(Asset([face], block));
            Assert.That((result.Status, result.Mesh), Is.EqualTo((RigStatus.NotRigged, (RiggedMesh)null)), name);
            Assert.That(result.Detail, Is.Not.Null, name + " is worth a warning");
        }
        foreach (var descriptor in new[] { (-1, 40), (0, 0), (int.MaxValue, 40), (9, int.MaxValue) }) {
            var asset = MeshTestAssets.Asset([face], new LlsdMap().With("skin", new LlsdMap().With("offset", descriptor.Item1).With("size", descriptor.Item2)));
            Assert.That(Parse(asset).Status, Is.EqualTo(RigStatus.NotRigged), descriptor.ToString());
        }
        foreach (var broken in new byte[][] { null, [], [1, 2, 3], MeshTestAssets.FixtureBytes("truncated-zlib.llmesh"), MeshTestAssets.FixtureBytes("decompression-bomb.llmesh") })
            Assert.That(Parse(broken), Is.EqualTo(RiggedMeshResult.NotRigged(null)), "the ordinary path names what is wrong with the mesh itself");
    }

    [Test]
    public void ASkinThatMakesNoSenseIsDamagedAndNeverPosed() {
        var matrix = Translation(Vector3.Zero);
        void Damaged(Func<LlsdMap, LlsdMap> edit, string why) {
            var result = ParseEdited(edit);
            Assert.That((result.Status, result.Mesh, result.Detail == null), Is.EqualTo((RigStatus.Damaged, (RiggedMesh)null, false)), why);
        }
        Damaged(s => With(s, "joint_names", null), "no joints");
        Damaged(s => With(s, "joint_names", new List<object>()), "an empty list of joints");
        Damaged(s => With(s, "joint_names", new List<object> { "mPelvis" }), "fewer names than matrices");
        Damaged(s => With(s, "inverse_bind_matrix", new List<object> { matrix }), "fewer matrices than names");
        Damaged(s => With(s, "inverse_bind_matrix", null), "no matrices");
        Damaged(s => With(s, "bind_shape_matrix", null), "no bind shape");
        Damaged(s => With(s, "bind_shape_matrix", matrix.Take(15).ToList()), "a short matrix");
        Damaged(s => With(s, "bind_shape_matrix", matrix.Append(0.0).ToList()), "a long matrix");
        Damaged(s => With(s, "bind_shape_matrix", matrix.Skip(1).Prepend(double.NaN).ToList()), "a number that is none");
        Damaged(s => With(s, "bind_shape_matrix", matrix.Skip(1).Prepend(1e300).ToList()), "a number the viewer's single precision cannot hold");
        Damaged(s => With(s, "joint_names", Enumerable.Range(0, 256).Select(i => (object)("j" + i)).ToList()), "more joints than a weight can name");
        Damaged(s => With(s, "joint_names", new List<object> { "mPelvis", new string('x', 129) }), "a long name");
        // Joint positions of another number than the joints are ignored, as in the viewer.
        var ignored = ParseEdited(s => s.With("alt_inverse_bind_matrix", new List<object> { matrix }));
        Assert.That((ignored.Status, ignored.Mesh.Skin.JointPositions.Length), Is.EqualTo((RigStatus.Rigged, 0)));
        // The largest skin a mesh can have is read; a weight past the viewer's 110 joints counts for the last of them.
        var names = Enumerable.Range(0, 255).Select(i => "j" + i).ToArray();
        var full = Rigged(names, new Vector3[255], [new RigBox(Vector3.Zero, Vector3.One, (254, 1))], new Vector3[255]);
        Assert.That(Parse(full).Mesh.Joints[0], Is.EqualTo(MeshSkin.MaxDrawnJoints - 1));
    }

    [Test]
    public void SkinBombsAndLimitsAreRefusedWithoutUnlimitedDetailChangingThem() {
        var bomb = MeshTestAssets.Compress([.. MeshTestAssets.Llsd(new LlsdMap().With("x", new byte[4 << 20]))]);
        foreach (var limits in new[] { MeshLimits.Default, MeshLimits.Unlimited }) {
            var result = Parse(Asset([Face(Creature)], bomb), limits);
            Assert.That((result.Status, result.Mesh), Is.EqualTo((RigStatus.Damaged, (RiggedMesh)null)));
            Assert.That(Parse(Asset([Face(Creature)], new byte[(1 << 20) + 1]), limits).Status, Is.EqualTo(RigStatus.Damaged), "more compressed bytes than a skin may have");
        }
        var nested = new List<object>(); for (int i = 0; i < 40; ++i) nested = [nested];
        Assert.That(ParseEdited(s => s.With("deep", nested)).Status, Is.EqualTo(RigStatus.Damaged));
        Assert.That(ParseEdited(s => s.With("many", Enumerable.Repeat((object)1, 20000).ToList())).Status, Is.EqualTo(RigStatus.Damaged));
        Assert.That(Parse(CreatureAsset(), MeshLimits.Default with { MaxPosedTriangles = 23 }).Status, Is.EqualTo(RigStatus.Damaged));
        Assert.That(Parse(CreatureAsset(), MeshLimits.Default with { MaxPosedVertices = 15 }).Status, Is.EqualTo(RigStatus.Damaged));
        Assert.Throws<ArgumentOutOfRangeException>(() => Parse(CreatureAsset(), MeshLimits.Default with { MaxSkinJoints = 256 }));
        Assert.That((MeshLimits.Unlimited.MaxPosedTriangles, MeshLimits.Default.MaxPosedTriangles), Is.EqualTo((MeshLimits.Default.MaxTotalTriangles, MeshLimits.Default.MaxTotalTriangles)));
    }

    [Test]
    public void EveryTruncationAndManyCorruptionsOfARiggedAssetEndInAnAnswer() {
        var asset = CreatureAsset([new(0, 0, 1.067f), new(3, 0, 0)]);
        for (int cut = 0; cut < asset.Length; ++cut) Assert.That(Parse(asset[..cut]).Mesh, Is.Null, $"cut at {cut}");
        var random = new System.Random(92);
        for (int i = 0; i < 3000; ++i) {
            var copy = (byte[])asset.Clone();
            for (int k = 0; k < 1 + i % 4; ++k) copy[random.Next(copy.Length)] = (byte)random.Next(256);
            Assert.DoesNotThrow(() => Parse(copy));
        }
        // The same below the compression, where a change reaches the skin's reader and the weights'.
        var skin = MeshTestAssets.Llsd(Skin(CreatureJoints, CreatureBinds, Vector3.Zero, Vector3.One, [new(0, 0, 1), new(3, 0, 0)]));
        var faces = MeshTestAssets.Llsd(new List<object> { Face(Creature) });
        for (int i = 0; i < 3000; ++i) {
            var (s, f) = ((byte[])skin.Clone(), (byte[])faces.Clone());
            var target = i % 2 == 0 ? s : f;
            for (int k = 0; k < 1 + i % 3; ++k) target[random.Next(target.Length)] = (byte)random.Next(256);
            var block = MeshTestAssets.Compress(s); var high = MeshTestAssets.Compress(f);
            var corrupt = MeshTestAssets.Asset(high, new LlsdMap().With("skin", new LlsdMap().With("offset", high.Length).With("size", block.Length)), block);
            Assert.DoesNotThrow(() => {
                var result = Parse(corrupt);
                // What parses can be posed or refused, never fail.
                if (result.Mesh is { } mesh)
                    PoseLinkset(new Dictionary<Guid, RiggedMesh> { [Guid.NewGuid()] = mesh }, mesh, null, new Vector3(128, 128, 30), Quaternion.Identity,
                        [(new SculptReference(Guid.NewGuid(), 5, i % 3 == 0, false), mesh)]);
            });
        }
    }

    [Test]
    public void CancellationIsSeenInEveryStageOfBothReaders() {
        var animation = ArmTurned(90);
        foreach (var stage in new[] { MeshStage.Header, MeshStage.Inflate, MeshStage.Skin, MeshStage.Llsd, MeshStage.Weights, MeshStage.Animation }) {
            using var source = new CancellationTokenSource();
            bool reached = false;
            var limits = MeshLimits.Default with { Checkpoint = (at, _) => { if (at == stage) { reached = true; source.Cancel(); } } };
            Assert.Throws<OperationCanceledException>(() => { if (stage == MeshStage.Animation) Read(animation, limits, source.Token); else Parse(CreatureAsset(), limits, source.Token); }, stage.ToString());
            Assert.That(reached, Is.True);
        }
    }

    // ---- Animations -------------------------------------------------------------------------------------------------------------

    private static JointFrame Only(AnimationFrame frame) { Assert.That(frame.Failure, Is.Null); return frame.Joints.Single(); }
    private static void AssertTurn(Quat? actual, char axis, double degrees) {
        var expected = About(axis, degrees); var q = actual.Value;
        Assert.That(Math.Abs(q.X * expected.X + q.Y * expected.Y + q.Z * expected.Z + q.W * expected.W), Is.EqualTo(1).Within(1e-7), $"{q} is not {degrees} degrees about {axis}");
        Assert.That(q.LengthSquared, Is.EqualTo(1).Within(1e-9));
    }

    [Test]
    public void TheFrameIsTheLoopsStartAndTimeZeroWithoutALoop() {
        (float, Quaternion)[] keys = [(0, Quaternion.Identity), (1, About('z', 40)), (2, About('z', 80))];
        (float, Vector3)[] places = [(0, new(1, 0, 0)), (2, new(1, 4, 0))];
        var looping = Only(Read(Animation(2, true, 0.5f, [new RigTrack("mTorso", keys, places)])));
        AssertTurn(looping.Rotation, 'z', 20);
        Assert.That(looping.Position.Value.Near(new Vec3(1, 1, 0), 3e-4), Is.True, looping.Position.ToString());
        var once = Only(Read(Animation(2, false, 0.5f, [new RigTrack("mTorso", keys, places)])));
        AssertTurn(once.Rotation, 'z', 0);
        Assert.That(once.Position.Value.Near(new Vec3(1, 0, 0), 3e-4), Is.True);
        // Loop points out of the track take its ends; an animation of no length has one moment.
        AssertTurn(Only(Read(Animation(2, true, 50, [new RigTrack("mTorso", keys)]))).Rotation, 'z', 80);
        AssertTurn(Only(Read(Animation(2, true, -3, [new RigTrack("mTorso", [(0.5f, About('z', 10)), (1, About('z', 40))])]))).Rotation, 'z', 10);
    }

    [Test]
    public void KeysAreSortedAsTheViewersMapSortsThemAndInterpolatedTheShortWay() {
        // Out of order in the file, with two keys at one time: the later in the file counts.
        var mixed = Only(Read(Animation(2, true, 1, [new RigTrack("mTorso", [(2, About('x', 90)), (0.5f, About('x', 10)), (1.5f, About('x', 99)), (0, About('x', 45)), (1.5f, About('x', 30))])])));
        AssertTurn(mixed.Rotation, 'x', 20);
        // 170 and -170 degrees are 20 degrees apart through 180.
        var across = Only(Read(Animation(2, true, 1, [new RigTrack("mTorso", [(0, About('z', 170)), (2, About('z', -170))])])));
        AssertTurn(across.Rotation, 'z', 180);
        // A track named twice keeps its first; one the skeleton does not have is passed over; a joint without keys stays as it is.
        var odd = Read(Animation(1, true, 0, [new RigTrack("mTorso", [(0, About('y', 5))]), new RigTrack("mTorso", [(0, About('y', 50))]), new RigTrack("tentacle", [(0, About('y', 5))]), new RigTrack("mHead")]));
        Assert.That(odd.Joints.Select(j => (Skeleton.Joints[j.Joint].Name, j.Rotation.HasValue, j.Position.HasValue)), Is.EqualTo(new[] { ("mTorso", true, false), ("mHead", false, false) }));
        AssertTurn(odd.Joints[0].Rotation, 'y', 5);
    }

    [Test]
    public void TheOldFormatHoldsAnglesAndMetres() {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0); writer.Write((ushort)1); writer.Write(2); writer.Write(1f); writer.Write((byte)0);
        writer.Write(0f); writer.Write(1f); writer.Write(1); writer.Write(0f); writer.Write(0f); writer.Write(0); writer.Write(1);
        writer.Write(Encoding.ASCII.GetBytes("mTorso\0")); writer.Write(2);
        writer.Write(1); foreach (float f in new[] { 0f, 0f, 0f, 30f }) writer.Write(f);
        writer.Write(1); foreach (float f in new[] { 0f, 1f, 2f, 9f }) writer.Write(f);
        writer.Write(0);
        var frame = Only(Read(stream.ToArray()));
        AssertTurn(frame.Rotation, 'z', 30);
        Assert.That(frame.Position, Is.EqualTo(new Vec3(1, 2, 5)), "clamped to 5 m, as the viewer clamps it");
    }

    [Test]
    public void AnAnimationTheViewerRefusesHasNoFrame() {
        RigTrack[] arm = [new("mTorso", [(0, About('z', 10))])];
        var good = Animation(1, true, 0, arm);
        byte[] Patched(int at, params byte[] bytes) { var copy = (byte[])good.Clone(); bytes.CopyTo(copy, at); return copy; }
        byte[] Constraint(byte chain, byte type, string source, string target) =>
            [chain, type, .. Encoding.ASCII.GetBytes(source.PadRight(16, '\0')), .. new byte[12], .. Encoding.ASCII.GetBytes(target.PadRight(16, '\0')), .. new byte[40]];
        // Offsets in the fixture: version 0, priority 4, duration 8, emote 12, loop 13 and 17, flag 21, ease 25 and 29, hand pose 33, joints 37, name 41, priority 48, keys 52.
        foreach (var (why, asset) in new (string, byte[])[] {
            ("empty", []), ("another version", Patched(0, 2)), ("a priority below -1", Patched(4, 0xFE, 0xFF, 0xFF, 0xFF)),
            ("too long", Animation(61, true, 0, arm)), ("no duration", Patched(8, 0, 0, 0xC0, 0x7F)), ("a loop point that is no number", Patched(13, 0, 0, 0x80, 0x7F)),
            ("a hand pose past the list", Animation(1, true, 0, arm, handPose: 15)), ("no joints", Animation(1, true, 0, [])),
            ("a negative number of joints", Patched(37, 0xFF, 0xFF, 0xFF, 0xFF)), ("217 joints", Animation(1, true, 0, Enumerable.Range(0, 217).Select(i => new RigTrack("j" + i)))),
            ("the root", Animation(1, true, 0, [new RigTrack("mRoot")])), ("a joint's priority below -1", Animation(1, true, 0, [arm[0] with { Priority = -2 }])),
            ("a negative number of keys", Patched(52, 0xFF, 0xFF, 0xFF, 0xFF)), ("a billion keys", Patched(52, 0, 0xCA, 0x9A, 0x3B)),
            ("an endless name", Animation(1, true, 0, [new RigTrack(new string('m', 300))])), ("an endless emote", Animation(1, true, 0, arm, emote: new string('e', 300))),
            ("a constraint on no body part", Animation(1, true, 0, arm, constraintCount: 1, constraints: Constraint(0, 0, "mTorso", "GROUND"))),
            ("a constraint of no kind", Animation(1, true, 0, arm, constraintCount: 1, constraints: Constraint(0, 2, "PELVIS", "GROUND"))),
            ("a constraint that is not there", Animation(1, true, 0, arm, constraintCount: 1)),
        }) {
            var frame = Read(asset);
            Assert.That((frame.Failure == null, frame.Joints.Length), Is.EqualTo((false, 0)), why);
        }
        Assert.That(Read(Animation(1, true, 0, arm, constraintCount: 1, constraints: Constraint(1, 1, "PELVIS", "CHEST"))).Failure, Is.Null, "constraints are read and not applied");
        Assert.That(Read(Animation(1, true, 0, arm, constraintCount: 11)).Failure, Is.Null, "the viewer ignores a count it does not take");
        foreach (var limits in new[] { MeshLimits.Default, MeshLimits.Unlimited })
            Assert.That(Read(new byte[(4 << 20) + 1], limits).Failure, Does.Contain("size limit"));
    }

    [Test]
    public void EveryTruncationAndManyCorruptionsOfAnAnimationEndInAnAnswer() {
        var asset = Animation(2, true, 0.5f, [new RigTrack("mTorso", [(0, About('z', 5)), (1, About('z', 9))], [(0, Vector3.Zero)]), new RigTrack("mHead", [(0, About('x', 5))])], emote: "smile");
        for (int cut = 0; cut < asset.Length; ++cut) Assert.That(Read(asset[..cut]).Failure, Is.Not.Null, $"cut at {cut}");
        var random = new System.Random(20);
        for (int i = 0; i < 20000; ++i) {
            var copy = (byte[])asset.Clone();
            for (int k = 0; k < 1 + i % 4; ++k) copy[random.Next(copy.Length)] = (byte)random.Next(256);
            var frame = Read(copy);
            foreach (var joint in frame.Joints)
                Assert.That((joint.Rotation?.LengthSquared is null or > 0.99 and < 1.01, joint.Position?.IsFinite != false), Is.EqualTo((true, true)));
        }
    }
}
