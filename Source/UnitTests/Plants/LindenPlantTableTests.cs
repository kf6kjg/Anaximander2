using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Anaximander.Plants;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Plants;

/// <summary>
/// The committed species table against oracles that do not come from the table: every parameter and texture of
/// all 21 tree and 6 grass species transcribed in <see cref="ViewerSpeciesData"/> from the pinned trees.xml/grass.xml,
/// the recursion's closed-form part counts, and geometric invariants of the viewer's branch rule (each branch tilts
/// droop + 25 degrees at rest from its parent and starts at the parent's tip; trunk continuations stay parallel; every
/// recursion multiplies scale by scale_step). Exact skeleton positions are in <see cref="TreeSkeletonOracleTests"/>.
/// </summary>
[TestFixture]
public class LindenPlantTableTests {
    private const float Tolerance = 1e-4f;

    [Test]
    public void ProvenanceNamesThePinnedViewerAndTheCurrentGenerator() {
        Assert.That(LindenPlantTable.ViewerRevision, Is.EqualTo("e5a7184ae263644d4d65d0c6d0a9ab227f9696b8"));
        Assert.That(LindenPlantTable.ViewerSources, Has.Some.StartsWith("indra/newview/llvotree.cpp "));
        Assert.That(LindenPlantTable.ViewerSources, Has.Some.StartsWith("indra/newview/app_settings/trees.xml "));
        var root = RepositoryRoot();
        if (root == null) Assert.Inconclusive("The repository checkout is not above the test directory.");
        // Same digest as generate.py generator_hash(): sorted code files, each "name\0sha256hex\n".
        var dir = Path.Combine(root, "eng", "plant-templates");
        string[] files = ["generate.py", "harness/grass_unit.cpp", "harness/harness_stubs.cpp", "harness/harness_stubs.h",
            "harness/main.cpp", "harness/tree_unit.cpp"];
        var all = new StringBuilder();
        foreach (var name in files.OrderBy(f => f, StringComparer.Ordinal))
            all.Append(name).Append('\0').Append(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(dir, name))))).Append('\n');
        Assert.That(LindenPlantTable.GeneratorSha256, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())))),
            "The generator changed: regenerate the table with eng/plant-templates/generate.py.");
    }

    [Test]
    public void EveryTreeParameterAndTextureMatchesTheTranscribedViewerSettings() {
        Assert.That(LindenPlantTable.Trees.Select(t => t.Species), Is.EqualTo(ViewerSpeciesData.Trees.Select(t => t.Id)));
        Assert.That(LindenPlantTable.Trees, Has.Length.EqualTo(21));
        foreach (var x in ViewerSpeciesData.Trees) {
            var t = LindenPlantTable.FindTree(x.Id);
            Assert.That(t.Name, Is.EqualTo(x.Name), x.Name);
            Assert.That(t.Texture, Is.EqualTo(new UUID(x.Texture)), x.Name);
            // Exact: both sides are the single-precision value of the XML text.
            Assert.That(t.Droop, Is.EqualTo(x.Droop), $"{x.Name} droop");
            Assert.That(t.Twist, Is.EqualTo(x.Twist), $"{x.Name} twist");
            Assert.That(t.Branches, Is.EqualTo(x.Branches), $"{x.Name} branches");
            Assert.That(t.Depth, Is.EqualTo(x.Depth), $"{x.Name} depth");
            Assert.That(t.ScaleStep, Is.EqualTo(x.ScaleStep), $"{x.Name} scale_step");
            Assert.That(t.TrunkDepth, Is.EqualTo(x.TrunkDepth), $"{x.Name} trunk_depth");
            Assert.That(t.BranchLength, Is.EqualTo(x.BranchLength), $"{x.Name} branch_length");
            Assert.That(t.TrunkLength, Is.EqualTo(x.TrunkLength), $"{x.Name} trunk_length");
            Assert.That(t.LeafScale, Is.EqualTo(x.LeafScale), $"{x.Name} leaf_scale");
            Assert.That(t.BillboardScale, Is.EqualTo(x.BillboardScale), $"{x.Name} billboard_scale");
            Assert.That(t.BillboardRatio, Is.EqualTo(x.BillboardRatio), $"{x.Name} billboard_ratio");
            Assert.That(t.TrunkAspect, Is.EqualTo(x.TrunkAspect), $"{x.Name} trunk_aspect");
            Assert.That(t.BranchAspect, Is.EqualTo(x.BranchAspect), $"{x.Name} branch_aspect");
            Assert.That(t.RandomLeafRotate, Is.EqualTo(x.LeafRotate), $"{x.Name} leaf_rotate");
            Assert.That(t.NoiseMag, Is.EqualTo(x.NoiseMag), $"{x.Name} noise_mag");
            Assert.That(t.NoiseScale, Is.EqualTo(x.NoiseScale), $"{x.Name} noise_scale");
            Assert.That(t.Taper, Is.EqualTo(x.Taper), $"{x.Name} taper");
            Assert.That(t.RepeatTrunkZ, Is.EqualTo(x.RepeatZ), $"{x.Name} repeat_z");
        }
    }

    [Test]
    public void GrassSpeciesAndConstantsMatchTheTranscribedViewerSettings() {
        Assert.That(LindenPlantTable.Grasses.Select(g => g.Species), Is.EqualTo(ViewerSpeciesData.Grasses.Select(g => g.Id)));
        Assert.That(LindenPlantTable.Grasses, Has.Length.EqualTo(6));
        foreach (var x in ViewerSpeciesData.Grasses) {
            var g = LindenPlantTable.FindGrass(x.Id);
            Assert.That(g.Name, Is.EqualTo(x.Name));
            Assert.That((g.Texture, g.BladeSizeX, g.BladeSizeY), Is.EqualTo((new UUID(x.Texture), x.BladeSizeX, x.BladeSizeY)), x.Name);
        }
        Assert.That((LindenPlantTable.GrassMaxBlades, LindenPlantTable.GrassBladeBase, LindenPlantTable.GrassBladeHeight,
            LindenPlantTable.GrassDistributionSd), Is.EqualTo((ViewerSpeciesData.GrassMaxBlades, ViewerSpeciesData.GrassBladeBase,
            ViewerSpeciesData.GrassBladeHeight, ViewerSpeciesData.GrassDistributionSd)));
        Assert.That(LindenPlantTable.BaseOffsetZ, Is.EqualTo(-0.1f));
    }

    [Test]
    public void IntegerFieldsAreParsedAsTheViewerTruncatesThem() {
        // trees.xml writes trunk_depth="3.0", "6.0" and "0.1"; the viewer's stream conversion stops at the point.
        Assert.That(LindenPlantTable.FindTree(8).TrunkDepth, Is.EqualTo(3), "Cypress 2");
        Assert.That(LindenPlantTable.FindTree(9).TrunkDepth, Is.EqualTo(6), "Pine 2");
        Assert.That(LindenPlantTable.FindTree(15).TrunkDepth, Is.EqualTo(0), "Fern");
        Assert.That(LindenPlantTable.FindTree(14).Branches, Is.EqualTo(3.6f), "Eucalyptus keeps fractional branches");
    }

    [Test]
    public void UnknownSpeciesFallBackToTheLowestDefinedSpecies() {
        Assert.That(LindenPlantTable.FindTree(21), Is.Null);
        Assert.That(LindenPlantTable.ResolveTree(21).Species, Is.Zero);
        Assert.That(LindenPlantTable.ResolveTree(255).Species, Is.Zero);
        Assert.That(LindenPlantTable.ResolveTree(7).Species, Is.EqualTo(7));
        Assert.That(LindenPlantTable.FindGrass(6), Is.Null);
        Assert.That(LindenPlantTable.ResolveGrass(6).Species, Is.Zero);
    }

    [Test]
    public void PartCountsFollowTheRecursion() {
        foreach (var t in LindenPlantTable.Trees) {
            int b = (int)t.Branches;
            Assert.That((t.SegmentCount, t.LeafCount), Is.EqualTo((Segments(t.Depth, t.TrunkDepth, b), Leaves(t.Depth, t.TrunkDepth, b))), t.Name);
        }
        Assert.That((LindenPlantTable.FindTree(1).SegmentCount, LindenPlantTable.FindTree(1).LeafCount), Is.EqualTo((21, 64)), "Oak");
        Assert.That((LindenPlantTable.FindTree(7).SegmentCount, LindenPlantTable.FindTree(7).LeafCount), Is.EqualTo((40, 81)), "Cypress 1");
        Assert.That((LindenPlantTable.FindTree(8).SegmentCount, LindenPlantTable.FindTree(8).LeafCount), Is.EqualTo((160, 324)), "Cypress 2");

        static int Segments(int depth, int trunk, int b) => depth > 0 ? 1 + b * Segments(depth - 1, 0, b) + (trunk > 0 ? Segments(depth, trunk - 1, b) : 0) : 0;
        static int Leaves(int depth, int trunk, int b) => depth > 0 ? b * Leaves(depth - 1, 0, b) + (trunk > 0 ? Leaves(depth, trunk - 1, b) : 0) : 1;
    }

    [Test]
    public void RootSegmentIsTheUprightTrunkTurnedAQuarterAboutZ() {
        foreach (var t in LindenPlantTable.Trees) {
            var root = t.GetSegment(0);
            float width = t.TrunkLength * t.TrunkAspect;
            AssertClose(root.Origin, Vector3.Zero, t.Name);
            AssertClose(root.Row2, new Vector3(0, 0, t.TrunkLength), t.Name);
            AssertClose(root.Row0, new Vector3(0, width, 0), t.Name);
            AssertClose(root.Row1, new Vector3(-width, 0, 0), t.Name);
            Assert.That(root.Length, Is.EqualTo(t.TrunkLength).Within(Tolerance), t.Name);
            Assert.That(root.Width, Is.EqualTo(width).Within(Tolerance), t.Name);
        }
    }

    [Test]
    public void BranchesStartAtTipsAndTiltByTheRestDroop() {
        foreach (var t in LindenPlantTable.Trees) {
            double restDroop = (t.Droop + 25) * Math.PI / 180;
            var segments = Enumerable.Range(0, t.SegmentCount).Select(t.GetSegment).ToArray();
            for (int i = 1; i < segments.Length; i++) {
                var s = segments[i];
                var parents = segments.Take(i).Where(p => Near(p.Tip, s.Origin)).ToArray();
                Assert.That(parents, Is.Not.Empty, $"{t.Name} segment {i} does not start at a tip");
                if (s.Length == 0) continue;
                // Some parent is either the trunk below (parallel) or the branch it grows from (rest droop).
                Assert.That(parents.Where(p => p.Length > 0).Any(p => {
                    double angle = Angle(p.Row2, s.Row2);
                    return Math.Abs(angle) < 1e-3 || Math.Abs(angle - restDroop) < 1e-3;
                }), Is.True, $"{t.Name} segment {i}");
            }
            for (int i = 0; i < t.LeafCount; i++) {
                var leaf = t.GetLeaf(i);
                Assert.That(segments.Any(p => Near(p.Tip, leaf.Origin)), Is.True, $"{t.Name} leaf {i} is not at a tip");
                AssertClose(leaf.Center, leaf.Origin + leaf.Row2 * 0.5f, $"{t.Name} leaf {i} centre");
                Assert.That(leaf.Side, Is.EqualTo(leaf.Row0.Length()).Within(Tolerance));
                if (Math.Sqrt(leaf.Row0.X * leaf.Row0.X + leaf.Row0.Y * leaf.Row0.Y) > 1e-3 * leaf.Side)
                    Assert.That(leaf.Heading, Is.EqualTo(MathF.Atan2(leaf.Row0.Y, leaf.Row0.X)).Within(1e-5f), $"{t.Name} leaf {i} heading");
                // scale is scale_step^n after n recursions from the root's 1.
                double steps = Math.Log(leaf.Side / t.LeafScale) / Math.Log(t.ScaleStep);
                if (t.ScaleStep != 1) Assert.That(steps, Is.EqualTo(Math.Round(steps)).Within(1e-3), $"{t.Name} leaf {i} side");
                else Assert.That(leaf.Side, Is.EqualTo(t.LeafScale).Within(Tolerance));
            }
        }
    }

    [Test]
    public void LeafSizesAndTipsOfSimpleSpecies() {
        // Oak: depth 3, no trunk continuation, so every cluster is three steps from the root: 7 * 0.7^3.
        var oak = LindenPlantTable.FindTree(1);
        Assert.That(Enumerable.Range(0, oak.LeafCount).Select(i => oak.GetLeaf(i).Side), Has.All.EqualTo(7 * 0.343f).Within(Tolerance));
        var cypress = LindenPlantTable.FindTree(7);
        Assert.That(Enumerable.Range(0, cypress.LeafCount).Select(i => cypress.GetLeaf(i).Side), Has.All.EqualTo(70 * 0.0625f).Within(Tolerance));

        // Palm 1: one 9-unit trunk and three clusters at its tip, side 10 * 0.5, tilted 25 degrees, 120 degrees apart.
        var palm = LindenPlantTable.FindTree(3);
        Assert.That((palm.SegmentCount, palm.LeafCount), Is.EqualTo((1, 3)));
        double tilt = 25 * Math.PI / 180;
        var azimuths = new double[3];
        for (int i = 0; i < 3; i++) {
            var leaf = palm.GetLeaf(i);
            AssertClose(leaf.Origin, new Vector3(0, 0, 9), "palm tip");
            Assert.That(leaf.Side, Is.EqualTo(5f).Within(Tolerance));
            Assert.That(leaf.Center.Z, Is.EqualTo(9 + 2.5 * Math.Cos(tilt)).Within(Tolerance));
            Assert.That(Math.Sqrt(leaf.Center.X * leaf.Center.X + leaf.Center.Y * leaf.Center.Y), Is.EqualTo(2.5 * Math.Sin(tilt)).Within(Tolerance));
            azimuths[i] = Math.Atan2(leaf.Center.Y, leaf.Center.X);
        }
        for (int i = 0; i < 3; i++)
            for (int j = i + 1; j < 3; j++) {
                double d = Math.Abs(Math.IEEERemainder(azimuths[i] - azimuths[j], 2 * Math.PI));
                Assert.That(d, Is.EqualTo(2 * Math.PI / 3).Within(1e-4), "palm clusters 120 degrees apart");
            }
    }

    [Test]
    public void ReferenceRingsAreThePeakedNoiseFreeCylinder() {
        foreach (var t in LindenPlantTable.Trees) {
            Assert.That(t.RingCount, Is.EqualTo(5), t.Name);
            float[] z = [-0.1f, 0, 0.5f, 1, 1.1f];
            for (int k = 0; k < 5; k++) {
                var (ringZ, radius, v) = t.GetRing(k);
                Assert.That(ringZ, Is.EqualTo(z[k]).Within(1e-6f), t.Name);
                Assert.That(v, Is.EqualTo((1 - z[k] / 2) * t.RepeatTrunkZ).Within(1e-5f), t.Name);
                // Tapered radius 0.65 * (1 + (taper - 1) z) widened by 1 + 1.2 |z - 0.66|; zero at the peaked caps.
                double expected = k is 0 or 4 ? 0 : 0.65 * (1 + (t.Taper - 1) * z[k]) * (1 + 1.2 * Math.Abs(z[k] - 0.66));
                Assert.That(radius, Is.EqualTo(expected).Within(1e-5), $"{t.Name} ring {k}");
            }
        }
    }

    internal static string RepositoryRoot() {
        for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Anaximander.slnx")) && Directory.Exists(Path.Combine(dir.FullName, "eng", "plant-templates")))
                return dir.FullName;
        return null;
    }

    private static bool Near(Vector3 a, Vector3 b) => (a - b).Length() <= Tolerance * Math.Max(1, a.Length());
    private static double Angle(Vector3 a, Vector3 b) =>
        Math.Acos(Math.Clamp(Vector3.Dot(a, b) / (double)(a.Length() * b.Length()), -1, 1));
    private static void AssertClose(Vector3 actual, Vector3 expected, string message) =>
        Assert.That((actual - expected).Length(), Is.LessThanOrEqualTo(Tolerance * Math.Max(1, expected.Length())), $"{message}: {actual} vs {expected}");
}
