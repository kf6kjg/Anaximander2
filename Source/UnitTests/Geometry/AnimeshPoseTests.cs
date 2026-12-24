using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;
using static UnitTests.Geometry.AnimeshFixtures;

namespace UnitTests.Geometry;

/// <summary>
/// ADR 0092: skinning against numbers worked out by hand from the viewer's rules. In the fixtures a joint carries a point p, modelled round the joint's bind place b, to
/// (p - b) turned by the joint, plus the joint's posed place; the pelvis stands at the root prim, and the torso 0.084 m above it.
/// </summary>
[TestFixture]
public class AnimeshPoseTests {
    private static readonly Vector3 Root = new(100, 50, 30);

    private static RiggedMesh Mesh(byte[] asset) {
        var result = MeshAssetParser.ParseRigged(asset, MeshLimits.Default, CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(RigStatus.Rigged), result.Detail);
        return result.Mesh;
    }
    private static AnimationFrame Frame(byte[] animation) => KeyframeAnimation.ReadLoopStart(animation, Skeleton, MeshLimits.Default, CancellationToken.None);

    /// <summary>One prim, the root, posed: its vertices from the root prim's place, the creature's boxes in order.</summary>
    private static Vector3[] Pose(byte[] asset, AnimationFrame frame = null, Quaternion? rotation = null, byte flags = 0) {
        var mesh = Mesh(asset);
        return Place(mesh, PoseOf(mesh, frame, rotation, flags));
    }
    private static AnimeshPose PoseOf(RiggedMesh mesh, AnimationFrame frame = null, Quaternion? rotation = null, byte flags = 0, float smallest = 1) =>
        PoseLinkset(new Dictionary<Guid, RiggedMesh> { [Guid.NewGuid()] = mesh }, mesh, frame, Root, rotation ?? Quaternion.Identity,
            [(new SculptReference(Guid.NewGuid(), 5, (flags & 0x80) != 0, (flags & 0x40) != 0), mesh)], smallest).Single();
    private static Vector3[] Place(RiggedMesh mesh, AnimeshPose pose) {
        Assert.That(pose.Omitted, Is.False);
        var placed = pose.Place(mesh, CancellationToken.None);
        Assert.That((pose.Min, pose.Max), Is.EqualTo((placed.Aggregate(Vector3.Min), placed.Aggregate(Vector3.Max))), "the extents are the drawn vertices'");
        return placed.Select(v => v - Root).ToArray();
    }

    private static void AssertBox(IEnumerable<Vector3> vertices, Vector3 min, Vector3 max, string what, double tolerance = 5e-4) {
        var (lo, hi) = (vertices.Aggregate(Vector3.Min), vertices.Aggregate(Vector3.Max));
        foreach (var (actual, expected) in new[] { (lo.X, min.X), (lo.Y, min.Y), (lo.Z, min.Z), (hi.X, max.X), (hi.Y, max.Y), (hi.Z, max.Z) })
            Assert.That(actual, Is.EqualTo(expected).Within(tolerance), $"{what}: {lo} to {hi}, expected {min} to {max}");
    }

    [Test]
    public void AtRestThePelvisStandsAtTheRootPrim() {
        var v = Pose(CreatureAsset());
        // The body, modelled 1.067 m up at the pelvis's own height, is centred on the root. The arm: its middle, 1.067, lies 0.084 under the torso's 1.151, which stands at 0.084.
        AssertBox(v[..8], new(-1, -1, -0.5f), new(1, 1, 0.5f), "body");
        AssertBox(v[8..], new(1, -0.5f, -0.2f), new(7, 0.5f, 0.2f), "arm");
        Assert.That(v[0].X, Is.EqualTo(-1).Within(5e-4)); Assert.That(v[1].X, Is.EqualTo(1).Within(5e-4));
    }

    [Test]
    public void ThePosesNormalsStaySquareToTheSkinItTurnsAndStretches([Values((byte)0, (byte)0x80, (byte)0x40)] byte flags) {
        // Each vertex is given the normal of a triangle it is a corner of; the pose must turn it to that of the triangle as it is placed (ADR 0099).
        var mesh = Mesh(CreatureAsset([PelvisBind, new(3, 0, 1)]));
        var pose = PoseOf(mesh, rotation: Quaternion.CreateFromAxisAngle(new Vector3(0.6f, 0, 0.8f), 0.7f), flags: flags);
        var placed = pose.Place(mesh, CancellationToken.None);
        var modified = MeshGeometryBuilder.ApplyModifiers(mesh.Mesh, (flags & 0x80) != 0, (flags & 0x40) != 0);
        static Vector3 Of(Vector3 a, Vector3 b, Vector3 c) => Vector3.Normalize(Vector3.Cross(b - a, c - a));
        int checkedTriangles = 0;
        foreach (var t in modified.Triangles) {
            Vector3 a = modified.Vertices[t.A].Position, b = modified.Vertices[t.B].Position, c = modified.Vertices[t.C].Position, own = Of(a, b, c);
            var with = modified with { Vertices = [.. modified.Vertices.Select((v, i) => i == t.A || i == t.B || i == t.C ? v with { Normal = own } : v with { Normal = Vector3.Zero })] };
            var normals = pose.PlaceNormals(mesh, with, CancellationToken.None);
            var expected = Of(placed[t.A], placed[t.B], placed[t.C]);
            foreach (int i in new[] { t.A, t.B, t.C }) Assert.That(Vector3.Dot(normals[i], expected), Is.GreaterThan(0.9999), $"triangle {checkedTriangles}");
            Assert.That(normals.Where((_, i) => i != t.A && i != t.B && i != t.C), Has.All.EqualTo(Vector3.Zero), "a vertex without a normal gets none");
            ++checkedTriangles;
        }
        Assert.That(checkedTriangles, Is.GreaterThan(10));
    }

    [Test]
    public void AJointPositionOfTheMeshMovesWhatFollowsTheJoint() {
        // The torso at (3, 0, 1) from its parent, the second spine bone, which is at the pelvis (0.084 - 0.084): (3, 0, 1) from the root instead of (0, 0, 0.084).
        var v = Pose(CreatureAsset([PelvisBind, new(3, 0, 1)]));
        AssertBox(v[..8], new(-1, -1, -0.5f), new(1, 1, 0.5f), "body");
        AssertBox(v[8..], new(4, -0.5f, 0.716f), new(10, 0.5f, 1.116f), "arm");
        // The pelvis's own rest height is no override (it is where the skeleton's is, within 0.1 mm), so the pelvis stays at the root; another height is one.
        AssertBox(Pose(CreatureAsset([new(0, 0, 1.06705f), new(0, 0, 0.084f)]))[..8], new(-1, -1, -0.5f), new(1, 1, 0.5f), "body, no override");
        var raised = Pose(CreatureAsset([new(0, 0, 1.2f), new(0, 0, 0.084f)]));
        AssertBox(raised[..8], new(-1, -1, 0.7f), new(1, 1, 1.7f), "body, raised");
        AssertBox(raised[8..], new(1, -0.5f, 1), new(7, 0.5f, 1.4f), "arm, raised with its parent");
    }

    [Test]
    public void AnAnimationTurnsAJointRoundItsPlaceAndItsPositionsWinOverTheMeshs() {
        // A quarter turn about z carries the arm from +x to +y.
        var turned = Pose(CreatureAsset(), Frame(ArmTurned(90)));
        AssertBox(turned[..8], new(-1, -1, -0.5f), new(1, 1, 0.5f), "body");
        AssertBox(turned[8..], new(-0.5f, 1, -0.2f), new(0.5f, 7, 0.2f), "arm");
        // With the torso moved to (3, 0, 1) it turns round that place: the arm lay 1 to 7 m along x from the joint's x and now lies so along y.
        AssertBox(Pose(CreatureAsset([PelvisBind, new(3, 0, 1)]), Frame(ArmTurned(90)))[8..], new(2.5f, 1, 0.716f), new(3.5f, 7, 1.116f), "moved arm");
        // A position key replaces the mesh's position; a turn of the pelvis carries everything, and the child's own turn comes first.
        var placed = Pose(CreatureAsset([PelvisBind, new(3, 0, 1)]), Frame(Animation(1, true, 0, [
            new RigTrack("mPelvis", [(0, About('z', 90))], [(0, new Vector3(0, 0, 2))]), new RigTrack("mTorso", [(0, About('z', 90))], [(0, new Vector3(4, 0, 0))])])));
        AssertBox(placed[..8], new(-1, -1, 1.5f), new(1, 1, 2.5f), "body");
        // The torso at (4, 0, 0) from the pelvis turned a quarter: (0, 4, 2). The arm, turned half a circle in all: x from -1 to -7.
        AssertBox(placed[8..], new(-7, 3.5f, 1.716f), new(-1, 4.5f, 2.116f), "arm");
    }

    [Test]
    public void WeightsBlendTheJointsPositions() {
        // One box half on the pelvis, half on the torso, the torso raised by 2 m: up by 1 m. A quarter and three quarters: by 1.5 m.
        var asset = Rigged(CreatureJoints, CreatureBinds, [
            new RigBox(new(-1, -1, 0.567f), new(1, 1, 1.567f), (0, 0.5), (1, 0.5)), new RigBox(new(3, -1, 0.567f), new(5, 1, 1.567f), (0, 0.25), (1, 0.75))], [PelvisBind, new(0, 0, 2.084f)]);
        var v = Pose(asset);
        AssertBox(v[..8], new(-1, -1, 0.5f), new(1, 1, 1.5f), "half and half");
        AssertBox(v[8..], new(3, -1, 1), new(5, 1, 2), "a quarter and three");
    }

    [Test]
    public void ThePrimsRotationTurnsTheSkeletonAndTheRootMeshsBindTurnIsTakenOut() {
        AssertBox(Pose(CreatureAsset(), rotation: About('z', 90))[8..], new(-0.5f, 1, -0.2f), new(0.5f, 7, 0.2f), "arm, prim turned");
        // The bind shape turned a quarter about z: the mesh is modelled lying along y, but the skeleton is turned back by as much, so it is drawn along x again.
        var (min, max) = Bounds(Creature);
        Vector3 size = max - min, centre = (min + max) * 0.5f;
        byte[] Turned() => Rigged(CreatureJoints, CreatureBinds, Creature, edit: s => With(s, "bind_shape_matrix",
            Matrix(0, size.X, 0, 0, -size.Y, 0, 0, 0, 0, 0, size.Z, 0, -centre.Y, centre.X, centre.Z, 1)));
        var v = Pose(Turned());
        AssertBox(v[8..], new(1, -0.5f, -0.2f), new(7, 0.5f, 0.2f), "arm, bind turned");
        // Only the root's mesh does that: the same mesh in a child, under a root without a rig, keeps its modelled turn.
        var mesh = Mesh(Turned());
        var child = PoseLinkset(new Dictionary<Guid, RiggedMesh> { [Guid.NewGuid()] = mesh }, null, null, Root, Quaternion.Identity,
            [(new SculptReference(Guid.NewGuid(), 5, false, false), mesh)]).Single();
        AssertBox(Place(mesh, child)[8..], new(-0.5f, 1, -0.2f), new(0.5f, 7, 0.2f), "arm in a child");
    }

    [Test]
    public void OfSeveralMeshesThatMoveAJointTheOneWithTheGreatestIdWinsJointByJoint() {
        var low = Mesh(CreatureAsset([PelvisBind, new(3, 0, 1)]));
        var high = Mesh(Rigged(["mTorso", "mChest"], [TorsoBind, ChestBind], [new RigBox(new(-1, -1, 1), new(1, 1, 2), (0, 1))], [new(0, 4, 0.084f), new(0.5f, 0, 0)]));
        var third = Mesh(Rigged(["mChest"], [ChestBind], [new RigBox(new(-1, -1, 0.856f), new(1, 1, 1.856f), (0, 1))], [new(0, 0, 9)]));
        Guid a = Guid.Parse("0fffffff-ffff-ffff-ffff-ffffffffffff"), b = Guid.Parse("a0000000-0000-0000-0000-000000000000"), c = Guid.Parse("10000000-0000-0000-0000-000000000000");
        AnimeshPose[] Poses(params (Guid Id, RiggedMesh Mesh)[] meshes) => PoseLinkset(meshes.ToDictionary(m => m.Id, m => m.Mesh), low, null, Root, Quaternion.Identity,
            [(new SculptReference(a, 5, false, false), low), (new SculptReference(c, 5, false, false), third)]);
        foreach (var poses in new[] { Poses((a, low), (b, high), (c, third)), Poses((c, third), (b, high), (a, low)) }) {
            // The torso from b (0, 4, 0.084), not a; the chest from b too, half a metre on from the torso, not c.
            AssertBox(Place(low, poses[0])[8..], new(1, 3.5f, -0.2f), new(7, 4.5f, 0.2f), "arm of a on b's torso");
            AssertBox(Place(third, poses[1]), new(-1 + 0.515f, 3, -0.416f), new(1 + 0.515f, 5, 0.584f), "c on b's chest");
        }
        // Without b: the torso from a, the chest from c.
        AssertBox(Place(third, Poses((a, low), (c, third))[1]), new(2.015f, -1, 9.5f), new(4.015f, 1, 10.5f), "c on its own chest");
    }

    [Test]
    public void AnUnknownJointIsThePelvisAndACollisionVolumeCarriesItsScale() {
        AssertBox(Pose(Rigged(["nothing"], [PelvisBind], [new RigBox(new(-1, -1, 0.567f), new(1, 1, 1.567f), (0, 1))])), new(-1, -1, -0.5f), new(1, 1, 0.5f), "unknown joint");
        // A fitted mesh's bind matrix takes the volume's scale out again; an identity bind matrix leaves it in: BUTT, 0.1 of a metre each way, 0.06 behind and 0.1 under the pelvis.
        var butt = Skeleton.Joints[Skeleton.Find("BUTT")];
        var v = Pose(Rigged(["BUTT"], [Vector3.Zero], [new RigBox(new(-10, -10, -10), new(10, 10, 10), (0, 1))]));
        var at = new Vector3((float)butt.Position.X, (float)butt.Position.Y, (float)butt.Position.Z);
        AssertBox(v, at - Vector3.One, at + Vector3.One, "volume");
    }

    [Test]
    public void AMirroredMeshIsMirroredBeforeItsSkin() {
        // The unit box is turned through its middle, (3, 0, 1.067): the arm's vertices come to -1 to 5 m along x, still following the torso.
        var v = Pose(CreatureAsset(), flags: 0x80);
        AssertBox(v[8..], new(-1, -0.5f, -0.2f), new(5, 0.5f, 0.2f), "arm");
        AssertBox(v[..8], new(5, -1, -0.5f), new(7, 1, 0.5f), "body");
    }

    [Test]
    public void TheViewersLimitsBringACreatureBackAndShrinkIt() {
        // 200 m of body round the root: shrunk about the pelvis to 64 m.
        var long1 = Pose(Rigged(["mPelvis"], [PelvisBind], [new RigBox(new(-100, -5, 0.067f), new(100, 5, 2.067f), (0, 1))]));
        AssertBox(long1, new(-32, -1.6f, -0.32f), new(32, 1.6f, 0.32f), "shrunk", 2e-3);
        // A body modelled 20 to 24 m from the pelvis: the box also holds the pelvis, with its padding, so the root is inside it and nothing moves.
        var far = new[] { new RigBox(new(20, -1, 0.567f), new(24, 1, 1.567f), (0, 1)) };
        AssertBox(Pose(Rigged(["mPelvis"], [PelvisBind], far)), new(20, -1, -0.5f), new(24, 1, 0.5f), "away from its pelvis");
        // The pelvis carried 40 m off by the mesh: the box begins 39.75 m from the root and is pulled in to 3.
        AssertBox(Pose(Rigged(["mPelvis"], [PelvisBind], [new RigBox(new(-0.2f, -2, 0.967f), new(0.2f, 2, 1.167f), (0, 1))], [new(40, 0, 0)])), new(3.05f, -2, -0.1f), new(3.45f, 2, 0.1f), "pulled in");
    }

    [Test]
    public void AJointsBoxHoldsTheJointsOwnPlaceAsInTheViewer() {
        // The torso 40 m west of the root and its vertices 30 to 32 m east of it: with the joint 72 m, shrunk to 64, so by 8/9; without it 32 m, and nothing would move.
        RigBox[] East(float x) => [new RigBox(new(x, -9, TorsoBind.Z), new(x + 2, 9, TorsoBind.Z + 1), (1, 1))];
        AssertBox(Pose(Rigged(CreatureJoints, CreatureBinds, East(70), [PelvisBind, new(-40, 0, 0)])), new(30 * 8 / 9f, -8, 0), new(32 * 8 / 9f, 8, 8 / 9f), "shrunk", 2e-3);
        // The pelvis carried 40 m off, the torso back to 2 m from the root, its vertices 40 m from it: the box begins at the torso, inside the 3 m, and nothing is pulled in.
        AssertBox(Pose(Rigged(CreatureJoints, CreatureBinds, East(40), [new(40, 0, 0), new(-38, 0, 0)])), new(42, -9, 0), new(44, 9, 1), "left where it is", 2e-3);
    }

    [Test]
    public void TheLimitsCountAVertexByItsStoredWeightNotByItsShareOfTheSum() {
        // 200 m of body on the pelvis in four equal parts, each a quarter of the sum: at 0.15 stored none counts for the viewer's box, at 0.25 each does.
        Vector3[] Parts(double weight) => Pose(Rigged(["mPelvis"], [PelvisBind], [new RigBox(new(-100, -5, 0.067f), new(100, 5, 2.067f), (0, weight), (0, weight), (0, weight), (0, weight))]));
        AssertBox(Parts(0.15), new(-100, -5, -1), new(100, 5, 1), "no part over a fifth");
        AssertBox(Parts(0.25), new(-32, -1.6f, -0.32f), new(32, 1.6f, 0.32f), "over a fifth", 2e-3);
        // A stored quarter is a thirteenth of this sum and counts all the same: the pelvis's part of a mesh on the torso.
        var small = Pose(Rigged(CreatureJoints, [PelvisBind, new(0, 0, 1.151f)], [new RigBox(new(-100, -5, 0.067f), new(100, 5, 2.067f), (0, 0.25), (109, 0.999), (109, 0.999), (109, 0.999))]));
        Assert.That(small.Max(v => v.X), Is.EqualTo(32).Within(2e-3));
    }

    [Test]
    public void AVertexNoTriangleNamesCountsForNothing() {
        var plain = Mesh(CreatureAsset());
        var asset = WithStrayVertex(Creature, 1e19);
        var mesh = Mesh(asset);
        Assert.That((mesh.Mesh.Vertices.Length, mesh.Joints.Length, mesh.Weights.Length), Is.EqualTo((16, 64, 64)));
        Assert.That(mesh.Mesh.Triangles.SequenceEqual(plain.Mesh.Triangles) && mesh.Mesh.Vertices.SequenceEqual(plain.Mesh.Vertices), Is.True);
        var (one, two) = (PoseOf(plain), PoseOf(mesh));
        Assert.That((two.Omitted, two.Min, two.Max), Is.EqualTo((false, one.Min, one.Max)));
    }

    [Test]
    public void AMeshThatIsTooSmallNotFiniteOrOutOfReachIsNotDrawn() {
        var small = Mesh(Rigged(["mPelvis"], [PelvisBind], [new RigBox(new(-0.4f, -0.4f, 0.8f), new(0.4f, 0.4f, 1.3f), (0, 1))]));
        Assert.That(PoseOf(small).Omitted, Is.True, "the size rule of ADR 0044, on what is drawn");
        Assert.That(PoseOf(small, smallest: 0).Omitted, Is.False);
        // Weights under a fifth keep a vertex out of the viewer's box, and so of its limits: 1e6 m off, and past single precision.
        foreach (double offset in new[] { 1e6, 3e38 }) {
            var stray = new RigBox(Vector3.Zero, Vector3.One, (0, 0.15), (1, 0.1), (1, 0.1), (1, 0.1));
            var hostile = Mesh(Rigged(["mPelvis", "mTorso"], CreatureBinds, [stray], edit: s => With(s, "inverse_bind_matrix",
                new List<object> { Translation(Vector3.Zero), Matrix(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, offset, offset, 0, 1) })));
            Assert.That(PoseOf(hostile).Omitted, Is.True, offset.ToString());
        }
    }
}
