using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0051 and its amendment, the ocean ring's files: ownership (the current scheme's tile names at ring positions, the manifest's recorded
	/// schemes), what is never touched (links, directories, FIFOs, empty files, names that are not tile names), stale tiles of ours removed, regions
	/// appearing, leaving and moving, redrawing only tiles whose neighbour mask or content key changed, the ceiling, the flip, cancellation, retries,
	/// and the ring in the zoom pyramid and the base-tile cleanup. The regressions found in review are tests here. The ring tiles are a solid
	/// colour from a counting renderer: what is drawn is OceanRingTests' and OceanRingRenderTests' concern.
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
		private string _key = "AB12";

		[SetUp] public void Create() {
			_folder = Directory.CreateTempSubdirectory("anax-ocean-ring-");
			_config = Fixtures.Config(_folder.FullName, 8, maxZoom: 3);
			_writer = new TileImageWriter(_config);
			_drawn.Clear();
			_beforeDraw = null;
			_key = "AB12";
		}
		[TearDown] public void Delete() => _folder?.Delete(true);

		private OceanRingOutput Output(TileImageWriter writer = null) => new(writer ?? _writer, async (tile, near, ct) => {
			if (_beforeDraw != null) await _beforeDraw(tile, ct);
			lock (_drawn) _drawn.Add(tile);
			var bitmap = new DirectBitmap(8, 8);
			bitmap.Bitmap.Erase(Ring);
			return bitmap;
		}, _ => Task.FromResult(_key), 8);

		private string Tile(int x, int y, int z = 1) => Path.Combine(_folder.FullName, _writer.TileFileName(x, y, z));
		private string Manifest => Path.Combine(_folder.FullName, OceanRingOutput.ManifestName);
		private static HashSet<(int X, int Y)> Set(params (int, int)[] p) => p.ToHashSet();
		private string[] Temporaries() => Directory.GetFiles(_folder.FullName, ".anax-*.tmp");
		private void Region(int x, int y, Guid? id = null) { using var b = new SKBitmap(8, 8); b.Erase(Land); _writer.WriteTile(x, y, 1, id ?? Guid.NewGuid(), b); }
		private bool IsLand(int x, int y) { using var b = SKBitmap.Decode(Tile(x, y)); return b.GetPixel(0, 0) == Land; }

		private static RDBMap Authoritative(params (int X, int Y, Guid Id)[] regions) {
			var map = Fixtures.Map(regions);
			typeof(RDBMap).GetField("_cleanupAllowed", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(map, true);
			return map;
		}

		[DllImport("libc", SetLastError = true)] private static extern int mkfifo(string path, uint mode);

		[Test]
		public async Task TheWholeRingIsWrittenOwnedAndNotRedrawnWhenNothingChanged() {
			var output = Output();
			var result = await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(result.Ring, Has.Count.EqualTo(8));
			Assert.That(result.Live, Is.EquivalentTo(result.Ring));
			Assert.That(result.Changed, Is.EquivalentTo(result.Ring));
			Assert.That(result.Drawn, Is.EqualTo(8));
			foreach (var (x, y) in result.Ring) Assert.That(File.Exists(Tile(x, y)), Is.True);
			Assert.That(output.Owned.Values.Select(e => (e.X, e.Y)), Is.EquivalentTo(result.Ring));
			var lines = File.ReadAllLines(Manifest);
			Assert.That(lines[0], Is.EqualTo("anaximander-ocean-ring 2"));
			Assert.That(lines, Does.Contain("scheme 0 PNG map-{Z}-{X}-{Y}-objects"));
			Assert.That(lines, Does.Contain("key 0 AB12"));
			Assert.That(lines, Does.Contain("11,10 8 0 0"), "east of the region: its west neighbour is bit 3");
			Assert.That(Directory.GetFiles(Path.Combine(_folder.FullName, "by_uuid")), Is.Empty, "ring tiles have no reverse lookup");
			Assert.That(output.IsOwnedTile(11, 10), Is.True); Assert.That(output.IsOwnedTile(10, 10), Is.False);
			// A second update, and a fresh process, draw nothing: key and masks unchanged, files regular.
			output.Commit();
			_drawn.Clear();
			var again = await output.UpdateAsync(true, Set((10, 10)), default);
			var restart = await Output().UpdateAsync(true, Set((10, 10)), default);
			Assert.That(_drawn, Is.Empty); Assert.That(again.Changed, Is.Empty); Assert.That(restart.Drawn, Is.Zero);
			Assert.That(restart.Live, Is.EquivalentTo(result.Ring));
		}

		[Test]
		public async Task AChangedContentKeyRedrawsEveryTileAndAChangedMaskOnlyThatTile() {
			await Output().UpdateAsync(true, Set((10, 10)), default);
			_drawn.Clear(); _key = "CD34";
			Assert.That((await Output().UpdateAsync(true, Set((10, 10)), default)).Drawn, Is.EqualTo(8));
			// A region two tiles east: (11, *) gain a neighbour, (12, *) are new; nothing else is redrawn.
			_drawn.Clear();
			await Output().UpdateAsync(true, Set((10, 10), (12, 10)), default);
			Assert.That(_drawn, Is.EquivalentTo(new[] { (11, 9), (11, 10), (11, 11), (12, 9), (12, 11), (13, 9), (13, 10), (13, 11) }));
			// A damaged file (emptied) is not a tile of ours to keep: it is left alone, reported, and not a zoom leaf.
			File.WriteAllBytes(Tile(9, 9), Array.Empty<byte>());
			_drawn.Clear();
			var damaged = await Output().UpdateAsync(true, Set((10, 10), (12, 10)), default);
			Assert.That(_drawn, Is.Empty); Assert.That(damaged.Live, Does.Not.Contain((9, 9)));
			Assert.That(new FileInfo(Tile(9, 9)).Length, Is.Zero);
		}

		[Test]
		public void TheNeighbourMaskHasOneBitPerNeighbour() {
			var regions = Set((5, 5));
			Assert.That(OceanRingOutput.Mask((4, 4), regions), Is.EqualTo(1 << 7), "north-east neighbour");
			Assert.That(OceanRingOutput.Mask((6, 6), regions), Is.EqualTo(1 << 0), "south-west neighbour");
			Assert.That(OceanRingOutput.Mask((5, 6), regions), Is.EqualTo(1 << 1));
			Assert.That(OceanRingOutput.Mask((5, 5), Set((4, 4), (5, 4), (6, 4), (4, 5), (6, 5), (4, 6), (5, 6), (6, 6))), Is.EqualTo(255));
			Assert.That(OceanRingOutput.Mask((0, 0), Set((1, 1))), Is.EqualTo(1 << 7), "nothing outside the grid");
		}

		[Test]
		public async Task OnlyNonRegularEntriesAndNonTileNamesAreNeverTouched() {
			// Never touched: a directory, a link, a FIFO, an empty file at ring positions, and any file that is not a tile name.
			Directory.CreateDirectory(Tile(9, 10));
			string target = Path.Combine(_folder.FullName, "elsewhere.txt"); File.WriteAllText(target, "target");
			File.CreateSymbolicLink(Tile(10, 11), target);
			Assert.That(mkfifo(Tile(9, 9), Convert.ToUInt32("644", 8)), Is.Zero);
			File.WriteAllBytes(Tile(11, 11), Array.Empty<byte>());
			string favicon = Path.Combine(_folder.FullName, "favicon.png"); File.WriteAllText(favicon, "operator");
			// A regular file with the current scheme's tile name at a ring position is ours (ADR 0011's rule): redrawn.
			File.WriteAllText(Tile(11, 10), "a tile-named file");
			var output = Output();
			var result = await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(Directory.Exists(Tile(9, 10)), Is.True);
			Assert.That(File.ReadAllText(target), Is.EqualTo("target")); Assert.That(new FileInfo(Tile(10, 11)).LinkTarget, Is.EqualTo(target));
			Assert.That(new FileInfo(Tile(11, 11)).Length, Is.Zero);
			Assert.That(File.ReadAllText(favicon), Is.EqualTo("operator"));
			Assert.That(_drawn, Does.Contain((11, 10)).And.Not.Contain((9, 10)).And.Not.Contain((10, 11)).And.Not.Contain((9, 9)).And.Not.Contain((11, 11)));
			Assert.That(result.Live, Is.EquivalentTo(new[] { (10, 9), (11, 9), (9, 11), (11, 10) }));
			// Base-tile cleanup keeps every ring position and still removes a stray tile elsewhere; disabled, the ring removes only its own.
			File.WriteAllText(Tile(30, 30), "stray");
			_writer.RemoveDeadTiles(Authoritative((10, 10, Guid.NewGuid())), Array.Empty<string>(), default, result.Ring);
			Assert.That(File.Exists(Tile(30, 30)), Is.False); Assert.That(File.Exists(Tile(11, 10)), Is.True);
			await output.UpdateAsync(false, Set((10, 10)), default);
			Assert.That(File.Exists(Tile(11, 10)), Is.False);
			Assert.That(Directory.Exists(Tile(9, 10)), Is.True); Assert.That(new FileInfo(Tile(10, 11)).LinkTarget, Is.EqualTo(target));
			Assert.That(File.Exists(Tile(9, 9)), Is.True); Assert.That(File.Exists(favicon), Is.True);
		}

		[Test]
		public async Task ARingTileOfOursReplacedByALinkIsNoLongerOurs() {
			var output = Output();
			await output.UpdateAsync(true, Set((10, 10)), default);
			string target = Path.Combine(_folder.FullName, "elsewhere.txt"); File.WriteAllText(target, "target");
			File.Delete(Tile(11, 10)); File.CreateSymbolicLink(Tile(11, 10), target);
			var result = await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(result.Live, Does.Not.Contain((11, 10)));
			Assert.That(output.IsOwnedTile(11, 10), Is.False);
			await output.UpdateAsync(false, Set((10, 10)), default);
			Assert.That(File.ReadAllText(target), Is.EqualTo("target")); Assert.That(new FileInfo(Tile(11, 10)).LinkTarget, Is.EqualTo(target));
			Assert.That(File.Exists(Tile(9, 9)), Is.False);
		}

		// A manifest line can only name a tile of a recorded scheme at its own position, in both modes.
		[TestCase(true)]
		[TestCase(false)]
		public async Task AManifestLineNeverDeletesANonTileFile(bool enabled) {
			string favicon = Path.Combine(_folder.FullName, "favicon.png"); File.WriteAllText(favicon, "operator favicon");
			string other = Path.Combine(_folder.FullName, "map-1-500-501.png"); File.WriteAllText(other, "a tile name of another position");
			File.WriteAllText(Manifest, "anaximander-ocean-ring 1\n500,500 favicon.png\n");
			await Output().UpdateAsync(enabled, Set((10, 10)), default);
			Assert.That(File.Exists(favicon), Is.True, "the first format's free names are not read");
			// The second format has no names at all; a scheme without a position placeholder, a bad format, unknown ids are refused.
			File.WriteAllText(Manifest, "anaximander-ocean-ring 2\nscheme 0 PNG favicon\nscheme 1 GIF map-{Z}-{X}-{Y}\nscheme 2 PNG ../map-{Z}-{X}-{Y}\nkey 0 AB12\n"
				+ "500,500 0 0 0\n500,500 0 1 0\n500,500 0 2 0\n500,501 0 9 0\n500,500 0 0 7\n");
			var output = Output();
			Assert.That(output.Owned, Is.Empty);
			await output.UpdateAsync(enabled, Set((10, 10)), default);
			Assert.That(File.Exists(favicon), Is.True); Assert.That(File.Exists(other), Is.True);
		}

		[Test]
		public async Task ATileOfAnEarlierSchemeRecordedInTheManifestIsRemoved() {
			string jpeg = Path.Combine(_folder.FullName, "old-11-10.jpg"); File.WriteAllText(jpeg, "ring tile of an earlier JPEG run");
			File.WriteAllText(Manifest, "anaximander-ocean-ring 2\nscheme 0 JPEG old-{X}-{Y}-{Z}\nkey 0 AB12\n");
			File.AppendAllText(Manifest, "11,10 8 0 0\n");
			// The recorded scheme puts {Z} last: old-11-10-1.jpg. Only that name is ours.
			string recorded = Path.Combine(_folder.FullName, "old-11-10-1.jpg"); File.WriteAllText(recorded, "ours");
			var output = Output();
			Assert.That(output.Owned.Keys, Is.EquivalentTo(new[] { "old-11-10-1.jpg" }));
			await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(File.Exists(recorded), Is.False, "named by the earlier scheme and recorded: ours, stale");
			Assert.That(File.Exists(jpeg), Is.True, "not the recorded scheme's name");
			Assert.That(output.Owned.Values.All(e => e.Format == "PNG"), Is.True);
		}

		// A moved region's old image at what is now a ring position is replaced, even with no manifest or lookup naming it.
		[Test]
		public async Task AnOrphanedRegionTileAtARingPositionIsReplaced() {
			var a = Guid.NewGuid();
			Region(10, 10, a); Region(11, 10, a);
			var map = Authoritative((11, 10, a));
			var ring = await Output().UpdateAsync(true, Set((11, 10)), default);
			Assert.That(ring.Live, Does.Contain((10, 10)));
			using (var zoom = new SuperTileGenerator(_config, map, true, new SKColor(1, 2, 3), null, ring.Live))
				_writer.RemoveDeadTiles(map, zoom.LiveNodeIds(), default, ring.Ring);
			Assert.That(IsLand(10, 10), Is.False, "the old image is now a ring tile");
			Assert.That(IsLand(11, 10), Is.True);
		}

		// ADR 0061: while a member's position is unknown, the ring neither draws over a tile that is not its own nor removes one of its own.
		[Test]
		public async Task AnUnknownPositionHoldsBackEveryRemovalAndOverwriteOfTheRing() {
			// A tile of someone else at a ring position (the last image of a member whose position is unknown) is left as it is.
			Region(11, 10);
			var output = Output();
			var held = await output.UpdateAsync(true, Set((10, 10)), default, cleanup: false);
			Assert.That(IsLand(11, 10), Is.True, "not drawn over");
			Assert.That(_drawn, Does.Not.Contain((11, 10)));
			Assert.That(_drawn, Has.Count.EqualTo(7));
			Assert.That(output.IsOwnedTile(11, 10), Is.False);
			Assert.That(held.Ring, Does.Contain((11, 10)), "still kept from the base-tile sweep as a ring position");
			Assert.That(held.Live, Does.Not.Contain((11, 10)));
			output.Commit();
			// Every ring tile of ours stays when no region is left to ring (all positions unknown), file and manifest entry alike.
			var kept = await output.UpdateAsync(true, Set(), default, cleanup: false);
			foreach (var (x, y) in held.Live) Assert.That(File.Exists(Tile(x, y)), Is.True, $"{x},{y}");
			Assert.That(output.Owned.Values.Select(e => (e.X, e.Y)), Is.EquivalentTo(held.Live));
			Assert.That(kept.Changed, Is.Empty);
			// Once every position is known the same update removes them, and replaces the tile that is not the ring's.
			var released = await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(IsLand(11, 10), Is.False);
			await output.UpdateAsync(true, Set(), default);
			foreach (var (x, y) in held.Live) Assert.That(File.Exists(Tile(x, y)), Is.False, $"{x},{y}");
			Assert.That(output.Owned, Is.Empty);
			Assert.That(released.Drawn, Is.EqualTo(1));
		}

		// ADR 0061: holding removals back does not leave a region's own tile listed as a ring tile of ours.
		[Test]
		public async Task AHeldBackUpdateStillForgetsARingTileThatARegionNowOccupies() {
			var output = Output();
			await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(output.IsOwnedTile(11, 10), Is.True);
			Region(11, 10);
			await output.UpdateAsync(true, Set((10, 10), (11, 10)), default, cleanup: false);
			Assert.That(output.IsOwnedTile(11, 10), Is.False);
			Assert.That(IsLand(11, 10), Is.True, "the region's tile is never removed");
			Assert.That(File.ReadAllText(Manifest), Does.Not.Contain("11,10 "));
		}

		// A lost manifest degrades to re-adopting the current scheme's names, not to freezing the ring.
		[Test]
		public async Task ALostManifestDoesNotFreezeTheRing() {
			await Output().UpdateAsync(true, Set((10, 10)), default);
			File.Delete(Manifest);
			_drawn.Clear();
			var result = await Output().UpdateAsync(true, Set((10, 10), (12, 10)), default);
			Assert.That(_drawn, Does.Contain((11, 10)));
			Assert.That(result.Live, Has.Count.EqualTo(13));
			// And a lost manifest outside the ring: the tiles left behind are tile names at non-region positions, so base-tile cleanup removes them.
			File.Delete(Manifest);
			var moved = await Output().UpdateAsync(true, Set((40, 40)), default);
			_writer.RemoveDeadTiles(Authoritative((40, 40, Guid.NewGuid())), Array.Empty<string>(), default, moved.Ring);
			Assert.That(File.Exists(Tile(9, 9)), Is.False); Assert.That(File.Exists(Tile(41, 41)), Is.True);
		}

		// A retry still reports the removals (and writes) of a failed attempt until the update commits.
		[Test]
		public async Task ARetryStillReportsTheChangesOfTheFailedAttempt() {
			var output = Output();
			await output.UpdateAsync(true, Set((1, 1), (4, 4)), default);
			output.Commit();
			var first = await output.UpdateAsync(true, Set((1, 1)), default);
			Assert.That(first.Changed, Does.Contain((3, 3)));
			// ... the zoom step throws; the retry:
			var retry = await output.UpdateAsync(true, Set((1, 1)), default);
			Assert.That(retry.Changed, Does.Contain((3, 3)));
			output.Commit();
			Assert.That((await output.UpdateAsync(true, Set((1, 1)), default)).Changed, Is.Empty);
		}

		// A naming scheme starting with '.' owns its ring tiles after a restart.
		[Test]
		public async Task AHiddenTileNameFormatStillOwnsItsRingTilesAfterRestart() {
			_config.MapTileInfo.TileNameFormat = ".t-{Z}-{X}-{Y}";
			var writer = new TileImageWriter(_config);
			await Output(writer).UpdateAsync(true, Set((10, 10)), default);
			Assert.That(Output(writer).Owned, Has.Count.EqualTo(8));
		}

		// An operator's entry adopted by an offline region (nothing is written there) and then left is still never overwritten; a
		// regular tile-named file is ours wherever it is (ADR 0011), so only non-regular entries are the operator's.
		[Test]
		public async Task AnOperatorEntryAdoptedByAnOfflineRegionAndLeftIsNeverOverwritten() {
			string target = Path.Combine(_folder.FullName, "operator.png"); File.WriteAllText(target, "operator image");
			File.CreateSymbolicLink(Tile(11, 10), target);
			var output = Output();
			await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(output.IsOwnedTile(11, 10), Is.False, "an offline region appearing there keeps it as its earlier image, as before");
			await output.UpdateAsync(true, Set((10, 10), (11, 10)), default);   // the offline region is a member
			await output.UpdateAsync(true, Set((10, 10)), default);             // and leaves
			Assert.That(File.ReadAllText(target), Is.EqualTo("operator image")); Assert.That(new FileInfo(Tile(11, 10)).LinkTarget, Is.EqualTo(target));
		}

		[Test]
		public async Task ARegionAppearingOrLeavingRedrawsOnlyTheTilesWhoseNeighboursChanged() {
			var output = Output();
			await output.UpdateAsync(true, Set((10, 10)), default);
			Region(11, 10);
			byte[] regionBytes = File.ReadAllBytes(Tile(11, 10));
			_drawn.Clear();
			var appeared = await output.UpdateAsync(true, Set((10, 10), (11, 10)), default);
			Assert.That(File.ReadAllBytes(Tile(11, 10)), Is.EqualTo(regionBytes), "the region's own tile is never removed as a stale ring tile");
			Assert.That(output.IsOwnedTile(11, 10), Is.False);
			Assert.That(_drawn, Is.EquivalentTo(new[] { (10, 9), (11, 9), (12, 9), (10, 11), (11, 11), (12, 11), (12, 10) }));
			Assert.That(appeared.Ring, Has.Count.EqualTo(10));
			output.Commit();
			_drawn.Clear();
			var left = await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(IsLand(11, 10), Is.False, "its former tile is a tile name at a ring position: ours, redrawn");
			foreach (int y in new[] { 9, 10, 11 }) Assert.That(File.Exists(Tile(12, y)), Is.False);
			Assert.That(_drawn, Is.EquivalentTo(new[] { (10, 9), (11, 9), (10, 11), (11, 11), (11, 10) }));
			Assert.That(left.Changed, Is.EquivalentTo(new[] { (10, 9), (11, 9), (10, 11), (11, 11), (11, 10), (12, 9), (12, 10), (12, 11) }));
		}

		[Test]
		public async Task AboveTheCeilingTheRingIsNotDrawnAndAnEarlierOneIsRemoved() {
			Assert.That(OceanRingOutput.MaxRingTiles, Is.EqualTo(2048));
			var output = Output();
			await output.UpdateAsync(true, Set((10, 10)), default);
			// Scattered lone regions: 8 ring tiles each, 257 of them is 2056 > 2048.
			var scattered = Enumerable.Range(0, 257).Select(i => (100 + 3 * (i % 20), 100 + 3 * (i / 20))).ToHashSet();
			scattered.Add((10, 10));
			Assert.That(Anaximander.Eep.OceanRing.Positions(scattered), Has.Count.GreaterThan(OceanRingOutput.MaxRingTiles));
			_drawn.Clear();
			var over = await output.UpdateAsync(true, scattered, default);
			Assert.That(_drawn, Is.Empty); Assert.That(over.Ring, Is.Empty); Assert.That(over.Live, Is.Empty);
			Assert.That(File.Exists(Tile(11, 10)), Is.False); Assert.That(File.Exists(Manifest), Is.False);
			// The estimate the log reports: 8 tiles at 1024 px PNG is about 18 MB.
			Assert.That(OceanRingOutput.EstimatedBytes(8, 1024, "PNG") / 1e6, Is.EqualTo(18.5).Within(0.1));
		}

		[Test]
		public async Task TheFlipAddsAndRemovesTheRingAndDisabledWritesNothing() {
			var output = Output();
			var off = await output.UpdateAsync(false, Set((10, 10)), default);
			Assert.That(off.Ring, Is.Empty); Assert.That(off.Changed, Is.Empty); Assert.That(_drawn, Is.Empty);
			Assert.That(Directory.GetFileSystemEntries(_folder.FullName).Select(Path.GetFileName), Is.EquivalentTo(new[] { "by_uuid", "raw" }));
			var on = await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(on.Live, Has.Count.EqualTo(8));
			output.Commit();
			var back = await output.UpdateAsync(false, Set((10, 10)), default);
			Assert.That(back.Changed, Is.EquivalentTo(on.Live));
			foreach (var (x, y) in on.Live) Assert.That(File.Exists(Tile(x, y)), Is.False);
			Assert.That(File.Exists(Manifest), Is.False);
		}

		[Test]
		public async Task CancellationLeavesNoPartialFileAndTheNextUpdateConverges() {
			var output = Output();
			using var cancel = new CancellationTokenSource();
			int count = 0;
			_beforeDraw = (_, ct) => { if (Interlocked.Increment(ref count) == 4) cancel.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; };
			await Assert.CatchAsync<OperationCanceledException>(async () => await output.UpdateAsync(true, Set((10, 10)), cancel.Token));
			Assert.That(Temporaries(), Is.Empty);
			var listed = output.ReadManifest();
			Assert.That(listed, Has.Count.EqualTo(8));
			Assert.That(output.Owned, Has.Count.EqualTo(8), "the in-memory ownership follows the grown manifest");
			int written = 0;
			foreach (var (name, _) in listed)
				if (File.Exists(Path.Combine(_folder.FullName, name))) { ++written; using var image = SKBitmap.Decode(Path.Combine(_folder.FullName, name)); Assert.That(image.GetPixel(3, 3), Is.EqualTo(Ring)); }
			Assert.That(written, Is.InRange(0, 3));
			_beforeDraw = null;
			var done = await output.UpdateAsync(true, Set((10, 10)), default);
			Assert.That(done.Live, Has.Count.EqualTo(8));
			Assert.That(done.Drawn, Is.EqualTo(8), "a tile of a stopped update is not trusted");
		}

		[Test]
		public async Task ARegionsPictureLeftByAStoppedUpdateIsNotTakenForTheRings() {
			// The region at 10,10 goes, which makes its position one of the ring, beside the one that stays.
			var output = Output();
			Region(10, 10);
			await output.UpdateAsync(true, Set((10, 10), (11, 10)), default);
			_beforeDraw = (_, _) => throw new IOException("disk full");
			await Assert.CatchAsync<IOException>(async () => await output.UpdateAsync(true, Set((11, 10)), default));
			_beforeDraw = null;
			Assert.That(IsLand(10, 10), Is.True);
			await Output().UpdateAsync(true, Set((11, 10)), default);
			Assert.That(IsLand(10, 10), Is.False);
			// A region is drawn over a ring tile, and goes again before the ring is next looked at.
			output = Output();
			output.Disown(10, 10, default); output.Disown(50, 50, default);
			Region(10, 10);
			Assert.That(output.IsOwnedTile(10, 10), Is.False);
			Assert.That((await Output().UpdateAsync(true, Set((11, 10)), default)).Drawn, Is.EqualTo(1));
			Assert.That(IsLand(10, 10), Is.False);
			// Everything is drawn when that is asked for.
			Assert.That((await Output().UpdateAsync(true, Set((11, 10)), default, redraw: true)).Drawn, Is.EqualTo(8));
		}

		[Test]
		public async Task ManifestEdgeCasesFailSafely() {
			// Too large: ignored (nothing listed), the ring still converges by the tile-name rule.
			using (var big = File.Create(Manifest)) big.SetLength(OceanRingOutput.MaxManifestBytes + 1);
			Assert.That(Output().Owned, Is.Empty);
			File.Delete(Manifest);
			// A directory at the manifest path: disabled with nothing to record runs; enabled fails with a clear error.
			Directory.CreateDirectory(Manifest);
			await Output().UpdateAsync(false, Set((10, 10)), default);
			var error = await Assert.CatchAsync<IOException>(async () => await Output().UpdateAsync(true, Set((10, 10)), default));
			Assert.That(error.Message, Does.Contain("is a directory"));
			Directory.Delete(Manifest);
			// A case-only scheme change: the old name is not deleted where it might be the same file on a case-insensitive file system.
			await Output().UpdateAsync(true, Set((10, 10)), default);
			_config.MapTileInfo.TileNameFormat = "MAP-{Z}-{X}-{Y}-objects";
			var upper = new TileImageWriter(_config);
			await Output(upper).UpdateAsync(true, Set((10, 10)), default);
			Assert.That(File.Exists(Tile(11, 10)), Is.True, "kept: equal ignoring case to a current ring tile");
			Assert.That(File.Exists(Path.Combine(_folder.FullName, "MAP-1-11-10-objects.png")), Is.True);
		}

		[Test]
		public void TheFastPngLevelKeepsThePixelsAndOnlyFeatureWritesUseIt() {
			using var bitmap = new SKBitmap(8, 8);
			for (int y = 0; y < 8; ++y) for (int x = 0; x < 8; ++x) bitmap.SetPixel(x, y, new SKColor((byte)(x * 31), (byte)(y * 29), (byte)(x * y)));
			_writer.WriteTile(1, 1, 1, Guid.Empty, bitmap);
			_writer.WriteTile(2, 2, 1, Guid.Empty, bitmap, default, fastPng: true);
			using var plain = SKBitmap.Decode(Tile(1, 1)); using var fast = SKBitmap.Decode(Tile(2, 2));
			for (int y = 0; y < 8; ++y) for (int x = 0; x < 8; ++x) Assert.That(fast.GetPixel(x, y), Is.EqualTo(plain.GetPixel(x, y)));
			// The default path is Skia's default encoder, byte for byte (what the classic goldens pin).
			using var image = SKImage.FromBitmap(bitmap);
			using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
			Assert.That(File.ReadAllBytes(Tile(1, 1)), Is.EqualTo(encoded.ToArray()));
			Assert.That(File.ReadAllBytes(Tile(2, 2)), Is.Not.EqualTo(encoded.ToArray()));
		}

		[Test]
		public async Task RingTilesAreZoomLeavesAndTheFarTileFillsEmptySpace() {
			var id = Guid.NewGuid();
			Region(10, 10);
			var map = Authoritative((10, 10, id));
			var output = Output();
			var ring = await output.UpdateAsync(true, Set((10, 10)), default);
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

	}
}
