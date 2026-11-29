using System;
using System.Linq;
using Anaximander.Geometry;
using Anaximander.Plants;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Plants;

/// <summary>Tree templates built from the species table: counts, faces, billboarded cards, winding, bounds, determinism and omission.</summary>
[TestFixture]
public class TreeTemplateTests {
    private const float Tolerance = 1e-4f;
    private static readonly int[] AllSides = [3, 4, 5];

    [Test]
    public void BuildingAndPlacingAreDeterministic() {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, 2, 3)), 1.1f);
        foreach (var t in LindenPlantTable.Trees)
            foreach (int sides in AllSides) {
                var a = TreeTemplateBuilder.Build(t.Species, sides);
                var b = TreeTemplateBuilder.Build(t.Species, sides);
                Assert.That(a, Is.Not.Null, $"{t.Name} at {sides} sides");
                Assert.That(a.Mesh.Vertices.SequenceEqual(b.Mesh.Vertices) && a.Mesh.Triangles.SequenceEqual(b.Mesh.Triangles), Is.True, t.Name);
                Assert.That(a.Cards.SequenceEqual(b.Cards), Is.True, t.Name);
                Assert.That(a.Bounds, Is.EqualTo(b.Bounds));
                var pa = a.PlaceLeafCards(rotation, 2.5f, new Vector3(10, 20, 30)); var pb = b.PlaceLeafCards(rotation, 2.5f, new Vector3(10, 20, 30));
                Assert.That(pa.Vertices.SequenceEqual(pb.Vertices) && pa.Triangles.SequenceEqual(pb.Triangles), Is.True, t.Name);
            }
    }

    [Test]
    public void TriangleCountsArePerSegmentRingsPlusTwoPerCard() {
        foreach (int sides in AllSides) {
            // Oak, Cypress 1 and Palm 1 have only positive lengths and tapers: 5 rings with peaked ends give 6 * sides.
            foreach (var (species, segments, cards) in new[] { (1, 21, 64), (7, 40, 81), (3, 1, 3), (8, 160, 324) }) {
                var template = TreeTemplateBuilder.Build(species, sides);
                Assert.That((template.SegmentCount, template.CardCount, template.Cards.Length), Is.EqualTo((segments, cards, cards)));
                Assert.That(template.Mesh.Triangles.Length, Is.EqualTo(segments * 6 * sides), $"species {species}: the mesh is bark only");
                Assert.That(template.Mesh.Triangles.All(t => t.Face == TreeTemplateBuilder.BarkFace), Is.True);
                var placed = template.PlaceLeafCards(Quaternion.Identity, 1, Vector3.Zero);
                Assert.That(placed.Triangles.Length, Is.EqualTo(cards * 2), $"species {species}");
                Assert.That(placed.Triangles.All(t => t.Face == TreeTemplateBuilder.LeafFace), Is.True);
                Assert.That(template.TriangleCount, Is.EqualTo(segments * 6 * sides + cards * 2));
            }
        }
        // Sea Sword has zero trunk and branch lengths: no bark surface, only its 12 clusters' cards.
        var sword = TreeTemplateBuilder.Build(17, 5);
        Assert.That((sword.SegmentCount, sword.CardCount), Is.EqualTo((2, 12)));
        Assert.That(sword.Mesh.Triangles.Length, Is.Zero);
        Assert.That(sword.PlaceLeafCards(Quaternion.Identity, 1, Vector3.Zero).Triangles.Length, Is.EqualTo(24));
        Assert.That(sword.TriangleCount, Is.EqualTo(24));
    }

    [Test]
    public void CardsKeepTheirClusterCentreAxisAndSide() {
        foreach (var t in LindenPlantTable.Trees) {
            var template = TreeTemplateBuilder.Build(t.Species, 4);
            Assert.That(template.Cards.Length, Is.EqualTo(t.LeafCount), t.Name);
            for (int i = 0; i < t.LeafCount; i++) {
                var leaf = t.GetLeaf(i); var card = template.Cards[i];
                Assert.That((card.Anchor - leaf.Center).Length(), Is.LessThan(Tolerance), $"{t.Name} card {i} anchor");
                Assert.That((card.Axis - leaf.Row2 / leaf.Row2.Length()).Length(), Is.LessThan(Tolerance), $"{t.Name} card {i} axis");
                Assert.That(card.Axis.Length(), Is.EqualTo(1f).Within(Tolerance));
                Assert.That(card.Side, Is.EqualTo(leaf.Side), $"{t.Name} card {i} side");
                Assert.That(card.Heading, Is.EqualTo(leaf.Heading), $"{t.Name} card {i} heading");
            }
        }
    }

    [Test]
    public void UprightCardsAreBillboardsAboutTheirBranchAxisOrFlatWhenNearlyVertical() {
        // Neutral frame: identity rotation, unit radius. A cluster's axis accumulates every ancestor's tilt, so deep
        // branches can point anywhere, including near vertical (flat) or downward (still facing up).
        int billboards = 0, flat = 0;
        foreach (var t in LindenPlantTable.Trees) {
            var template = TreeTemplateBuilder.Build(t.Species, 4);
            var placed = template.PlaceLeafCards(Quaternion.Identity, 1, new Vector3(0, 0, 0.1f)); // +0.1 cancels the base offset
            for (int i = 0; i < t.LeafCount; i++) {
                var leaf = t.GetLeaf(i);
                var a = Vector3.Normalize(leaf.Row2);
                var c = Corners(placed, i);
                float tol = Tolerance * Math.Max(1, leaf.Side);
                string label = $"{t.Name} card {i}";
                var normal = placed.Vertices[4 * i].Normal;
                Assert.That(normal.Z, Is.GreaterThanOrEqualTo(0), label + " never faces down");
                Assert.That(((c[0] + c[1] + c[2] + c[3]) / 4f - leaf.Center).Length(), Is.LessThan(tol), label + " centre");
                Assert.That((c[1] - c[0]).Length(), Is.EqualTo(leaf.Side).Within(tol), label + " width");
                Assert.That((c[3] - c[0]).Length(), Is.EqualTo(leaf.Side).Within(tol), label + " height");
                Assert.That(c[1].Z, Is.EqualTo(c[0].Z).Within(tol), label + " width is horizontal");
                Assert.That(Vector3.Dot(Vector3.Cross(c[1] - c[0], c[3] - c[0]), normal), Is.GreaterThan(0), label + " U x V is the normal");
                float horizontal = MathF.Sqrt(a.X * a.X + a.Y * a.Y);
                if (Math.Abs(horizontal - TreeTemplateBuilder.VerticalAxisThreshold) < 1e-3f) continue; // on the boundary either form is right
                if (horizontal > TreeTemplateBuilder.VerticalAxisThreshold) {
                    billboards++;
                    var expectedNormal = Vector3.Normalize(Vector3.UnitZ - a * Vector3.Dot(Vector3.UnitZ, a));
                    Assert.That((normal - expectedNormal).Length(), Is.LessThan(Tolerance), label + " normal");
                    Assert.That(normal.Z, Is.EqualTo(horizontal).Within(Tolerance), label + " n.z is the axis's horizontal part");
                    Assert.That(Vector3.Dot(normal, a), Is.EqualTo(0).Within(Tolerance), label + " the axis lies in the card");
                    // V (bottom to top) runs along the branch axis.
                    Assert.That((c[3] - c[0] - a * leaf.Side).Length(), Is.LessThan(tol), label + " extent along the axis");
                } else {
                    flat++;
                    Assert.That((normal - Vector3.UnitZ).Length(), Is.LessThan(Tolerance), label + " flat");
                    Assert.That(c.Select(p => p.Z), Has.All.EqualTo(leaf.Center.Z).Within(tol), label);
                }
            }
        }
        Assert.That(billboards, Is.GreaterThan(0));
        TestContext.Out.WriteLine($"upright cards: {billboards} billboards, {flat} flat");
    }

    [Test]
    public void RotatedPlantsKeepCardsAttachedAndFacingUp() {
        var rotations = new[] {
            Quaternion.Identity,
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2),
            Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2),
            Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, 2, 3)), 1.1f),
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.7f),
        };
        var position = new Vector3(40, 50, 60);
        const float radius = 2.5f;
        int flat = 0, billboards = 0;
        foreach (var t in LindenPlantTable.Trees) {
            var template = TreeTemplateBuilder.Build(t.Species, 4);
            foreach (var rotation in rotations) {
                var placed = template.PlaceLeafCards(rotation, radius, position);
                Assert.That(placed.Vertices.Length, Is.EqualTo(4 * t.LeafCount));
                for (int i = 0; i < t.LeafCount; i++) {
                    var leaf = t.GetLeaf(i);
                    var a = Vector3.Normalize(leaf.Row2) * rotation; // independent of the builder: the rotated branch axis
                    var anchor = position + leaf.Center * radius * rotation + new Vector3(0, 0, -0.1f);
                    var c = Corners(placed, i);
                    var normal = placed.Vertices[4 * i].Normal;
                    float side = leaf.Side * radius, tol = 1e-3f * Math.Max(1, side);
                    string label = $"{t.Name} card {i} rotated {rotation}";
                    Assert.That(normal.Z, Is.GreaterThanOrEqualTo(0), label + " never faces down");
                    Assert.That(normal.Length(), Is.EqualTo(1f).Within(1e-4f), label);
                    Assert.That(((c[0] + c[1] + c[2] + c[3]) / 4f - anchor).Length(), Is.LessThan(tol), label + " stays at its branch");
                    foreach (var triangle in placed.Triangles.Skip(2 * i).Take(2))
                        Assert.That(Vector3.Dot(Vector3.Cross(placed.Vertices[triangle.B].Position - placed.Vertices[triangle.A].Position,
                            placed.Vertices[triangle.C].Position - placed.Vertices[triangle.A].Position), normal), Is.GreaterThan(0), label + " winding");
                    float horizontal = MathF.Sqrt(a.X * a.X + a.Y * a.Y);
                    if (Math.Abs(horizontal - TreeTemplateBuilder.VerticalAxisThreshold) < 1e-3f) continue; // on the boundary either form is right
                    if (horizontal > TreeTemplateBuilder.VerticalAxisThreshold) {
                        billboards++;
                        // Billboard: the extent along the branch stays along the branch; the width is horizontal and perpendicular to it.
                        Assert.That((c[3] - c[0] - a * side).Length(), Is.LessThan(tol), label + " extent along the axis");
                        Assert.That(Vector3.Dot(c[1] - c[0], a), Is.EqualTo(0).Within(tol), label);
                        Assert.That(c[1].Z, Is.EqualTo(c[0].Z).Within(tol), label + " width is horizontal");
                        Assert.That(normal.Z, Is.GreaterThanOrEqualTo(TreeTemplateBuilder.VerticalAxisThreshold - 1e-4f), label);
                        Assert.That(Vector3.Dot(normal, a), Is.EqualTo(0).Within(1e-4f), label);
                    } else {
                        flat++;
                        Assert.That((normal - Vector3.UnitZ).Length(), Is.LessThan(1e-4f), label + " flat");
                        Assert.That(c.Select(p => p.Z), Has.All.EqualTo(anchor.Z).Within(tol), label);
                    }
                }
            }
        }
        Assert.That(billboards, Is.GreaterThan(0));
        Assert.That(flat, Is.GreaterThan(0), "some rotated species have near-vertical axes");
    }

    [Test]
    public void NearVerticalAxesFallBackToTheFlatCard() {
        const float heading = 0.4f;
        PlacedLeafCard Place(Vector3 axis) =>
            TreeTemplateBuilder.PlaceCard(new LeafCard(new Vector3(1, 2, 3), Vector3.Normalize(axis), 2f, heading), Quaternion.Identity, 1, new Vector3(0, 0, 0.1f));
        static Vector3 Tilted(float degrees, float azimuth) {
            float r = degrees * MathF.PI / 180;
            return new Vector3(MathF.Sin(r) * MathF.Cos(azimuth), MathF.Sin(r) * MathF.Sin(azimuth), MathF.Cos(r));
        }

        // The threshold is sin 15 degrees: just inside is flat (normal +Z, V along the axis's azimuth), just outside a billboard.
        Assert.That(TreeTemplateBuilder.VerticalAxisThreshold, Is.EqualTo(MathF.Sin(15 * MathF.PI / 180)).Within(1e-6f));
        foreach (float azimuth in new[] { 0f, 1f, 2.5f, -2f })
            foreach (float sign in new[] { 1f, -1f }) {
                var inside = Place(Tilted(14.9f, azimuth) * new Vector3(1, 1, sign));
                Assert.That(inside.Normal, Is.EqualTo(Vector3.UnitZ), $"azimuth {azimuth} sign {sign}");
                var v = Vector3.Normalize(inside.TopLeft - inside.BottomLeft);
                Assert.That((v - new Vector3(MathF.Cos(azimuth), MathF.Sin(azimuth), 0)).Length(), Is.LessThan(1e-4f), "V follows the azimuth");
                Assert.That(Vector3.Dot(Vector3.Cross(inside.BottomRight - inside.BottomLeft, inside.TopLeft - inside.BottomLeft), inside.Normal), Is.GreaterThan(0));
                Assert.That(inside.TopLeft.Z, Is.EqualTo(3f).Within(1e-5f));
                var outside = Place(Tilted(15.1f, azimuth) * new Vector3(1, 1, sign));
                Assert.That(outside.Normal.Z, Is.EqualTo(MathF.Sin(15.1f * MathF.PI / 180)).Within(1e-4f), $"azimuth {azimuth} sign {sign}");
            }
        // Exactly vertical, up or down: the cluster's original heading decides, V a quarter turn on from it.
        foreach (float z in new[] { 1f, -1f }) {
            var card = Place(new Vector3(0, 0, z));
            Assert.That(card.Normal, Is.EqualTo(Vector3.UnitZ));
            var u = Vector3.Normalize(card.BottomRight - card.BottomLeft); var v = Vector3.Normalize(card.TopLeft - card.BottomLeft);
            Assert.That((u - new Vector3(MathF.Cos(heading), MathF.Sin(heading), 0)).Length(), Is.LessThan(1e-4f));
            Assert.That((v - new Vector3(-MathF.Sin(heading), MathF.Cos(heading), 0)).Length(), Is.LessThan(1e-4f));
            Assert.That(((card.BottomLeft + card.TopRight) / 2f - new Vector3(1, 2, 3)).Length(), Is.LessThan(1e-5f));
        }
    }

    [Test]
    public void CardCornersCarryTheLeafQuadrantUvsInTheirOrientation() {
        // Bottom left, bottom right, top right, top left: counterclockwise from above. Image-row V is 1 - native V, so the
        // native 0.52..1.0 quadrant is rows 0.48 (bottom) to 0 (top).
        (float U, float V)[] uv = [(0.52f, 0.48f), (0.98f, 0.48f), (0.98f, 0f), (0.52f, 0f)];
        foreach (var t in LindenPlantTable.Trees) {
            var template = TreeTemplateBuilder.Build(t.Species, 4);
            var placed = template.PlaceLeafCards(Quaternion.Identity, 1, new Vector3(0, 0, 0.1f));
            for (int i = 0; i < t.LeafCount; i++) {
                var leaf = t.GetLeaf(i);
                var a = Vector3.Normalize(leaf.Row2);
                float horizontal = MathF.Sqrt(a.X * a.X + a.Y * a.Y);
                Vector3 uDir, vDir;
                if (horizontal >= TreeTemplateBuilder.VerticalAxisThreshold) {
                    var n = Vector3.Normalize(Vector3.UnitZ - a * Vector3.Dot(Vector3.UnitZ, a));
                    uDir = Vector3.Cross(a, n); vDir = a;
                } else {
                    float azimuth = horizontal > 1e-6f ? MathF.Atan2(a.Y, a.X) : leaf.Heading + MathF.PI / 2;
                    uDir = new Vector3(MathF.Sin(azimuth), -MathF.Cos(azimuth), 0); vDir = new Vector3(MathF.Cos(azimuth), MathF.Sin(azimuth), 0);
                }
                var u = uDir * (leaf.Side / 2); var v = vDir * (leaf.Side / 2);
                Vector3[] expected = [leaf.Center - u - v, leaf.Center + u - v, leaf.Center + u + v, leaf.Center - u + v];
                for (int k = 0; k < 4; k++) {
                    var vertex = placed.Vertices[4 * i + k];
                    Assert.That((vertex.Position - expected[k]).Length(), Is.LessThan(Tolerance * Math.Max(1, leaf.Side)), $"{t.Name} card {i} corner {k}");
                    Assert.That(vertex.UV.X, Is.EqualTo(uv[k].U).Within(1e-6f), $"{t.Name} card {i} corner {k} U");
                    Assert.That(vertex.UV.Y, Is.EqualTo(uv[k].V).Within(1e-6f), $"{t.Name} card {i} corner {k} V");
                }
                Assert.That((placed.Triangles[2 * i].A, placed.Triangles[2 * i].B, placed.Triangles[2 * i].C), Is.EqualTo((4 * i, 4 * i + 1, 4 * i + 2)));
                Assert.That((placed.Triangles[2 * i + 1].A, placed.Triangles[2 * i + 1].B, placed.Triangles[2 * i + 1].C), Is.EqualTo((4 * i, 4 * i + 2, 4 * i + 3)));
            }
        }
    }

    [Test]
    public void BarkUsesTheLeftHalfOfTheTextureWithRepeatedV() {
        foreach (var t in LindenPlantTable.Trees) {
            var template = TreeTemplateBuilder.Build(t.Species, 3);
            foreach (var tri in template.Mesh.Triangles.Where(x => x.Face == TreeTemplateBuilder.BarkFace))
                foreach (int v in new[] { tri.A, tri.B, tri.C }) {
                    var uv = template.Mesh.Vertices[v].UV;
                    Assert.That(uv.X, Is.InRange(0f, 0.49f), t.Name);
                    // Native V runs (1 - z/2) * repeat_z over z -0.1..1.1, so image-row V is 1 - that.
                    Assert.That(uv.Y, Is.InRange(1 - 1.05f * t.RepeatTrunkZ - 1e-5f, 1 - 0.45f * t.RepeatTrunkZ + 1e-5f), t.Name);
                }
        }
    }

    [Test]
    public void EveryBarkTriangleFacesAwayFromTheAxisOfItsSegment() {
        // On drooped, twisted and trunk-continuing frames too, not just an upright trunk: each triangle lies on the
        // ring surface of at least one segment, and its normal points away from the axis of every segment it lies on.
        foreach (var t in LindenPlantTable.Trees)
            foreach (int sides in AllSides) {
                var template = TreeTemplateBuilder.Build(t.Species, sides);
                var segments = Enumerable.Range(0, t.SegmentCount).Select(t.GetSegment).Where(x => x.Length > 1e-6f && x.Width > 1e-6f).ToArray();
                foreach (var tri in template.Mesh.Triangles.Where(x => x.Face == TreeTemplateBuilder.BarkFace)) {
                    Vector3 a = template.Mesh.Vertices[tri.A].Position, b = template.Mesh.Vertices[tri.B].Position, c = template.Mesh.Vertices[tri.C].Position;
                    var normal = Vector3.Cross(b - a, c - a);
                    var centroid = (a + b + c) / 3f;
                    var owners = segments.Where(s => OnRingSurface(t, s, a) && OnRingSurface(t, s, b) && OnRingSurface(t, s, c)).ToArray();
                    Assert.That(owners, Is.Not.Empty, $"{t.Name} at {sides} sides: a bark triangle lies on no segment");
                    foreach (var s in owners) {
                        float z = Vector3.Dot(centroid - s.Origin, s.Row2) / Vector3.Dot(s.Row2, s.Row2);
                        var outward = centroid - (s.Origin + s.Row2 * z);
                        Assert.That(Vector3.Dot(normal, outward), Is.GreaterThan(0), $"{t.Name} at {sides} sides");
                    }
                }
            }

        // Does the point have the local position of a ring vertex of this segment: a reference ring's Z and radius at a
        // multiple of the angle step (or on the axis for a peaked cap)?
        static bool OnRingSurface(TreeSpeciesRecord t, TreeSegment s, Vector3 p) {
            var d = p - s.Origin;
            float x = Vector3.Dot(d, s.Row0) / Vector3.Dot(s.Row0, s.Row0), y = Vector3.Dot(d, s.Row1) / Vector3.Dot(s.Row1, s.Row1),
                z = Vector3.Dot(d, s.Row2) / Vector3.Dot(s.Row2, s.Row2);
            for (int k = 0; k < t.RingCount; k++) {
                var ring = t.GetRing(k);
                if (Math.Abs(z - ring.Z) > 1e-4f) continue;
                float radial = MathF.Sqrt(x * x + y * y);
                if (Math.Abs(radial - ring.Radius) <= 1e-4f) return true;
            }
            return false;
        }
    }

    [Test]
    public void BoundsHoldTheBarkAndTheCardsInBothPosesAndAreDetailIndependentForTheFilter() {
        foreach (var t in LindenPlantTable.Trees)
            foreach (int sides in AllSides) {
                var template = TreeTemplateBuilder.Build(t.Species, sides);
                var points = template.Mesh.Vertices.Select(v => v.Position).ToList();
                // The billboard pose at identity rotation (+0.1 cancels the base offset) and the flat pose at the cluster's heading.
                points.AddRange(template.PlaceLeafCards(Quaternion.Identity, 1, new Vector3(0, 0, 0.1f)).Vertices.Select(v => v.Position));
                foreach (var card in template.Cards) {
                    float h = card.Side / 2;
                    var u = new Vector3(MathF.Cos(card.Heading), MathF.Sin(card.Heading), 0) * h; var v = new Vector3(-MathF.Sin(card.Heading), MathF.Cos(card.Heading), 0) * h;
                    points.AddRange([card.Anchor - u - v, card.Anchor + u - v, card.Anchor + u + v, card.Anchor - u + v]);
                }
                var min = new Vector3(float.PositiveInfinity); var max = new Vector3(float.NegativeInfinity);
                foreach (var p in points) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
                var b = template.Bounds;
                Assert.That((b.Min - min).Length() + (b.Max - max).Length(), Is.LessThan(1e-3f * Math.Max(1, (max - min).Length())), $"{t.Name} at {sides} sides");
                Assert.That(TreeTemplateBuilder.GetBounds(t.Species), Is.EqualTo(TreeTemplateBuilder.Build(t.Species, 5).Bounds));
            }
        // Palm 1: the highest point is the billboard's top edge, mid-height + half the extent along the 25 degree axis;
        // the trunk's peaked base reaches 0.1 below the base.
        var palm = TreeTemplateBuilder.GetBounds(3).Value;
        Assert.That(palm.Max.Z, Is.EqualTo(9 + 5 * Math.Cos(25 * Math.PI / 180)).Within(Tolerance));
        Assert.That(palm.Min.Z, Is.EqualTo(-0.1f * 9).Within(Tolerance));
        Assert.That(palm.Size.X, Is.GreaterThan(5f), "cards spread wider than one card");
    }

    [Test]
    public void FailuresOmitOrReject() {
        Assert.That(TreeTemplateBuilder.Build(21, 4), Is.Null, "undefined species");
        Assert.That(TreeTemplateBuilder.Build(255, 4), Is.Null);
        Assert.That(TreeTemplateBuilder.Build(-1, 4), Is.Null);
        Assert.That(TreeTemplateBuilder.GetBounds(21), Is.Null);
        Assert.That(TreeTemplateBuilder.GetBounds(-1), Is.Null);
        Assert.That(TreeTemplateBuilder.GetBounds(3), Is.EqualTo(TreeTemplateBuilder.GetBounds(3)), "cached, equal on repeat");
        Assert.Throws<ArgumentOutOfRangeException>(() => TreeTemplateBuilder.Build(1, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => TreeTemplateBuilder.Build(1, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => TreeTemplateBuilder.Build(1, 4, 0));
        var oak = TreeTemplateBuilder.Build(1, 4);
        Assert.Throws<ArgumentOutOfRangeException>(() => oak.PlaceLeafCards(Quaternion.Identity, 0, Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => oak.PlaceLeafCards(Quaternion.Identity, float.NaN, Vector3.Zero));

        // The cap omits a template; it never yields a partial or simplified one.
        int exact = TreeTemplateBuilder.Build(8, 5).TriangleCount;
        Assert.That(exact, Is.EqualTo(160 * 30 + 324 * 2), "Cypress 2 is the largest template");
        Assert.That(exact, Is.LessThanOrEqualTo(TreeTemplateBuilder.MaximumTriangles));
        Assert.That(TreeTemplateBuilder.Build(8, 5, exact), Is.Not.Null);
        Assert.That(TreeTemplateBuilder.Build(8, 5, exact - 1), Is.Null, "the cards' triangles count against the cap");
        Assert.That(TreeTemplateBuilder.Build(8, 5, 160 * 30 + 1), Is.Null, "bark alone fits but bark plus cards does not");
        Assert.That(LindenPlantTable.Trees.Max(t => TreeTemplateBuilder.Build(t.Species, 5).TriangleCount), Is.EqualTo(exact));
    }

    [Test]
    public void SidesFollowTheFootprintLikeSculpts() {
        Assert.That(TreeTemplateBuilder.SidesForFootprint(double.NaN), Is.EqualTo(3));
        Assert.That(TreeTemplateBuilder.SidesForFootprint(31.9), Is.EqualTo(3));
        Assert.That(TreeTemplateBuilder.SidesForFootprint(32), Is.EqualTo(4));
        Assert.That(TreeTemplateBuilder.SidesForFootprint(63.9), Is.EqualTo(4));
        Assert.That(TreeTemplateBuilder.SidesForFootprint(64), Is.EqualTo(5));
        Assert.That(TreeTemplateBuilder.SidesForFootprint(double.PositiveInfinity), Is.EqualTo(5));
    }

    [Test]
    public void FaceOrdinalsAreBarkAndLeafOnly() {
        foreach (var t in LindenPlantTable.Trees) {
            var template = TreeTemplateBuilder.Build(t.Species, 5);
            Assert.That(template.Mesh.Triangles.Select(x => x.Face).Distinct(), Is.SubsetOf(new[] { TreeTemplateBuilder.BarkFace }), t.Name);
            Assert.That(template.PlaceLeafCards(Quaternion.Identity, 1, Vector3.Zero).Triangles.Select(x => x.Face).Distinct(),
                Is.EqualTo(new[] { TreeTemplateBuilder.LeafFace }), t.Name);
        }
        Assert.That(TreeTemplateBuilder.FaceCount, Is.EqualTo(2));
    }

    private static Vector3[] Corners(GeometryMesh placed, int card) =>
        [placed.Vertices[4 * card].Position, placed.Vertices[4 * card + 1].Position, placed.Vertices[4 * card + 2].Position, placed.Vertices[4 * card + 3].Position];
}
