using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0093 as amended 2026-12-22: a region that <c>auto</c> coarsens to 4 or 8 m voxels keeps what stands near its shared edges, meets a neighbour with the same voxels, and is
/// baked again once where an earlier build made it; everything else keeps its output and its reuse key. A lowered line on the grid's arrays stands for a heavy region.
/// </summary>
[TestFixture, Category("Rendering")]
public class AutoMarginTests {
    private static readonly Guid RegionId = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f"), EastId = Guid.Parse("0c9d8e7f-6a5b-4c3d-8e2f-1a0b9c8d7e6f");
    private const int East = 1, West = 2, North = 4, South = 8;

    private static Prim Of(Prim prim, Guid region) { Fixtures.Set(prim, "RegionId", (Guid?)region); return prim; }
    private static Prim Box(double x, double y, double z, float width, float depth, float height, Guid? region = null) =>
        Of(StructureBakeTests.Box(new Vector3((float)x, (float)y, (float)z), new Vector3(width, depth, height)), region ?? RegionId);

    private static Prim Middle() => Box(128, 128, 30, 20, 20, 20);
    /// <summary>Lines that the grid of any region here passes at every voxel under <paramref name="voxel"/>, and not at it.</summary>
    private static StructureLimits Coarsening(double voxel) =>
        StructureLimits.Production with { GridBytes = voxel switch { 0.5 => 10_000_000, 1 => 3_000_000, 2 => 800_000, 4 => 330_000, 8 => 140_000, _ => throw new ArgumentOutOfRangeException(nameof(voxel)) } };

    private static OBBRenderer Renderer(TextureCache cache, string cell = "auto") {
        var config = Fixtures.Config(".");
        config.MapTileInfo.DetailCellSize = cell;
        return new OBBRenderer(config, cache);
    }
    private static Task<RegionStructure> Bake(RegionStructureBaker baker, IReadOnlyList<Prim> prims, int neighbours = StructureBake.AllNeighbours, Guid? region = null, int x = 0,
            Func<string, bool> published = null) =>
        baker.BakeAsync(region ?? RegionId, x, 0, Fixtures.Terrain((_, _) => 20), prims, published ?? (_ => false), CancellationToken.None, neighbours);

    [Test]
    public async Task WhatStandsNearAnyEdgeOrCornerIsKept([Values(4d, 8d)] double voxel, [Values(0, East, North, East | North, East | West | North | South)] int shared) {
        // The band that two neighbours bake alike is four voxels wide, 16 and 32 m, and its solid came from a strip of 8 m: past it, inside an east or north edge, nothing stood.
        int neighbours = StructureBake.NeighbourMask((dx, dy) => (dx == 0 || (shared & (dx > 0 ? East : West)) != 0) && (dy == 0 || (shared & (dy > 0 ? North : South)) != 0));
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var auto = new RegionStructureBaker(Renderer(cache), null, TimeSpan.FromMinutes(5), Coarsening(voxel));
        var size = new RegionStructureBaker(Renderer(cache, voxel == 4 ? "4" : "8"), null, TimeSpan.FromMinutes(5));
        foreach (double inside in voxel == 4 ? new[] { 10d, 14 } : new[] { 12d, 20, 28 }) {
            double far = 256 - inside;
            Prim[] walls = [Box(far, 128, 32, 3, 40, 24), Box(inside, 128, 32, 3, 40, 24), Box(128, far, 32, 40, 3, 24), Box(128, inside, 32, 40, 3, 24),
                Box(far, far, 32, 5, 5, 24), Box(far, inside, 32, 5, 5, 24), Box(inside, far, 32, 5, 5, 24), Box(inside, inside, 32, 5, 5, 24)];
            var mesh = (await Bake(auto, [Middle(), .. walls], neighbours)).Mesh;
            Assert.That(mesh.Error, Is.EqualTo(3 * voxel), "coarsened to exactly this voxel");
            foreach (var wall in walls) {
                var at = wall.GroupPosition.Value; var half = wall.Scale / 2;
                var own = Enumerable.Range(0, mesh.VertexCount).Select(v => (X: mesh.Positions[3 * v], Y: mesh.Positions[3 * v + 1], Z: mesh.Positions[3 * v + 2]))
                    .Where(p => Math.Abs(p.X - at.X) <= half.X + voxel && Math.Abs(p.Y - at.Y) <= half.Y + voxel).ToList();
                Assert.That(own, Is.Not.Empty, $"the wall at {at.X}, {at.Y}");
                Assert.That(own.Max(p => p.Z), Is.EqualTo(44).Within(voxel + 0.01), $"the top of the wall at {at.X}, {at.Y}");
                Assert.That((own.Max(p => p.X) - own.Min(p => p.X), own.Max(p => p.Y) - own.Min(p => p.Y)),
                    Is.EqualTo((2d * half.X, 2d * half.Y)).Using<(double X, double Y)>((a, b) => Math.Abs(a.X - b.X) <= 2 * voxel && Math.Abs(a.Y - b.Y) <= 2 * voxel), $"the extent at {at.X}, {at.Y}");
            }
            // Nothing in it depends on the setting but the voxel, so it is the bake of that size.
            Assert.That(Glb.WriteStructure(mesh), Is.EqualTo(Glb.WriteStructure((await Bake(size, [Middle(), .. walls], neighbours)).Mesh)));
        }
    }

    [Test]
    public async Task TwoRegionsCoarsenedToTheSameVoxelMeetAtTheirEdge([Values(0.5, 1, 2, 4, 8)] double voxel) {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        // Over the edge and 10 to 60 m from it on either side, each region's own.
        Prim[] Prims(float offset) => [
            Of(StructureBakeTests.Box(new Vector3(256 + offset, 60, 30), new Vector3(60, 5.3f, 30), null, Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f)), RegionId),
            Of(StructureBakeTests.Box(new Vector3(250 + offset, 200, 40), new Vector3(50, 40, 6), null, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f)), EastId),
            Box(275 + offset, 90, 26, 3, 30, 14, EastId), Box(300 + offset, 40, 26, 20, 20, 14, EastId), Box(238 + offset, 90, 26, 3, 30, 14), Box(205 + offset, 40, 26, 20, 20, 14)];
        var baker = new RegionStructureBaker(Renderer(cache), null, TimeSpan.FromMinutes(5), Coarsening(voxel));
        var west = (await Bake(baker, Prims(0))).Mesh; var east = (await Bake(baker, Prims(-256), region: EastId, x: 1)).Mesh;
        Assert.That((west.Error, east.Error), Is.EqualTo((3 * voxel, 3 * voxel)));
        var rim = StructureTextureTests.OpenRim(west, 256);
        Assert.That(rim, Is.Not.Empty);
        Assert.That(StructureTextureTests.OpenRim(east, 0), Is.EqualTo(rim), "bit for bit");
    }

    [Test]
    public async Task ANeighboursPrimsInTheWiderMarginNeverTakeTheRegionsPlaceUnderALine() {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        // Lower than the region's own, so first in the query's order, and 20 m past the edge, which only a bake at 4 m or more reads.
        Prim[] prims = [.. Enumerable.Range(0, 5).Select(i => Box(277, 40 + 30 * i, 22, 2, 2, 4, EastId)), Middle(), Box(100, 60, 30, 6, 6, 20)];
        var baker = new RegionStructureBaker(Renderer(cache), null, TimeSpan.FromMinutes(5), Coarsening(4) with { EmittedTriangles = 2 * 12 });
        var mesh = (await Bake(baker, prims)).Mesh;
        Assert.That(mesh.Error, Is.EqualTo(12));
        Assert.That(Enumerable.Range(0, mesh.VertexCount).Any(v => mesh.Positions[3 * v] is > 90 and < 110 && mesh.Positions[3 * v + 1] is > 50 and < 70), Is.True);
    }

    [Test]
    public async Task ACoarsenedBakesRecordHasAKeyOfItsOwnAndAnEarlierOneIsBakedAgainOnce() {
        var folder = Directory.CreateTempSubdirectory("anax-auto-margin-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, message => { if (!message.Contains("Could not find file")) Assert.Fail(message); });
            await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
            var published = new HashSet<string>();
            async Task<bool> Run(double voxel, IReadOnlyList<Prim> prims) {
                var limits = voxel == 0.25 ? StructureLimits.Production : Coarsening(voxel);
                var structure = await Bake(new RegionStructureBaker(Renderer(cache), store, TimeSpan.FromMinutes(5), limits), prims, published: published.Contains);
                if (structure.Reused) return false;
                string name = structure.Mesh == null ? null : Tileset.StructureNameFor(new NodeKey(1, 0, 0), Glb.WriteStructure(structure.Mesh));
                if (name != null) published.Add(name);
                structure.Record(null, name, CancellationToken.None);
                return true;
            }
            string OrdinaryKey(IEnumerable<Prim> prims) => RegionStructureBaker.StructuresKey(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20), prims);
            // The record an earlier build wrote for the same inputs: the ordinary key, whatever the bake came to.
            void Earlier(IEnumerable<Prim> prims) {
                var now = store.LoadStructureRecord(RegionId);
                store.CommitStructureRecord(RegionId, OrdinaryKey(prims), now.Name, now.Misses, bounds: now.Bounds, structureError: now.Error);
            }
            var far = Box(283, 128, 24, 2, 2, 4, EastId); // read by a bake at 4 or 8 m alone
            foreach (double voxel in new[] { 0.25, 0.5, 1, 2, 4, 8 }) {
                // Every coarsened bake reads farther than the ordinary key says: from 0.5 m for what lies on the ground (ADR 0097), from 4 m for the whole band along an edge.
                bool wide = voxel > 0.25, reads = voxel >= 4;
                File.Delete(Path.Combine(folder.FullName, $"{RegionId:D}.structure3d")); // the lines, lowered here, are no part of a key
                Assert.That(await Run(voxel, [Middle()]), Is.True);
                Assert.That(store.LoadStructureRecord(RegionId).Key == OrdinaryKey([Middle()]), Is.EqualTo(!wide), $"{voxel} m");
                Assert.That(await Run(voxel, [Middle()]), Is.False, "unchanged");
                Earlier([Middle()]);
                Assert.That((await Run(voxel, [Middle()]), await Run(voxel, [Middle()])), Is.EqualTo((wide, false)), $"{voxel} m: an earlier build's, and then this one's");
                Assert.That((await Run(voxel, [Middle(), far]), await Run(voxel, [Middle(), far])), Is.EqualTo((reads, false)), $"{voxel} m: a neighbour's prim 20 m from the edge");
                Assert.That(await Run(voxel, [Middle()]), Is.EqualTo(reads));
            }
            // A record without a structure cannot say how coarse its bake was, so an earlier build's is made again once, and says so from then on.
            var buried = Of(ShapeRenderTests.Prim(PrimShape.Box with { ProfileCurve = 0 }, new Vector3(100, 100, 10), new Vector3(20, 20, 4), entry: StructureBakeTests.Solid(new Color4(1f, 0f, 0f, 1f))), RegionId);
            foreach (var prims in new Prim[][] { [Box(100, 100, 10, 4, 4, 4)], [buried] }) { // of which a size would draw the second, and not the first, otherwise
                Assert.That(await Run(0.25, prims), Is.True);
                Assert.That(store.LoadStructureRecord(RegionId).Name, Is.Null);
                Earlier(prims);
                Assert.That((await Run(0.25, prims), await Run(0.25, prims)), Is.EqualTo((true, false)));
                Assert.That(store.LoadStructureRecord(RegionId).Key, Is.EqualTo(OrdinaryKey(prims)));
            }
            store.CommitStructureRecord(RegionId, OrdinaryKey([]), null);
            Assert.That(await Run(0.25, []), Is.False, "nothing to bake, nothing lost");
        }
        finally { folder.Delete(true); }
    }
}
