using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0051, the ocean ring's files: ownership by the manifest, never an operator's file, stale tiles of ours removed, regions appearing, leaving
	/// and moving, the incremental scope, the flip on and off, cancellation, and the ring in the zoom pyramid and the base-tile cleanup. The ring tiles
	/// here are a solid colour from a counting renderer: what is drawn is OceanRingTests' and OceanRingRenderTests' concern.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class OceanRingOutputTests {
		private static readonly SKColor Ring = new(10, 200, 30);
		private static readonly SKColor Land = new(200, 120, 40);
		private DirectoryInfo _folder;
		private Anaximander.Configuration.AppConfiguration _config;
		private TileImageWriter _writer;
		private readonly List<(int X, int Y)> _drawn = new();
		private Func<(int X, int Y), CancellationToken, Task> _beforeDraw;

		[SetUp] public void Create() {
			_folder = Directory.CreateTempSubdirectory("anax-ocean-ring-");
			_config = Fixtures.Config(_folder.FullName, 8, maxZoom: 3);
			_writer = new TileImageWriter(_config);
			_drawn.Clear();
			_beforeDraw = null;
		}
		[TearDown] public void Delete() => _folder?.Delete(true);

		private OceanRingOutput Output() => new(_writer, async (tile, near, ct) => {
			if (_beforeDraw != null) await _beforeDraw(tile, ct);
			lock (_drawn) _drawn.Add(tile);
			var bitmap = new DirectBitmap(8, 8);
			bitmap.Bitmap.Erase(Ring);
			return bitmap;
		});

		private string Tile(int x, int y, int z = 1) => Path.Combine(_folder.FullName, _writer.TileFileName(x, y, z));
		private static HashSet<(int X, int Y)> Set(params (int, int)[] p) => p.ToHashSet();
		private string[] Temporaries() => Directory.GetFiles(_folder.FullName, ".anax-*.tmp");
		private void Region(int x, int y) { using var b = new SKBitmap(8, 8); b.Erase(Land); _writer.WriteTile(x, y, 1, Guid.NewGuid(), b); }

		private static RDBMap Authoritative(params (int X, int Y, Guid Id)[] regions) {
			var map = Fixtures.Map(regions);
			typeof(RDBMap).GetField("_cleanupAllowed", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(map, true);
			return map;
		}

		[Test]
		public async Task TheWholeRingIsWrittenAndOwnedWithoutLookups() {
			var output = Output();
			var result = await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			Assert.That(result.Ring, Has.Count.EqualTo(8));
			Assert.That(result.Live, Is.EquivalentTo(result.Ring));
			Assert.That(result.Changed, Is.EquivalentTo(result.Ring));
			foreach (var (x, y) in result.Ring) Assert.That(File.Exists(Tile(x, y)), Is.True);
			Assert.That(output.Owned.Values, Is.EquivalentTo(result.Ring));
			Assert.That(File.ReadAllLines(output.ManifestPath)[0], Is.EqualTo("anaximander-ocean-ring 1"));
			Assert.That(Directory.GetFiles(Path.Combine(_folder.FullName, "by_uuid")), Is.Empty, "ring tiles have no reverse lookup");
			Assert.That(output.IsOwnedTile(11, 10), Is.True); Assert.That(output.IsOwnedTile(10, 10), Is.False);
			// A second update with nothing changed draws nothing; a fresh instance reads the same ownership from the manifest.
			_drawn.Clear();
			var again = await Output().UpdateAsync(true, Set((10, 10)), null, Array.Empty<(int, int)>(), default);
			Assert.That(_drawn, Is.Empty); Assert.That(again.Changed, Is.Empty); Assert.That(again.Live, Is.EquivalentTo(result.Ring));
		}

		[Test]
		public async Task AnOperatorFileAtARingPositionIsNeverOverwrittenOrDeleted() {
			File.WriteAllText(Tile(11, 10), "operator tile");
			Directory.CreateDirectory(Tile(9, 10));
			string target = Path.Combine(_folder.FullName, "elsewhere.txt"); File.WriteAllText(target, "target");
			File.CreateSymbolicLink(Tile(10, 11), target);
			var output = Output();
			var result = await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			Assert.That(File.ReadAllText(Tile(11, 10)), Is.EqualTo("operator tile"));
			Assert.That(Directory.Exists(Tile(9, 10)), Is.True);
			Assert.That(File.ReadAllText(target), Is.EqualTo("target")); Assert.That(new FileInfo(Tile(10, 11)).LinkTarget, Is.EqualTo(target));
			Assert.That(result.Live, Has.Count.EqualTo(5)); Assert.That(result.Ring, Has.Count.EqualTo(8));
			Assert.That(_drawn, Does.Not.Contain((11, 10)).And.Not.Contain((9, 10)).And.Not.Contain((10, 11)));
			Assert.That(output.IsOwnedTile(11, 10), Is.False);
			// Base-tile cleanup keeps every ring position, ours or not, and still removes a stray tile elsewhere.
			File.WriteAllText(Tile(30, 30), "stray");
			var map = Authoritative((10, 10, Guid.NewGuid()));
			_writer.RemoveDeadTiles(map, Array.Empty<string>(), default, result.Ring);
			Assert.That(File.ReadAllText(Tile(11, 10)), Is.EqualTo("operator tile"));
			foreach (var p in result.Live) Assert.That(File.Exists(Tile(p.X, p.Y)), Is.True);
			Assert.That(File.Exists(Tile(30, 30)), Is.False);
			// Again: still untouched (and reported once per position, not tested here).
			await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			Assert.That(File.ReadAllText(Tile(11, 10)), Is.EqualTo("operator tile"));
		}

		[Test]
		public async Task ARingTileOfOursReplacedByALinkIsNoLongerOurs() {
			var output = Output();
			await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			string target = Path.Combine(_folder.FullName, "elsewhere.txt"); File.WriteAllText(target, "target");
			File.Delete(Tile(11, 10)); File.CreateSymbolicLink(Tile(11, 10), target);
			var result = await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			Assert.That(result.Live, Does.Not.Contain((11, 10)));
			Assert.That(output.IsOwnedTile(11, 10), Is.False);
			Assert.That(new FileInfo(Tile(11, 10)).LinkTarget, Is.EqualTo(target));
			// Disabled: the link is not ours, so it stays; the rest of the ring goes.
			await output.UpdateAsync(false, Set((10, 10)), null, null, default);
			Assert.That(File.ReadAllText(target), Is.EqualTo("target")); Assert.That(new FileInfo(Tile(11, 10)).LinkTarget, Is.EqualTo(target));
			Assert.That(File.Exists(Tile(9, 9)), Is.False);
		}

		[Test]
		public async Task StaleRingTilesOfOursAreRemovedAndOnlyThose() {
			var output = Output();
			var first = await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			// The region moves far away: its old ring is stale, the operator's file next to the old ring is not ours.
			File.WriteAllText(Tile(12, 12), "operator");
			var second = await output.UpdateAsync(true, Set((20, 20)), Set((10, 10)), MapUpdateCoordinator.RingPlan(new Vector2?[] { new(10, 10) },
				new Vector2?[] { new(20, 20) }, Array.Empty<Vector2>(), new HashSet<(int X, int Y)>(), false).Evaluate, default);
			foreach (var (x, y) in first.Ring) Assert.That(File.Exists(Tile(x, y)), Is.False, $"{x},{y}");
			foreach (var (x, y) in second.Ring) Assert.That(File.Exists(Tile(x, y)), Is.True, $"{x},{y}");
			Assert.That(second.Changed, Is.EquivalentTo(first.Ring.Concat(second.Ring)));
			Assert.That(File.ReadAllText(Tile(12, 12)), Is.EqualTo("operator"));
			Assert.That(output.Owned.Values, Is.EquivalentTo(second.Ring));
		}

		[Test]
		public async Task ARegionAppearingLeavingOrMovingRedrawsOnlyTheAffectedRingTiles() {
			var output = Output();
			await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			// A region appears at ring position (11, 10): its render writes its own tile over the ring tile first.
			var pending = new HashSet<(int X, int Y)>();
			var plan = MapUpdateCoordinator.RingPlan(new Vector2?[] { new(10, 10) }, new Vector2?[] { new(10, 10), new(11, 10) }, new[] { new Vector2(11, 10) }, pending, false);
			Assert.That(plan.Evaluate, Is.EquivalentTo(Enumerable.Range(10, 3).SelectMany(x => Enumerable.Range(9, 3).Select(y => (x, y)))));
			Region(11, 10);
			byte[] regionBytes = File.ReadAllBytes(Tile(11, 10));
			_drawn.Clear();
			var appeared = await output.UpdateAsync(true, plan.Regions, plan.Former, plan.Evaluate, default);
			Assert.That(File.ReadAllBytes(Tile(11, 10)), Is.EqualTo(regionBytes), "the region's own tile is never removed as a stale ring tile");
			Assert.That(output.IsOwnedTile(11, 10), Is.False);
			// Redrawn: the ring positions within one tile of the change; not the far side of the first region.
			Assert.That(_drawn, Is.EquivalentTo(new[] { (10, 9), (11, 9), (12, 9), (10, 11), (11, 11), (12, 11), (12, 10) }));
			Assert.That(appeared.Ring, Has.Count.EqualTo(10));
			Assert.That(appeared.Live, Is.EquivalentTo(appeared.Ring));

			// It leaves again: its tile, not in the manifest, is a former region tile of ours, so the ring takes the position back; the
			// positions only it kept in the ring are removed.
			pending.Clear();
			plan = MapUpdateCoordinator.RingPlan(new Vector2?[] { new(10, 10), new(11, 10) }, new Vector2?[] { new(10, 10) }, new[] { new Vector2(11, 10) }, pending, false);
			_drawn.Clear();
			var left = await output.UpdateAsync(true, plan.Regions, plan.Former, plan.Evaluate, default);
			Assert.That(File.ReadAllBytes(Tile(11, 10)), Is.Not.EqualTo(regionBytes));
			Assert.That(output.IsOwnedTile(11, 10), Is.True);
			foreach (int y in new[] { 9, 10, 11 }) Assert.That(File.Exists(Tile(12, y)), Is.False);
			Assert.That(_drawn, Is.EquivalentTo(new[] { (10, 9), (11, 9), (10, 11), (11, 11), (11, 10) }));
			Assert.That(left.Changed, Is.SupersetOf(new[] { (12, 9), (12, 10), (12, 11), (11, 10) }));

			// Without the former position the same file would be an operator's: left alone.
			Region(11, 10);
			var stranger = Output();
			await stranger.UpdateAsync(true, Set((10, 10), (11, 10)), null, null, default); // the ring drops (11, 10), keeps the file
			_drawn.Clear();
			await stranger.UpdateAsync(true, Set((10, 10)), Set(), null, default);
			Assert.That(_drawn, Does.Not.Contain((11, 10)));
		}

		[Test]
		public async Task TheFlipAddsAndRemovesTheWholeRingAndDisabledWritesNothing() {
			// Disabled from the start: no tile, no manifest, nothing drawn.
			var output = Output();
			var off = await output.UpdateAsync(false, Set((10, 10)), null, null, default);
			Assert.That(off.Ring, Is.Empty); Assert.That(off.Changed, Is.Empty); Assert.That(_drawn, Is.Empty);
			Assert.That(Directory.GetFileSystemEntries(_folder.FullName).Select(Path.GetFileName), Is.EquivalentTo(new[] { "by_uuid", "raw" }));
			File.WriteAllText(Tile(11, 11), "operator");
			var on = await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			Assert.That(on.Live, Has.Count.EqualTo(7));
			var back = await output.UpdateAsync(false, Set((10, 10)), null, null, default);
			Assert.That(back.Changed, Is.EquivalentTo(on.Live));
			foreach (var (x, y) in on.Live) Assert.That(File.Exists(Tile(x, y)), Is.False);
			Assert.That(File.Exists(output.ManifestPath), Is.False);
			Assert.That(File.ReadAllText(Tile(11, 11)), Is.EqualTo("operator"), "the ring never deletes it (classic cleanup is as before)");
		}

		[Test]
		public async Task CancellationLeavesNoPartialFileAndTheNextUpdateConverges() {
			var output = Output();
			using var cancel = new CancellationTokenSource();
			int count = 0;
			_beforeDraw = (_, ct) => { if (Interlocked.Increment(ref count) == 4) cancel.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; };
			await Assert.CatchAsync<OperationCanceledException>(async () => await output.UpdateAsync(true, Set((10, 10)), null, null, cancel.Token));
			Assert.That(Temporaries(), Is.Empty);
			// Every file written is complete and listed; the manifest may list tiles not yet written.
			var listed = output.ReadManifest();
			Assert.That(listed, Has.Count.EqualTo(8));
			int written = 0;
			foreach (var (name, _) in listed)
				if (File.Exists(Path.Combine(_folder.FullName, name))) { ++written; using var image = SKBitmap.Decode(Path.Combine(_folder.FullName, name)); Assert.That(image.GetPixel(3, 3), Is.EqualTo(Ring)); }
			Assert.That(written, Is.InRange(0, 3));
			_beforeDraw = null;
			var done = await output.UpdateAsync(true, Set((10, 10)), null, Array.Empty<(int, int)>(), default);
			Assert.That(done.Live, Has.Count.EqualTo(8));
			foreach (var (x, y) in done.Ring) Assert.That(File.Exists(Tile(x, y)), Is.True);
		}

		[Test]
		public async Task TheManifestOwnsOnlyPlainImageNamesAndOldFormatsAreCleaned() {
			string outside = Path.Combine(_folder.Parent.FullName, $"anax-ring-outside-{Guid.NewGuid():N}.png");
			File.WriteAllText(outside, "outside");
			string jpeg = Path.Combine(_folder.FullName, "map-1-11-10-objects.jpg");
			File.WriteAllText(jpeg, "ring tile of an earlier JPEG run");
			File.WriteAllText(Path.Combine(_folder.FullName, OceanRingOutput.ManifestName),
				$"anaximander-ocean-ring 1\n11,10 map-1-11-10-objects.jpg\n1,1 ../{Path.GetFileName(outside)}\n2,2 .anaximander.server.lock\n3,3 {_writer.OceanTileFileName}\nnonsense\n");
			try {
				var output = Output();
				Assert.That(output.Owned.Keys, Is.EquivalentTo(new[] { "map-1-11-10-objects.jpg" }));
				await output.UpdateAsync(true, Set((10, 10)), null, null, default);
				Assert.That(File.Exists(jpeg), Is.False, "named by the earlier format and listed: ours, stale");
				Assert.That(File.ReadAllText(outside), Is.EqualTo("outside"));
				Assert.That(output.Owned.Keys.All(k => k.EndsWith(".png")), Is.True);
			}
			finally { File.Delete(outside); }
		}

		[Test]
		public async Task RingTilesAreZoomLeavesAndTheFarTileFillsEmptySpace() {
			var id = Guid.NewGuid();
			Region(10, 10);
			var map = Authoritative((10, 10, id));
			var output = Output();
			var ring = await output.UpdateAsync(true, Set((10, 10)), null, null, default);
			using var far = new SKBitmap(8, 8);
			for (int y = 0; y < 8; ++y) for (int x = 0; x < 8; ++x) far.SetPixel(x, y, new SKColor((byte)(x * 30), (byte)(y * 30), 90));
			using (var zoom = new SuperTileGenerator(_config, map, true, new SKColor(1, 2, 3), far, ring.Live)) {
				zoom.PreloadTileTrees(map.GetRegionUUIDs(), true);
				var live = zoom.AllNodesById.ToHashSet();
				Assert.That(live, Does.Contain("1-11-11").And.Contain("1-9-9").And.Contain("2-8-8").And.Contain("3-8-8"));
				zoom.GeneratePreloadedTree();
			}
			// The zoom-2 tile over (10, 10)..(11, 11) holds the region and three ring tiles, no fill; the one over (8, 8)..(9, 9) holds ring tiles
			// (9, 9), (9, 10)... only (9, 9) of its quadrants and the far tile elsewhere.
			using (var z2 = SKBitmap.Decode(Tile(8, 8, 2))) {
				// Quadrant of (8, 8) (south-west, image bottom-left) is empty: the far tile reduced to half, never the colour.
				int colour = 0;
				for (int y = 0; y < 8; ++y) for (int x = 0; x < 8; ++x) if (z2.GetPixel(x, y) == new SKColor(1, 2, 3)) ++colour;
				Assert.That(colour, Is.Zero);
				Assert.That(z2.GetPixel(6, 1), Is.EqualTo(Ring), "(9, 9) is a ring tile");
			}
			// The live path and cleanup agree: ring ancestors live, ring base tiles kept, a stray base tile removed.
			File.WriteAllText(Tile(40, 40), "stray");
			using (var update = new SuperTileGenerator(_config, map, true, new SKColor(1, 2, 3), far, ring.Live)) {
				update.RegenerateAncestors(ring.Changed.Select(p => new Vector2(p.X, p.Y)), default);
				_writer.RemoveDeadTiles(map, update.LiveNodeIds(), default, ring.Ring);
			}
			foreach (var (x, y) in ring.Live) Assert.That(File.Exists(Tile(x, y)), Is.True);
			Assert.That(File.Exists(Tile(8, 8, 2)), Is.True); Assert.That(File.Exists(Tile(40, 40)), Is.False);
			// Disabled: the same generator ignores the ring and the far tile (classic picture).
			using var classic = new SuperTileGenerator(_config, map, false, null, far, ring.Live);
			Assert.That(classic.RingTiles, Is.Empty);
			Assert.That(classic.LiveNodeIds(), Does.Not.Contain("1-11-11"));
		}

		[Test]
		public void FarFillLevelsReduceLikeATreeOfFarTiles() {
			var map = Authoritative((0, 0, Guid.NewGuid()));
			Region(0, 0);
			using var far = new SKBitmap(8, 8);
			for (int y = 0; y < 8; ++y) for (int x = 0; x < 8; ++x) far.SetPixel(x, y, new SKColor((byte)(x * 30), (byte)(y * 30), (byte)((x + y) * 15)));
			var config = Fixtures.Config(_folder.FullName, 8, maxZoom: 4);
			using var zoom = new SuperTileGenerator(config, map, true, null, far);
			zoom.RegenerateAncestors(new[] { new Vector2(0, 0) }, default);
			// The zoom-3 tile's empty north-east quadrant is the level-2 fill: 2 x 2 far tiles reduced.
			using var z3 = SKBitmap.Decode(Tile(0, 0, 3));
			using var square = new SKBitmap(16, 16);
			using (var canvas = new SKCanvas(square)) for (int i = 0; i < 4; ++i) canvas.DrawBitmap(far, i % 2 * 8, i / 2 * 8);
			using var half = new SKBitmap(8, 8);
			using (var canvas = new SKCanvas(half)) canvas.DrawImage(SKImage.FromBitmap(square), new SKRect(0, 0, 8, 8), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
			using var quarter = new SKBitmap(4, 4);
			using (var canvas = new SKCanvas(quarter)) canvas.DrawImage(SKImage.FromBitmap(half), new SKRect(0, 0, 4, 4), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
			int worst = 0;
			for (int y = 0; y < 4; ++y)
				for (int x = 0; x < 4; ++x) {
					var a = z3.GetPixel(4 + x, y); var b = quarter.GetPixel(x, y);
					worst = Math.Max(worst, Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue))));
				}
			Assert.That(worst, Is.LessThanOrEqualTo(2));
		}

		[Test]
		public void TheRingPlanAccumulatesUntilCommittedAndAFlipAsksForTheWholeRing() {
			var pending = new HashSet<(int X, int Y)>();
			var unchanged = MapUpdateCoordinator.RingPlan(new Vector2?[] { new(5, 5), null }, new Vector2?[] { new(5, 5) }, new[] { new Vector2(5, 5) }, pending, false);
			Assert.That(unchanged.Evaluate, Is.Empty, "a render-only notification touches no ring tile");
			Assert.That(unchanged.Former, Is.EquivalentTo(new[] { (5, 5) }));
			// A move from (5, 5) to (8, 5): both neighbourhoods; kept (a failed update) and joined by the next change.
			var moved = MapUpdateCoordinator.RingPlan(new Vector2?[] { new(5, 5) }, new Vector2?[] { new(8, 5) }, new[] { new Vector2(5, 5), new Vector2(8, 5) }, pending, false);
			Assert.That(moved.Evaluate, Has.Count.EqualTo(18));
			Assert.That(moved.Regions, Is.EquivalentTo(new[] { (8, 5) }));
			Assert.That(moved.Former, Is.EquivalentTo(new[] { (5, 5), (8, 5) }));
			var again = MapUpdateCoordinator.RingPlan(new Vector2?[] { new(5, 5) }, new Vector2?[] { new(5, 5) }, Array.Empty<Vector2>(), pending, false);
			Assert.That(again.Evaluate, Has.Count.EqualTo(18), "kept until a commit clears it");
			Assert.That(MapUpdateCoordinator.RingPlan(new Vector2?[] { new(5, 5) }, new Vector2?[] { new(5, 5) }, Array.Empty<Vector2>(), pending, true).Evaluate, Is.Null);
			Assert.That(MapUpdateCoordinator.OccupancyChanged(new Vector2?[] { new(1, 1), new(2, 2) }, new Vector2?[] { new(2, 2), new(3, 3), null }),
				Is.EquivalentTo(new[] { (1, 1), (3, 3) }));
		}

		[Test]
		public void TheReverseLookupsNameFormerRegionPositions() {
			Region(4, 5);
			File.WriteAllText(Path.Combine(_folder.FullName, "by_uuid", Guid.NewGuid().ToString()), "7,8");
			File.WriteAllText(Path.Combine(_folder.FullName, "by_uuid", Guid.NewGuid().ToString()), "-1,8");
			File.WriteAllText(Path.Combine(_folder.FullName, "by_uuid", "notes"), "9,9");
			Assert.That(_writer.RegionLookupPositions(), Is.EquivalentTo(new[] { (4, 5), (7, 8) }));
		}
	}
}
