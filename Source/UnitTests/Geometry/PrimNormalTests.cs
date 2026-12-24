using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.Eep;
using Anaximander.Geometry;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Geometry;

/// <summary>The smooth normals a parametric prim is lit with (ADR 0099): the viewer's rule, every face a surface of its own.</summary>
[TestFixture, NonParallelizable] // the shape cache is the process's (ShapeMeshTests asserts on it)
public class PrimNormalTests {
    private static readonly PrimShape Ball = PrimShape.Box with { PathCurve = 32, ProfileCurve = 5 };
    private static GeometryMesh Mesh(PrimShape shape, bool finest = false) => new ParametricMesher().GetMesh(shape, finest, default);
    private static double Degrees(Vector3 a, Vector3 b) => Math.Acos(Math.Clamp((double)Vector3.Dot(a, b) / a.Length() / b.Length(), -1, 1)) * 180 / Math.PI;
    private static IEnumerable<(Vector3 Position, Vector3 Normal, Vector3 Flat, int Face)> Corners(GeometryMesh mesh) =>
        mesh.Triangles.SelectMany(t => new[] { t.A, t.B, t.C }.Select(i => (mesh.Vertices[i].Position, mesh.NormalForLight(i), mesh.Vertices[i].Normal, t.Face)));

    /// <summary>What a flat-shaded mesh would give: planar mapping reads it, so it stays the triangle's own.</summary>
    private static void KeepsItsTrianglesNormals(GeometryMesh mesh) {
        foreach (var t in mesh.Triangles) {
            var a = mesh.Vertices[t.A].Position;
            var own = Vector3.Cross(mesh.Vertices[t.B].Position - a, mesh.Vertices[t.C].Position - a);
            Assert.That(Degrees(mesh.Vertices[t.A].Normal, own), Is.LessThan(0.5));
        }
    }

    [Test]
    public void ACylinderIsRoundAllTheWayRoundAndItsCapsAreFlat([Values] bool finest) {
        var mesh = Mesh(ShapeMeshTests.Cylinder, finest);
        KeepsItsTrianglesNormals(mesh);
        foreach (var (p, n, flat, face) in Corners(mesh)) {
            var expected = face == 1 ? new Vector3(p.X, p.Y, 0) : face == 0 ? Vector3.UnitZ : -Vector3.UnitZ;
            Assert.That(Degrees(n, expected), Is.LessThan(0.1), $"face {face} at {p}");
        }
    }

    [Test]
    public void FlatSidesHolesAndCutsKeepHardEdges() {
        foreach (var shape in new[] { PrimShape.Box, PrimShape.Box with { ProfileCurve = 2 }, ShapeMeshTests.HollowBox, PrimShape.Box with { ProfileHollow = 30000, ProfileBegin = 10000, ProfileEnd = 9000 },
                PrimShape.Box with { PathScaleX = 150, PathScaleY = 130, PathShearX = 30 }, PrimShape.Box with { ProfileHollow = 20000, ProfileCurve = 1 | 48 } })
            foreach (var (p, n, flat, face) in Corners(Mesh(shape))) Assert.That(Degrees(n, flat), Is.LessThan(0.1), $"{shape} face {face} at {p}");
    }

    [Test]
    public void ABallIsRoundAndItsPolesPointAlongTheAxis([Values] bool finest) {
        var mesh = Mesh(Ball, finest);
        KeepsItsTrianglesNormals(mesh);
        int poles = 0;
        foreach (var (p, n, flat, _) in Corners(mesh)) {
            Assert.That(Degrees(n, p), Is.LessThan(finest ? 5 : 8), $"at {p}"); // the ring beside a pole leans: the steps that end in the pole have half the area
            if (Math.Abs(p.X) > 0.4999) { ++poles; Assert.That(n, Is.EqualTo(new Vector3(Math.Sign(p.X), 0, 0))); }
        }
        Assert.That(poles, Is.GreaterThan(0));
    }

    [Test]
    public void ATorusHasNoSeamAlongItsPathOrRoundItsProfile() {
        // Hole size 0.25: the tube's middle runs 0.375 m from the axis.
        foreach (var (p, n, flat, _) in Corners(Mesh(ShapeMeshTests.Torus))) {
            var ring = Vector3.Normalize(new Vector3(0, p.Y, p.Z));
            var outward = p - ring * 0.375f;
            // The profile is an ellipse four times as wide along the axis as across.
            Assert.That(Degrees(n, new Vector3(outward.X / 16, outward.Y, outward.Z)), Is.LessThan(8), $"at {p}");
            Assert.That(Math.Abs(Vector3.Dot(n, Vector3.Cross(ring, Vector3.UnitX))), Is.LessThan(0.01), "no lean along the path, at the seam either");
        }
    }

    [Test]
    public void ACutRoundPrimIsHardAtTheCutAndRoundUpToIt() {
        var mesh = Mesh(ShapeMeshTests.Cylinder with { ProfileBegin = 12500 });
        foreach (var (p, n, flat, face) in Corners(mesh)) {
            if (face == 1) Assert.That(Degrees(n, new Vector3(p.X, p.Y, 0)), Is.LessThan(16), "the rim of the cut has its one step's normal");
            else Assert.That(Degrees(n, flat), Is.LessThan(0.1), $"face {face} is flat");
        }
    }

    [Test]
    public void ARoundHoleIsRoundInsideAndASquareOneIsNot() {
        var pipe = Mesh(ShapeMeshTests.Cylinder with { ProfileHollow = 30000 });
        int inside = 0;
        foreach (var (p, n, flat, face) in Corners(pipe).Where(c => c.Face == 2)) { ++inside; Assert.That(Degrees(n, new Vector3(-p.X, -p.Y, 0)), Is.LessThan(0.1)); }
        Assert.That(inside, Is.GreaterThan(0));
        foreach (var (p, n, flat, face) in Corners(Mesh(ShapeMeshTests.Cylinder with { ProfileHollow = 30000, ProfileCurve = 32 })).Where(c => c.Face == 2))
            Assert.That(Degrees(n, flat), Is.LessThan(0.1));
    }

    [Test]
    public void AConesNormalsLeanWithItsSideAndAShearedOnesFollowTheShear() {
        // The side's normal is square to both the way round and the way up at that point.
        foreach (var shape in new[] { ShapeMeshTests.Cylinder with { PathScaleX = 160, PathScaleY = 160 }, ShapeMeshTests.Cylinder with { PathShearX = 40, PathShearY = 20 } }) {
            float shrink = (shape.PathScaleX - 100) * 0.01f, sx = shape.PathShearX * 0.01f, sy = shape.PathShearY * 0.01f;
            foreach (var (p, n, flat, _) in Corners(Mesh(shape, true)).Where(c => c.Face == 1)) {
                float up = p.Z + 0.5f, cx = p.X - sx * up, cy = p.Y - sy * up, r = MathF.Sqrt(cx * cx + cy * cy);
                var round = new Vector3(-cy, cx, 0) / r; var along = new Vector3(sx - cx / r * 0.5f * shrink, sy - cy / r * 0.5f * shrink, 1);
                Assert.That(Degrees(n, Vector3.Cross(round, along)), Is.LessThan(0.6), $"at {p}");
            }
        }
    }

    [Test]
    public void ATwistedBoxIsSmoothAlongEachSideAndHardBetweenThem() {
        var mesh = Mesh(PrimShape.Box with { PathTwist = 100 });
        var sides = Corners(mesh).Where(c => c.Face is >= 1 and <= 4).ToList();
        foreach (var at in sides.GroupBy(c => (c.Face, MathF.Round(c.Position.X, 4), MathF.Round(c.Position.Y, 4), MathF.Round(c.Position.Z, 4))))
            Assert.That(at.Max(c => Degrees(c.Normal, at.First().Normal)), Is.LessThan(0.1), "one normal a point of a side: no crease between the steps of the twist");
        Assert.That(sides.Max(c => Degrees(c.Normal, c.Flat)), Is.GreaterThan(3), "which its flat triangles do not have");
        var corners = sides.GroupBy(c => (MathF.Round(c.Position.X, 4), MathF.Round(c.Position.Y, 4), MathF.Round(c.Position.Z, 4))).Where(g => g.Select(c => c.Face).Distinct().Count() == 2).ToList();
        Assert.That(corners, Is.Not.Empty);
        foreach (var at in corners) Assert.That(at.Max(c => Degrees(c.Normal, at.First().Normal)), Is.GreaterThan(60), "and the edge between two sides stays");
    }

    [Test]
    public void EveryShapesNormalsAreOfUnitLengthAndOnTheSideItsTrianglesFace() {
        int shapes = 0;
        foreach (byte path in new byte[] { 16, 32 }) foreach (byte profile in new byte[] { 0, 1, 2, 5 }) foreach (byte hole in new byte[] { 0, 16, 32, 48 }) foreach (ushort hollow in new ushort[] { 0, 20000 })
            foreach (var change in new Func<PrimShape, PrimShape>[] { s => s, s => s with { PathTwist = (sbyte)(s.PathCurve == 32 ? 15 : 60), PathTwistBegin = (sbyte)(s.PathCurve == 32 ? -10 : -40) }, s => s with { ProfileBegin = 9000, ProfileEnd = 4000 }, s => s with { PathBegin = 9000, PathEnd = 12000 },
                    s => s with { PathTaperX = 40, PathTaperY = -30 }, s => s with { PathShearX = 30, PathShearY = 246 }, s => s with { PathScaleX = 150, PathScaleY = 160 }, s => s with { PathRevolutions = 80, PathSkew = 30, PathRadiusOffset = -40 } }) {
                var shape = change(PrimShape.Box with { PathCurve = path, ProfileCurve = (byte)(profile | hole), ProfileHollow = hollow });
                // A ring as wide as its path, or twisted to be, passes through its own axis and is folded there; only a ball is meant to reach it.
                if (path == 32 && profile != 5 && shape.PathScaleY < 150) shape = shape with { PathScaleX = 175, PathScaleY = 175 };
                foreach (bool finest in new[] { false, true }) {
                    var mesh = Mesh(shape, finest);
                    if (mesh == null) continue;
                    ++shapes;
                    int against = 0, all = 0;
                    foreach (var (p, n, flat, face) in Corners(mesh)) {
                        Assert.That(n.Length(), Is.EqualTo(1).Within(1e-4), $"{shape} at {p}");
                        ++all; if (Vector3.Dot(n, flat) < 0) ++against;
                    }
                    // Where a surface folds or shrinks to a point a neighbour outweighs a sliver; nowhere else.
                    // A ball bent out of shape is folded about its axis, more so with a hole in it.
                    Assert.That((double)against / all, Is.LessThan(path == 32 && profile == 5 ? 0.25 : 0.03), $"{shape}, finest {finest}: {against} of {all}");
                }
            }
        Assert.That(shapes, Is.GreaterThan(300));
    }

    [Test]
    public void AStretchedOrMirroredNormalStaysSquareToItsSurface() {
        // A ball stretched to an egg: the gradient of the ellipsoid.
        var scale = new Vector3(2, 6, 3); var turn = Quaternion.CreateFromAxisAngle(new Vector3(0.6f, 0, 0.8f), 1.1f);
        foreach (var (p, n, _, _) in Corners(Mesh(Ball, true))) {
            var egg = new Vector3(p.X / scale.X, p.Y / scale.Y, p.Z / scale.Z) * turn;
            Assert.That(Degrees(SmoothNormals.Turn(n, scale, turn), egg), Is.LessThan(6));
        }
        Assert.That(SmoothNormals.Turn(Vector3.Zero, scale, turn), Is.EqualTo(Vector3.Zero), "none stays none");
    }

    [Test]
    public void ANormalSurvivesItsPackingAndAMapTiltsTheNormalItIsCarriedTo() {
        var random = new Random(7);
        Vec3 Any() { while (true) { var v = new Vec3(random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1); if (v.Length is > 0.1 and < 1) return v * (1 / v.Length); } }
        static double Between(Vec3 a, Vec3 b) => Math.Acos(Math.Clamp(a.Dot(b), -1, 1)) * 180 / Math.PI;
        for (int i = 0; i < 2000; ++i) {
            Vec3 a = Any(), b = Any(), m = Any();
            var v = new Vector3((float)a.X, (float)a.Y, (float)a.Z);
            Assert.That(SmoothNormals.Of((v, v, v), b * -1).TryAt(0.2, 0.3, 0.5, out var fine), Is.True);
            Assert.That(Between(fine, a), Is.LessThan(0.01));
            Assert.That(SmoothNormals.PackCoarse(a), Is.Not.Zero);
            Assert.That(Between(SmoothNormals.UnpackCoarse(SmoothNormals.PackCoarse(a)), a), Is.LessThan(1.0));
            if (a.Dot(b) < -0.99) continue;
            var carried = SmoothNormals.Carry(m, a, b);
            Assert.That(Between(carried, b), Is.EqualTo(Between(m, a)).Within(1e-3), "tilted as far from the new normal as from the old");
            Assert.That(Between(SmoothNormals.Carry(a, a, b), b), Is.LessThan(1e-3));
        }
    }
}
