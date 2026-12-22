using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using Anaximander.Sprites;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;
using static UnitTests.Geometry.AnimeshFixtures;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0092 through the production path: each row of its rules table in the 2D tile, a creature past its prim's box and over a region's edge in 2D and 3D, the 3D bake's
/// key and reuse, and what may not leave the renderer. The creature is a 2 m body round the root prim and an arm from 1 to 7 m along x that a joint turns.
/// </summary>
[TestFixture, Category("Rendering")]
public class AnimeshRenderTests {
    private static readonly SKColor Ground = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
    private static readonly Color4 Green = new(0f, 1f, 0f, 1f);
    private static readonly Guid RegionId = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f"), EastId = Guid.Parse("0c9d8e7f-6a5b-4c3d-8e2f-1a0b9c8d7e6f");
    private static readonly Vector3 Middle = new(128, 128, 40);

    /// <summary>A prim of a linkset as the geometry query gives it: its own row, and its root's marks.</summary>
    internal static Prim Row(Guid? mesh, Vector3 root, Vector3 scale, uint? mark = 1, Guid? linkset = null, LinksetAnimation animation = null, Vector3? offset = null, Guid? rootMesh = null,
            Guid? region = null, Quaternion? rotation = null, byte flags = 0) {
        var prim = ShapeRenderTests.Prim(PrimShape.Box, root, scale, rotation, StructureBakeTests.Solid(Green));
        Fixtures.Set(prim, "Id", Guid.NewGuid());
        Fixtures.Set(prim, "LinksetId", linkset ?? prim.Id);
        Fixtures.Set(prim, "RegionId", (Guid?)(region ?? RegionId));
        Fixtures.Set(prim, "ExtraParams", mesh == null ? null : ExtraParams(mesh, flags, offset == null ? mark : null));
        if (offset is { } child) { Fixtures.Set(prim, "Position", child); Fixtures.Set(prim, "RootRotation", (Quaternion?)(rotation ?? Quaternion.Identity)); Fixtures.Set(prim, "Rotation", (Quaternion?)Quaternion.Identity); }
        if (mark != null) Fixtures.Set(prim, "RootExtraParams", ExtraParams(rootMesh ?? (offset == null ? mesh : null), 0, mark));
        prim.Animation = animation;
        return prim;
    }

    private sealed class Scene : IAsyncDisposable {
        internal readonly SculptRenderTests.Assets Assets = new();
        internal readonly TextureCache Cache;
        internal readonly OBBRenderer Renderer;
        internal readonly List<string> Warnings = new();
        internal readonly Guid Creature;
        internal Scene(bool unlimited = false, string cell = "0.25") {
            var config = Fixtures.Config(".");
            if (unlimited) config.MapTileInfo.DetailCellSize = cell;
            Cache = new TextureCache(Assets.Read) { MeshLimits = unlimited ? MeshLimits.Unlimited : MeshLimits.Default };
            Renderer = new OBBRenderer(config, Cache) { AnimeshWarning = Warnings.Add };
            Creature = Assets.Add(CreatureAsset(), MeshAssetType).Id;
        }
        internal Guid Animation(byte[] data, sbyte type = AnimationAssetType) => Assets.Add(data, type).Id;
        internal async Task<SKColor[]> Tile(params Prim[] prims) {
            using var bitmap = new DirectBitmap(256, 256);
            await Renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, bitmap);
            if (prims.Length > 0) Fixtures.Review($"animesh-{TestContext.CurrentContext.Test.Name}-{Guid.NewGuid():N}.png", bitmap.Bitmap);
            return bitmap.Bitmap.Pixels;
        }
        public ValueTask DisposeAsync() => Cache.DisposeAsync();
    }

    /// <summary>The box of drawn pixels in region metres: west, south, east, north.</summary>
    private static (int West, int South, int East, int North)? Drawn(SKColor[] tile) {
        var hit = Enumerable.Range(0, tile.Length).Where(i => tile[i] == SKColors.Lime).Select(i => (X: i % 256, Y: 255 - i / 256)).ToArray();
        return hit.Length == 0 ? null : (hit.Min(p => p.X), hit.Min(p => p.Y), hit.Max(p => p.X) + 1, hit.Max(p => p.Y) + 1);
    }
    private static LinksetAnimation One(Guid asset) => new(LinksetAnimationStatus.One, asset);

    // The three pictures of the creature round (128, 128): as an ordinary mesh in its prim's 20 x 4 x 4 m box, at rest, and with its arm turned to the north.
    private static readonly (int, int, int, int) Boxed = (118, 126, 138, 130), Rest = (127, 127, 135, 129), Turned = (127, 127, 129, 135);
    private static readonly Vector3 Box = new(20, 4, 4);

    // ---- The rules table --------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ARiggedMeshOutsideAnAnimatedObjectIsAnOrdinaryMesh() {
        await using var scene = new Scene();
        var animation = One(scene.Animation(ArmTurned(90)));
        Assert.That(Drawn(await scene.Tile(Row(scene.Creature, Middle, Box, mark: null, animation: animation))), Is.EqualTo(Boxed), "no mark");
        Assert.That(Drawn(await scene.Tile(Row(scene.Creature, Middle, Box, mark: 0, animation: animation))), Is.EqualTo(Boxed), "the mark's bit clear");
        Assert.That(Drawn(await scene.Tile(Row(scene.Creature, Middle, Box, mark: 0xFFFFFFFE, animation: animation))), Is.EqualTo(Boxed), "junk in the flag word");
        // A child's own mark means nothing: only the root's row counts.
        var child = Row(scene.Creature, Middle, Box, mark: null);
        Fixtures.Set(child, "ExtraParams", ExtraParams(scene.Creature, 0, 1));
        Assert.That(Drawn(await scene.Tile(child)), Is.EqualTo(Boxed));
        Assert.That(scene.Warnings, Is.Empty);
    }

    [Test]
    public async Task OneAnimationPosesItAtItsStartWhicheverPrimHoldsIt() {
        await using var scene = new Scene();
        // The loop starts at 1 s, where the arm points north; at 0 it points east.
        var looping = scene.Animation(Animation(2, true, 1, [new RigTrack("mTorso", [(0, Quaternion.Identity), (1, About('z', 90)), (2, Quaternion.Identity)])]));
        Assert.That(Drawn(await scene.Tile(Row(scene.Creature, Middle, Box, animation: One(looping)))), Is.EqualTo(Turned));
        // Without a loop, its first frame.
        var once = scene.Animation(Animation(2, false, 1, [new RigTrack("mTorso", [(0, About('z', 90)), (1, Quaternion.Identity)])]));
        Assert.That(Drawn(await scene.Tile(Row(scene.Creature, Middle, Box, animation: One(once)))), Is.EqualTo(Turned));
        // A child prim's mesh is posed on the same skeleton, at the root prim: its own place, turn and scale do not matter.
        var root = Row(scene.Creature, Middle, Box, animation: One(looping));
        var child = Row(scene.Creature, Middle, new Vector3(3, 9, 2), linkset: root.Id, animation: One(looping), offset: new Vector3(40, 10, 5), rootMesh: scene.Creature);
        Assert.That(Drawn(await scene.Tile(child)), Is.EqualTo(Turned));
        Assert.That(scene.Warnings, Is.Empty);
    }

    [Test]
    public async Task WithoutOneUsableAnimationItIsDrawnAtRest() {
        await using var scene = new Scene();
        Task<SKColor[]> With(LinksetAnimation animation) => scene.Tile(Row(scene.Creature, Middle, Box, animation: animation));
        Assert.That(Drawn(await With(new LinksetAnimation(LinksetAnimationStatus.Several))), Is.EqualTo(Rest), "several distinct animations");
        Assert.That(Drawn(await With(LinksetAnimation.None)), Is.EqualTo(Rest), "none in the inventories");
        Assert.That(scene.Warnings, Is.Empty, "neither is a fault");

        var good = ArmTurned(90);
        foreach (var (what, id) in new[] {
            ("missing", Guid.NewGuid()), ("damaged", scene.Animation(good[..^9])), ("another kind of asset", scene.Animation(good, type: 0)), ("no asset id", Guid.Empty),
            ("over a limit", scene.Animation(new byte[(4 << 20) + 1])),
        }) {
            scene.Warnings.Clear();
            var prim = Row(scene.Creature, Middle, Box, animation: One(id));
            Assert.That(Drawn(await scene.Tile(prim)), Is.EqualTo(Rest), what);
            var again = Row(scene.Creature, Middle, Box, animation: One(id), linkset: prim.LinksetId);
            Assert.That(Drawn(await scene.Tile(again)), Is.EqualTo(Rest), what);
            Assert.That(scene.Warnings, Has.Count.EqualTo(1), what + ": one warning, not one a render");
        }
        // A read that was refused: every linkset at rest, one warning.
        scene.Warnings.Clear();
        var refused = new LinksetAnimation(LinksetAnimationStatus.Unreadable, Failure: "MySQL operation failed (code 1142). Existing state is retained.");
        await scene.Tile(Row(scene.Creature, Middle, Box, animation: refused), Row(scene.Creature, new Vector3(60, 60, 40), Box, animation: refused));
        Assert.That(scene.Warnings.Single(), Does.Contain("1142").And.Contain("rest poses"));
    }

    [Test]
    public async Task ADamagedSkinOmitsItsMeshWithOneWarningAndAnUnreadableOneIsNoSkin() {
        await using var scene = new Scene();
        var damaged = scene.Assets.Add(Rigged(CreatureJoints, CreatureBinds, Creature, edit: s => With(s, "bind_shape_matrix", null)), MeshAssetType).Id;
        Prim Of(Guid mesh) => Row(mesh, Middle, Box);
        Assert.That(Drawn(await scene.Tile(Of(damaged))), Is.Null);
        Assert.That(Drawn(await scene.Tile(Of(damaged))), Is.Null);
        Assert.That(scene.Warnings.Single(), Does.Contain("cannot be posed"));
        // Unmarked, the same mesh is an ordinary one: its skin is not read.
        Assert.That(Drawn(await scene.Tile(Row(damaged, Middle, Box, mark: null))), Is.EqualTo(Boxed));
        // A skin block the viewer cannot read leaves the mesh without one.
        scene.Warnings.Clear();
        var unreadable = scene.Assets.Add(Asset([Face(Creature)], [1, 2, 3, 4]), MeshAssetType).Id;
        Assert.That(Drawn(await scene.Tile(Of(unreadable))), Is.EqualTo(Boxed));
        Assert.That(scene.Warnings.Single(), Does.Contain("without a skeleton"));
        // An unknown joint is the pelvis, as in the viewer: the arm stays with the body, 0.084 m lower than on its own joint.
        scene.Warnings.Clear();
        var unknown = scene.Assets.Add(Rigged(["mPelvis", "mTentacle"], CreatureBinds, Creature), MeshAssetType).Id;
        Assert.That(Drawn(await scene.Tile(Of(unknown))), Is.EqualTo(Rest));
        Assert.That(scene.Warnings, Is.Empty);
    }

    [Test]
    public async Task WhatIsNotRiggedStaysWhereItIsStored() {
        await using var scene = new Scene();
        var quad = scene.Assets.Add(MeshTestAssets.Asset([MeshTestAssets.Quad()]), MeshAssetType).Id;
        var root = Row(scene.Creature, Middle, Box);
        var alone = await scene.Tile(root);
        Prim[] still = [
            Row(quad, Middle, new Vector3(4, 4, 1), linkset: root.Id, offset: new Vector3(30, 0, 0), rootMesh: scene.Creature),
            Row(null, Middle, new Vector3(6, 2, 2), linkset: root.Id, offset: new Vector3(-30, 0, 0), rootMesh: scene.Creature),
        ];
        var all = await scene.Tile([Row(scene.Creature, Middle, Box, linkset: root.Id), .. still]);
        Assert.That((all[127 * 256 + 158], all[127 * 256 + 98], all[127 * 256 + 128]), Is.EqualTo((SKColors.Lime, SKColors.Lime, SKColors.Lime)));
        Assert.That(all.Count(c => c == SKColors.Lime), Is.EqualTo(alone.Count(c => c == SKColors.Lime) + 16 + 12));
        // A marked linkset with no rigged mesh at all is an ordinary linkset (LLViewerObject::updateControlAvatar).
        Assert.That(Drawn(await scene.Tile(Row(quad, Middle, new Vector3(4, 4, 1)))), Is.EqualTo((126, 126, 130, 130)));
        Assert.That(scene.Warnings, Is.Empty);
    }

    // ---- Extents ----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task APrimTooSmallForTheSizeRuleIsDrawnOnlyWhenItsSkeletonMakesItLarger() {
        await using var scene = new Scene();
        Prim Small(Guid mesh, Vector3? scale = null) { var prim = Row(mesh, Middle, scale ?? new Vector3(0.5f, 0.5f, 0.5f)); Fixtures.Set(prim, "OnlyWhenPosed", true); return prim; }
        var quad = scene.Assets.Add(MeshTestAssets.Asset([MeshTestAssets.Quad()]), MeshAssetType).Id;
        Assert.That(Drawn(await scene.Tile(Small(scene.Creature))), Is.EqualTo(Rest));
        Assert.That(Drawn(await scene.Tile(Small(quad, new Vector3(1, 1, 1)))), Is.Null, "unrigged: dropped, as the query dropped it before");
        // The rule on what is drawn: a creature half a metre long is dropped however large its prim is.
        var tiny = scene.Assets.Add(Rigged(["mPelvis"], [PelvisBind], [new RigBox(new(-0.25f, -0.25f, 0.8f), new(0.25f, 0.25f, 1.3f), (0, 1))]), MeshAssetType).Id;
        Assert.That(Drawn(await scene.Tile(Row(tiny, Middle, new Vector3(20, 20, 20)))), Is.Null);
    }

    [Test]
    public async Task ACreatureOverARegionsEdgeIsDrawnOnBothSidesHoweverSmallItsPrim() {
        await using var scene = new Scene();
        // Rooted 3 m inside the west region, its arm reaches 4 m into the east one; its prim's box reaches neither the edge nor, by far, the arm's end.
        var here = new Vector3(253, 128, 40);
        Prim West(Vector3 at) => Row(scene.Creature, at, new Vector3(1.5f, 1.5f, 1.5f));
        var west = Drawn(await scene.Tile(West(here)));
        var east = Drawn(await scene.Tile(West(here - new Vector3(256, 0, 0))));
        Assert.That(west, Is.EqualTo((252, 127, 256, 129)));
        Assert.That(east, Is.EqualTo((0, 128, 4, 129)), "the arm alone: a metre wide between two rows of pixel centres");

        // The 3D bake's inputs and what they reach: over the edge it is an input of both, 8 m of margin away it is one, past the margin of neither.
        async Task<List<Prim>> Inputs(Vector3 at) { var prim = West(at); await scene.Renderer.PoseAnimeshAsync([prim], CancellationToken.None); return StructureBake.Inputs([prim], 1000); }
        Assert.That(await Inputs(here - new Vector3(256, 0, 0)), Has.Count.EqualTo(1));
        Assert.That(await Inputs(new Vector3(-14, 128, 40)), Has.Count.EqualTo(1), "the arm ends at -7");
        Assert.That(await Inputs(new Vector3(-16, 128, 40)), Is.Empty, "the arm ends at -9");
        Assert.That(await Inputs(new Vector3(264, 128, 40)), Has.Count.EqualTo(1), "the body begins at 263");
        Assert.That(await Inputs(new Vector3(266, 128, 40)), Is.Empty);
        var plain = West(new Vector3(-14, 128, 40)); // the same prim unposed reaches less than 6 m
        Assert.That(StructureBake.Inputs([plain], 1000), Is.Empty);
    }

    // A large cell size reads farther round a region than 8 m (ADR 0093): what is posed must reach as far as what is read, or a creature is missing from a neighbour's bake.
    [TestCase("0.25", 8)] [TestCase("4", 32)] [TestCase("8", 64)]
    public async Task ACreatureIsPosedAsFarFromARegionAsItsCellSizeReads(string cell, double margin) {
        await using var scene = new Scene(unlimited: true, cell: cell);
        Assert.That(StructureLimits.Unlimited.MarginFor(scene.Renderer.Detail.Metres), Is.EqualTo(margin));
        async Task<int> Inputs(double armEnd) { // the arm ends 7 m east of the root
            var prim = Row(scene.Creature, new Vector3((float)armEnd - 7, 128, 40), new Vector3(1.5f, 1.5f, 1.5f));
            await scene.Renderer.PoseAnimeshAsync([prim], CancellationToken.None);
            return StructureBake.Inputs([prim], 1000, margin: margin).Count;
        }
        Assert.That(await Inputs(1 - margin), Is.EqualTo(1));
        Assert.That(await Inputs(-1 - margin), Is.Zero);
    }

    [Test]
    public async Task BothRegionsBakeTheirSideOfACreatureOverTheirEdgeAndTheVoidGetsItWhole() {
        await using var scene = new Scene();
        async Task<StructureMesh> Bake(Guid region, Vector3 at, int neighbours) {
            var prim = Row(scene.Creature, at, new Vector3(1.5f, 1.5f, 1.5f), region: RegionId);
            var baker = new RegionStructureBaker(scene.Renderer, null, TimeSpan.FromMinutes(5));
            return (await baker.BakeAsync(region, 0, 0, Fixtures.Terrain((_, _) => 20), [prim], _ => false, CancellationToken.None, neighbours)).Mesh;
        }
        var here = new Vector3(253, 128, 40);
        var west = (await Bake(RegionId, here, StructureBake.AllNeighbours)).Bounds();
        var east = (await Bake(EastId, here - new Vector3(256, 0, 0), StructureBake.AllNeighbours)).Bounds();
        Assert.That((west.Reach.MinX, west.Reach.MaxX), Is.EqualTo((252.0, 256.0)).Within(0.26));
        Assert.That((east.Reach.MinX, east.Reach.MaxX), Is.EqualTo((0.0, 4.0)).Within(0.26));
        Assert.That((west.MinUp, west.MaxUp), Is.EqualTo((39.5, 40.5)).Within(0.26));
        Assert.That((east.MinUp, east.MaxUp), Is.EqualTo((39.8, 40.2)).Within(0.26));
        var overVoid = (await Bake(RegionId, here, StructureBake.AllNeighbours & ~StructureBake.NeighbourBit(1, 0))).Bounds();
        Assert.That((overVoid.Reach.MinX, overVoid.Reach.MaxX), Is.EqualTo((252.0, 260.0)).Within(0.26), "whole over the void, and the tile's box with it");
    }

    [Test]
    public async Task ACreaturesShadowFallsWhereItsPoseIsNotWhereItsPrimIs() {
        await using var scene = new Scene();
        // The sun 45 degrees up in the west and the creature 10 m above the ground, from 1 m west of its root to 7 m east: its shadow ends at 145 m.
        // (Its prim's box would end it at 139. A height field's shadow begins at the caster's own foot, ADR 0035.)
        var frame = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(45, 180) });
        async Task<SKColor[]> Lit(params Prim[] prims) {
            using var bitmap = new DirectBitmap(256, 256);
            await scene.Renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, bitmap, environment: frame);
            Fixtures.Review($"animesh-shadow-{prims.Length}.png", bitmap.Bitmap);
            return bitmap.Bitmap.Pixels;
        }
        var bare = await Lit();
        var changed = await Lit(Row(scene.Creature, new Vector3(128, 128, 30), new Vector3(1.5f, 1.5f, 1.5f)));
        var dark = Enumerable.Range(0, bare.Length).Where(i => changed[i] != bare[i] && changed[i].Red < bare[i].Red && changed[i].Green < bare[i].Green)
            .Select(i => (X: i % 256, Y: 255 - i / 256)).ToArray();
        Assert.That(dark, Is.Not.Empty, "a shadow");
        Assert.That(dark.Max(p => p.X), Is.EqualTo(144).Within(1), "as long as the creature, not as its 1.5 m prim");
        Assert.That((dark.Min(p => p.Y), dark.Max(p => p.Y)), Is.EqualTo((127, 128)).Within(1));
    }

    // ---- The triangle limit -----------------------------------------------------------------------------------------------------

    [Test]
    public async Task AnAnimatedObjectPastTheOrdinaryMeshesBudgetIsDrawnInStandardDetail() {
        // 1,000 slabs in a row, 12,000 triangles, more than the showcase's dancer: an ordinary mesh of them is omitted, as before.
        var slabs = Enumerable.Range(0, 1000).Select(i => new RigBox(new(-10 + i * 0.02f, -1, 0.8f + i % 7 * 0.01f), new(-9.98f + i * 0.02f, 1, 1.3f + i % 5 * 0.013f), (0, 1))).ToArray();
        await using var scene = new Scene();
        var big = scene.Assets.Add(Rigged(["mPelvis"], [PelvisBind], slabs), MeshAssetType).Id;
        Assert.That(Drawn(await scene.Tile(Row(big, Middle, Box))), Is.EqualTo((118, 127, 138, 129)));
        Assert.That(scene.Renderer.LastAssetShare.Triangles, Is.LessThan(OBBRenderer.DefaultAssetTriangleShare / 10), "what it takes of the tile's share");
        Assert.That(Drawn(await scene.Tile(Row(big, Middle, Box, mark: null))), Is.Null);
        await using var unlimited = new Scene(unlimited: true);
        unlimited.Assets.Map[big] = scene.Assets.Map[big];
        Assert.That(Drawn(await unlimited.Tile(Row(big, Middle, Box))), Is.EqualTo((118, 127, 138, 129)));
        // The tile's share still holds: with less left than the creature needs, it is left out and counted.
        scene.Renderer.AssetTriangleShare = 10;
        Assert.That(Drawn(await scene.Tile(Row(big, Middle, Box))), Is.Null);
        Assert.That(scene.Renderer.LastAssetShare.Omitted, Is.EqualTo(1));
    }

    // ---- What posing costs ------------------------------------------------------------------------------------------------------

    /// <summary>The largest mesh under as many asset ids as asked for: distinct assets to the renderer.</summary>
    private static Guid[] Largest(Scene scene, int count) {
        var data = LargestAsset();
        return [.. Enumerable.Range(0, count).Select(_ => scene.Assets.Add(data, MeshAssetType).Id)];
    }

    /// <summary>The bytes this thread takes to pose the prims; what they need is in memory, so nothing leaves the thread.</summary>
    private static long Allocated(Scene scene, params Prim[] prims) {
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.That(scene.Renderer.PoseAnimeshAsync(prims, CancellationToken.None).IsCompletedSuccessfully, Is.True);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Test]
    public async Task ACreatureFarFromTheRegionIsPosedWithoutPlacingAVertex() {
        await using var scene = new Scene();
        var mesh = Largest(scene, 1)[0];
        await scene.Renderer.PoseAnimeshAsync([Row(mesh, Middle, Box)], CancellationToken.None);
        const long vertices = 87360 * 12;
        Assert.That(Allocated(scene, Row(mesh, Middle, Box)), Is.GreaterThan(vertices), "within the region its vertices are placed, once");
        Assert.That(Allocated(scene, Row(mesh, Middle, Box)), Is.LessThan(2 * vertices));
        // A neighbour's, 100 m past the edge: neither its place nor its size can bring it here.
        var far = Enumerable.Range(0, 40).Select(i => Row(mesh, new Vector3(356, 3 + i * 6, 40), Box, region: EastId)).ToArray();
        Assert.That(Allocated(scene, far), Is.LessThan(3 * vertices), "40 creatures in less than three take");
        Assert.That(StructureBake.Inputs(far, 1000), Is.Empty);
        Assert.That(Drawn(await scene.Tile(far)), Is.Null);
    }

    [Test]
    public async Task ACreatureLeftOutOfTheTileForItsPlaceIsStillWholeOverTheVoid() {
        await using var scene = new Scene();
        // The region's own, rooted 20 m past its edge: no picture of the square shows it, but a bake with a void there draws it whole.
        var prim = Row(scene.Creature, new Vector3(276, 128, 40), Box);
        Assert.That(Drawn(await scene.Tile(prim)), Is.Null);
        var baker = new RegionStructureBaker(scene.Renderer, null, TimeSpan.FromMinutes(5));
        async Task<StructureMesh> Bake(int neighbours) => (await baker.BakeAsync(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20), [prim], _ => false, CancellationToken.None, neighbours)).Mesh;
        Assert.That(await Bake(StructureBake.AllNeighbours), Is.Null);
        var bounds = (await Bake(StructureBake.AllNeighbours & ~StructureBake.NeighbourBit(1, 0))).Bounds();
        Assert.That((bounds.Reach.MinX, bounds.Reach.MaxX), Is.EqualTo((275.0, 283.0)).Within(0.26));
    }

    [Test]
    public async Task PastTheRegionsShareOfPosedVerticesTheRestIsLeftOutTheSameWayEachTimeWithOneWarning() {
        await using var scene = new Scene();
        // Room for three creatures of 16 vertices. The neighbour's reach over the edge and come first in the read, with the least ids; the region's own two stay all the same.
        scene.Renderer.PosedVertices = 3 * 16 + 15;
        Guid Id(int i) => Guid.Parse($"{i:x8}-0000-0000-0000-000000000000");
        Prim Over(int i) => Row(scene.Creature, new Vector3(-3, 20 * i + 0.25f, 40), Box, linkset: Id(i), region: EastId);
        Prim[] Read() => [Over(4), Over(2), Over(3), Row(scene.Creature, Middle, Box, linkset: Id(9)), Row(scene.Creature, new Vector3(128, 200, 40), Box, linkset: Id(8))];
        foreach (var order in new Func<Prim[], IEnumerable<Prim>>[] { prims => prims, prims => prims.Reverse() }) {
            var tile = await scene.Tile([.. order(Read())]);
            bool Shows(int x, int y) => tile[(255 - y) * 256 + x] == SKColors.Lime;
            Assert.That((Shows(128, 128), Shows(128, 200), Shows(2, 40), Shows(2, 60), Shows(2, 80)), Is.EqualTo((true, true, true, false, false)));
        }
        Assert.That(scene.Warnings.Single(), Does.Contain("2 rigged mesh(es)").And.Contain(Id(3).ToString()));
        // An ordinary region is far under the standard share, which holds any one linkset and Halcyon's most running objects at its most vertices.
        Assert.That(OBBRenderer.DefaultPosedVertices, Is.GreaterThanOrEqualTo(Math.Max(255L * MeshLimits.Default.MaxPosedVertices, 100 * 300_000)));
        // Without detail limits there is no share.
        await using var unlimited = new Scene(unlimited: true);
        unlimited.Assets.Map[scene.Creature] = scene.Assets.Map[scene.Creature];
        unlimited.Renderer.PosedVertices = 1;
        Assert.That(Drawn(await unlimited.Tile(Row(scene.Creature, Middle, Box))), Is.EqualTo(Rest));
        Assert.That(unlimited.Warnings, Is.Empty);
    }

    [Test]
    public async Task LargeMeshesSharedByManyLinksetsAreReadOnceOrTwiceNotOnceALinkset() {
        await using var scene = new Scene();
        async Task<int> Reads(Guid[] meshes, int linksets) {
            int before = scene.Assets.Reads;
            await scene.Renderer.PoseAnimeshAsync(Enumerable.Range(0, linksets).Select(i => Row(meshes[i % meshes.Length], Middle, Box, linkset: Guid.Parse($"{i:x8}-0000-0000-0000-000000000000"))).ToArray(),
                CancellationToken.None);
            return scene.Assets.Reads - before;
        }
        Assert.That(await Reads(Largest(scene, 12), 48), Is.EqualTo(12), "all twelve remembered");
        Assert.That(await Reads(Largest(scene, 20), 80), Is.LessThanOrEqualTo(40), "more than are remembered: once for the skins, once for the vertices");
    }

    [Test]
    public async Task RiggedMeshesAreRememberedByTheirTrianglesAndDamagedOnesNotAtAll() {
        await using var scene = new Scene();
        await scene.Tile(Row(scene.Creature, Middle, Box));
        int reads = scene.Assets.Reads;
        await scene.Tile(Row(scene.Creature, Middle, Box));
        Assert.That(scene.Assets.Reads, Is.EqualTo(reads), "from memory");
        Assert.That(scene.Cache.RigsCached, Is.EqualTo((1, 24L)));
        // A row of 131,040 triangles eight times over is more than the bound.
        var many = Enumerable.Range(0, 10).Select(k => scene.Assets.Add(Rigged(["mPelvis"], [PelvisBind], [.. Enumerable.Range(0, 5400).Select(i => new RigBox(new(i, 0, 0), new(i + 1, 1 + k, 1), (0, 1)))]), MeshAssetType).Id).ToArray();
        foreach (var id in many.Concat(many)) await scene.Cache.GetRiggedMeshAsync(id);
        Assert.That(scene.Cache.RigsCached.Triangles, Is.LessThanOrEqualTo(TextureCache.RigCacheTriangles));
        var damaged = scene.Assets.Add(Rigged(CreatureJoints, CreatureBinds, Creature, edit: s => With(s, "bind_shape_matrix", null)), MeshAssetType).Id;
        reads = scene.Assets.Reads;
        await scene.Cache.GetRiggedMeshAsync(damaged); await scene.Cache.GetRiggedMeshAsync(damaged);
        Assert.That(scene.Assets.Reads, Is.EqualTo(reads + 2));
    }

    [Test]
    public async Task AReadNobodyWaitsForIsNeverStoredAndAFailedOneFailsTheTile() {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stored = new List<Guid>();
        var asset = new Chattel.Stratus.StratusAsset { Id = Guid.NewGuid(), Type = MeshAssetType, Data = CreatureAsset() };
        await using (var cache = new TextureCache(async (_, _) => { await gate.Task; return asset; }, persist: a => { lock (stored) stored.Add(a.Id); })) {
            using var source = new CancellationTokenSource();
            var read = cache.GetRiggedMeshAsync(asset.Id, source.Token);
            source.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() => read);
            gate.SetResult(true);
            Assert.That(stored, Is.Empty);
            Assert.That((await cache.GetRiggedMeshAsync(asset.Id)).Status, Is.EqualTo(RigStatus.Rigged));
            Assert.That(stored, Is.EqualTo(new[] { asset.Id }));
        }
        await using var down = new TextureCache((_, _) => throw new IOException("whip down"));
        using var bitmap = new DirectBitmap(256, 256);
        await Assert.ThrowsAsync<IOException>(() => new OBBRenderer(Fixtures.Config("."), down).RenderAsync(Fixtures.Terrain(), Vector2.Zero, [Row(Guid.NewGuid(), Middle, Box)], bitmap));
    }

    [Test]
    public async Task WithoutItsSkeletonFileAnInstallationOmitsAnimatedObjectsAndSaysSo() {
        await using var scene = new Scene();
        scene.Renderer.Skeleton = () => throw new FileNotFoundException();
        Assert.That(Drawn(await scene.Tile(Row(scene.Creature, Middle, Box), Row(scene.Creature, new Vector3(50, 50, 40), Box))), Is.Null);
        Assert.That(scene.Warnings.Single(), Does.Contain("avatar_skeleton.xml"));
    }

    // ---- The 3D bake's key and reuse --------------------------------------------------------------------------------------------

    private sealed class Reuse : IAsyncDisposable {
        internal readonly Scene Scene = new();
        internal readonly DirectoryInfo Folder = Directory.CreateTempSubdirectory("anax-animesh-");
        internal readonly ProcessedRegionStore Store;
        internal readonly RegionStructureBaker Baker;
        internal readonly RegionTilesetOutput Output;
        internal static readonly Terrain Terrain = Fixtures.Terrain((_, _) => 20);
        internal Reuse() {
            Store = ProcessedRegionStore.TryOpen(Path.Combine(Folder.FullName, "store"), _ => { });
            Baker = new RegionStructureBaker(Scene.Renderer, Store, TimeSpan.FromMinutes(5));
            Output = new RegionTilesetOutput(Path.Combine(Folder.FullName, "maps"), 1, 16);
        }
        /// <summary>Bakes or reuses one region and stages it; the published structure's bytes.</summary>
        internal async Task<(bool Reused, byte[] Bytes)> Run(Guid region, int x, params Prim[] prims) {
            var structure = await Baker.BakeAsync(region, x, 0, Terrain, prims, Output.IsPublishedStructure, CancellationToken.None);
            using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
            Output.StageRegion(x, 0, Terrain, drape, structure, CancellationToken.None);
            string name = Store.LoadStructureRecord(region)?.Name;
            return (structure.Reused, name == null ? null : File.ReadAllBytes(Directory.GetFiles(Folder.FullName, name, SearchOption.AllDirectories).Single()));
        }
        public async ValueTask DisposeAsync() { await Scene.DisposeAsync(); Store.Dispose(); Folder.Delete(true); }
    }

    [Test]
    public async Task WithoutDetailLimitsPosingHasNoDeadlineButItsReadsDoAndItCanBeCancelled() {
        await using var scene = new Scene(unlimited: true);
        var deadline = TimeSpan.FromSeconds(1);
        Task<RegionStructure> Bake(Prim prim, CancellationToken token = default) =>
            new RegionStructureBaker(scene.Renderer, null, deadline).BakeAsync(RegionId, 0, 0, Reuse.Terrain, [prim], _ => false, token);
        await scene.Cache.GetRiggedMeshAsync(scene.Creature);
        // Work between the reads that takes longer than the deadline.
        scene.Renderer.Skeleton = () => { Thread.Sleep(deadline * 1.5); return AvatarSkeleton.Standard; };
        var late = scene.Animation(ArmTurned(90));
        Assert.That((await Bake(Row(scene.Creature, Middle, Box, animation: One(late)))).Mesh, Is.Not.Null);
        // Cancelled during that work.
        using var stop = new CancellationTokenSource();
        scene.Renderer.Skeleton = () => { stop.Cancel(); return AvatarSkeleton.Standard; };
        await Assert.CatchAsync<OperationCanceledException>(() => Bake(Row(scene.Creature, Middle, Box), stop.Token));
        // A read that does not end meets the deadline, in either mode.
        await using var stuck = new TextureCache(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });
        var renderer = new OBBRenderer(Fixtures.Config("."), stuck);
        await Assert.ThrowsAsync<TimeoutException>(() => new RegionStructureBaker(renderer, null, deadline / 4).BakeAsync(RegionId, 0, 0, Reuse.Terrain, [Row(Guid.NewGuid(), Middle, Box)], _ => false,
            CancellationToken.None));
    }

    [Test]
    public async Task ASwappedAnimationBakesItsOwnRegionAgainAndNoOther() {
        await using var reuse = new Reuse();
        Guid north = reuse.Scene.Animation(ArmTurned(90)), west = reuse.Scene.Animation(ArmTurned(180)), id = Guid.NewGuid();
        Prim Creature(Guid animation) { var prim = Row(reuse.Scene.Creature, Middle, Box, animation: One(animation)); Fixtures.Set(prim, "Id", id); Fixtures.Set(prim, "LinksetId", id); return prim; }
        // The region next door has a creature of its own; it also holds this one, as every region reads its neighbours' prims, but far from it.
        Prim[] East(Guid animation) {
            var own = Row(reuse.Scene.Creature, Middle, Box, animation: One(north), region: EastId);
            Fixtures.Set(own, "Id", RegionId); Fixtures.Set(own, "LinksetId", RegionId);
            var other = Creature(animation); Fixtures.Set(other, "GroupPosition", (Vector3?)(Middle - new Vector3(256, 0, 0)));
            return [own, other];
        }
        var first = await reuse.Run(RegionId, 0, Creature(north)); var next = await reuse.Run(EastId, 1, East(north));
        Assert.That((first.Reused, next.Reused), Is.EqualTo((false, false)));
        Assert.That(((await reuse.Run(RegionId, 0, Creature(north))).Reused, (await reuse.Run(EastId, 1, East(north))).Reused), Is.EqualTo((true, true)));
        var swapped = await reuse.Run(RegionId, 0, Creature(west));
        Assert.That(swapped.Reused, Is.False);
        Assert.That(swapped.Bytes, Is.Not.EqualTo(first.Bytes));
        Assert.That((await reuse.Run(EastId, 1, East(west))).Reused, Is.True, "only its own region");
        // The first animation again: the very same bytes, baked anew.
        var back = await reuse.Run(RegionId, 0, Creature(north));
        Assert.That((back.Reused, back.Bytes.SequenceEqual(first.Bytes)), Is.EqualTo((false, true)));
        // An animation that was missing and appears is another pose, and so another key.
        var late = Guid.NewGuid();
        await reuse.Run(RegionId, 0, Creature(late));
        Assert.That((await reuse.Run(RegionId, 0, Creature(late))).Reused, Is.True);
        reuse.Scene.Assets.Map[late] = new() { Id = late, Type = AnimationAssetType, Data = ArmTurned(180) };
        Assert.That((await reuse.Run(RegionId, 0, Creature(late))).Reused, Is.False);
    }

    [Test]
    public async Task ARegionBakedWhenRiggedMeshesWereLeftOutIsBakedAgainOnceAndNoOtherIs() {
        await using var reuse = new Reuse();
        var box = StructureBakeTests.Box(new Vector3(60, 60, 24), new Vector3(6, 6, 8));
        var plain = Row(reuse.Scene.Creature, Middle, Box, mark: null);
        var marked = Row(reuse.Scene.Creature, Middle, Box);
        var bounds = new StructureBounds(Extent.Square(256), 20, 30);
        // What an earlier build left: a structure with a hole, its key over the same rows without a pose, and the mesh among the reads that gave nothing.
        string Old(params Prim[] prims) {
            string key = RegionStructureBaker.StructuresKey(RegionId, 0, 0, Reuse.Terrain, prims);
            var published = Directory.GetFiles(reuse.Folder.FullName, "1-0-0-structure-*.glb", SearchOption.AllDirectories);
            reuse.Store.CommitStructureRecord(RegionId, key, Path.GetFileName(published[0]), [new AssetMiss(AssetMissKind.Mesh, reuse.Scene.Creature, MeshSimplifier.BakeDetail)], bounds: bounds);
            return key;
        }
        await reuse.Run(RegionId, 0, box);
        string before = Old(box, plain);
        Assert.That(before, Is.EqualTo(RegionStructureBaker.StructuresKey(RegionId, 0, 0, Reuse.Terrain, [box, plain])));
        Assert.That((await reuse.Run(RegionId, 0, box, plain)).Reused, Is.False, "an unmarked rigged mesh: the missed read now gives a mesh");
        Assert.That(reuse.Store.LoadStructureRecord(RegionId), Has.Property("Key").EqualTo(before).And.Property("Misses").Empty, "its key is as it was");
        Assert.That((await reuse.Run(RegionId, 0, box, plain)).Reused, Is.True);
        string unposed = Old(box, marked);
        Assert.That((await reuse.Run(RegionId, 0, box, marked)).Reused, Is.False, "an animated object: its pose is in the key");
        Assert.That(reuse.Store.LoadStructureRecord(RegionId).Key, Is.Not.EqualTo(unposed));
        Assert.That((await reuse.Run(RegionId, 0, box, Row(reuse.Scene.Creature, Middle, Box))).Reused, Is.False, "another prim id");
    }

    [Test]
    public async Task TheSameRowsGiveTheSameTileAndTheSameStructure() {
        async Task<(SKColor[] Tile, byte[] Structure)> Make() {
            await using var reuse = new Reuse();
            var animation = reuse.Scene.Animation(Animation(3, true, 0.7f, [new RigTrack("mTorso", [(0, About('z', 11)), (1.1f, About('y', 77)), (3, About('x', 50))], [(0, new(1, 2, 3)), (3, new(0, 1, 0))])]));
            Prim Prim() { var prim = Row(reuse.Scene.Creature, Middle, Box, animation: One(animation), rotation: About('x', 33)); Fixtures.Set(prim, "Id", EastId); Fixtures.Set(prim, "LinksetId", EastId); return prim; }
            return (await reuse.Scene.Tile(Prim()), (await reuse.Run(RegionId, 0, Prim())).Bytes);
        }
        var one = await Make(); var two = await Make();
        Assert.That(one.Tile.SequenceEqual(two.Tile), Is.True);
        Assert.That(one.Structure.SequenceEqual(two.Structure), Is.True);
        Assert.That(one.Tile.Any(c => c == SKColors.Lime), Is.True);
    }

    [Test]
    public async Task NothingOfARigOrItsAnimationIsInWhatIsPublishedOrStored() {
        await using var reuse = new Reuse();
        var animation = reuse.Scene.Animation(ArmTurned(90));
        var prim = Row(reuse.Scene.Creature, Middle, Box, animation: One(animation));
        await reuse.Run(RegionId, 0, prim);
        using (var scope = reuse.Scene.Cache.BeginRegion(reuse.Store, RegionId)) {
            await reuse.Scene.Tile(Row(reuse.Scene.Creature, Middle, Box, animation: One(animation)));
            Assert.That(scope.BuildEntries(CancellationToken.None).Keys.Select(k => k.Kind), Has.None.EqualTo(ProcessedKinds.MeshGroup), "a rigged mesh is not stored with its region");
            scope.Commit();
        }
        // Names, words and ids, as text in any case and as bytes in both orders.
        var secrets = new List<byte[]>();
        foreach (string word in new[] { "mPelvis", "mTorso", "joint", "skin", "weight", "anim", "rig", "pose" }) secrets.Add(Encoding.ASCII.GetBytes(word.ToLowerInvariant()));
        var ids = new List<byte[]>();
        foreach (var id in new[] { reuse.Scene.Creature, animation, prim.Id }) { ids.Add(id.ToByteArray()); ids.Add(id.ToByteArray(bigEndian: true)); ids.Add(Encoding.ASCII.GetBytes(id.ToString("D"))); ids.Add(Encoding.ASCII.GetBytes(id.ToString("N"))); }
        static byte[] Lower(byte[] bytes) => Array.ConvertAll(bytes, b => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b);
        int files = 0;
        foreach (string file in Directory.GetFiles(Path.Combine(reuse.Folder.FullName, "maps"), "*", SearchOption.AllDirectories)) {
            ++files;
            var bytes = File.ReadAllBytes(file);
            foreach (var id in ids) Assert.That(bytes.AsSpan().IndexOf(id), Is.EqualTo(-1), file);
            // Only a file's JSON holds words; the rest of a content is compressed pictures and numbers.
            int json = file.EndsWith(".glb") ? 20 + BitConverter.ToInt32(bytes, 12) : bytes.Length;
            foreach (var word in secrets) Assert.That(Lower(bytes[..json]).AsSpan().IndexOf(word), Is.EqualTo(-1), $"{file}: {Encoding.ASCII.GetString(word)}");
        }
        Assert.That(files, Is.GreaterThanOrEqualTo(2));
        // The private reuse record names assets only as reads that gave nothing, and there were none.
        Assert.That(reuse.Store.LoadStructureRecord(RegionId).Misses, Is.Empty);
    }

    // ---- Live sprites -----------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ALiveSpriteOfAnAnimatedObjectIsItsRestPose() {
        await using var scene = new Scene();
        SpriteSnapshot Snapshot(uint? mark, float scale = 1.5f) => new([
            new SpritePart(1, [0, 0, 0], [0, 0, 0, 1], [scale, scale, scale], PrimShape.Box, StructureBakeTests.Solid(Green).GetBytes(), ExtraParams(scene.Creature, 0, mark)),
        ]);
        Task<SpriteImage> Sprite(SpriteSnapshot snapshot) => scene.Renderer.RenderSpriteAsync(snapshot.ToPrims(), 256, null, CancellationToken.None);
        var posed = await Sprite(Snapshot(1));
        Assert.That((posed.WidthM, posed.HeightM), Is.EqualTo((8.0, 2.0)).Within(0.01));
        Assert.That(posed.PivotX, Is.EqualTo(1 / 8.0).Within(0.01), "turned about the root prim, a metre from the body's back");
        var plain = await Sprite(Snapshot(null, 4));
        Assert.That(plain.WidthM, Is.EqualTo(4).Within(0.01), "unmarked: an ordinary mesh in its prim's box");
        Assert.That(scene.Warnings, Is.Empty);
        // A vertex that no triangle names, thrown far down, moves neither the foot its ground shadow is measured from nor anything else.
        var stray = scene.Assets.Add(WithStrayVertex(Creature, 1e19), MeshAssetType).Id;
        Task<SpriteImage> Lit(Guid mesh) => scene.Renderer.RenderSpriteAsync(new SpriteSnapshot([new SpritePart(1, [0, 0, 0], [0, 0, 0, 1], [2, 2, 2], PrimShape.Box,
            StructureBakeTests.Solid(Green).GetBytes(), ExtraParams(mesh, 0, 1))]).ToPrims(), 256, TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(45, 180) }), CancellationToken.None);
        var (clean, odd) = (await Lit(scene.Creature), await Lit(stray));
        Assert.That(odd.Png.SequenceEqual(clean.Png), Is.True, "the ground shadow's heights are in the picture's file");
        // The sprite's own budgets hold for a posed mesh too.
        var slabs = Enumerable.Range(0, 1000).Select(i => new RigBox(new(-10 + i * 0.02f, -1, 0.8f), new(-9.98f + i * 0.02f, 1, 1.3f), (0, 1))).ToArray();
        var big = scene.Assets.Add(Rigged(["mPelvis"], [PelvisBind], slabs), MeshAssetType).Id;
        var heavy = new SpriteSnapshot([new SpritePart(1, [0, 0, 0], [0, 0, 0, 1], [2, 2, 2], PrimShape.Box, StructureBakeTests.Solid(Green).GetBytes(), ExtraParams(big, 0, 1))]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Sprite(heavy));
    }
}

/// <summary>The memory posing takes (ADR 0092), measured in the whole process and so alone.</summary>
[TestFixture, Category("Rendering"), NonParallelizable]
public class AnimeshMemoryTests {
    [Test]
    public async Task ALinksetOfManyLargeMeshesDoesNotHoldThemAllAtOnce() {
        var assets = new SculptRenderTests.Assets();
        long start = 0, peak = 0;
        await using var cache = new TextureCache((id, ct) => { peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true)); return assets.Read(id, ct); });
        var renderer = new OBBRenderer(Fixtures.Config("."), cache) { AnimeshWarning = _ => { } };
        var data = LargestAsset();
        var root = Guid.NewGuid();
        var prims = Enumerable.Range(0, 48).Select(_ => AnimeshRenderTests.Row(assets.Add(data, MeshAssetType).Id, new Vector3(128, 128, 40), new Vector3(20, 4, 4), linkset: root)).ToArray();
        start = GC.GetTotalMemory(forceFullCollection: true);
        await renderer.PoseAnimeshAsync(prims, CancellationToken.None);
        Assert.That(prims.Select(p => ((AnimeshPose)p.Pose).Omitted), Has.All.False);
        // One such mesh is 6.6 MB; the cache remembers sixteen.
        Assert.That((peak - start) / 1e6, Is.LessThan(180), "megabytes, where all 48 are 318");
    }
}
