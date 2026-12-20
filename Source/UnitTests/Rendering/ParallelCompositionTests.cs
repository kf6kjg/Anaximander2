using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0085: the 3D ancestors of a zoom level are composed at once and merged in order, so a parallel commit publishes exactly a serial one's
	/// index and files; two parents never share a file; a failure cancels the level's other compositions, and every started one finishes before
	/// the failure or the caller's cancellation is rethrown.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class ParallelCompositionTests {
		private DirectoryInfo _folder;

		[SetUp] public void Create() => _folder = Directory.CreateTempSubdirectory("anax-compose-");
		[TearDown] public void Delete() => _folder?.Delete(true);

		private static HashSet<(int X, int Y)> Set(IEnumerable<(int, int)> p) => p.ToHashSet();

		private string Root(string name) => Directory.CreateDirectory(Path.Combine(_folder.FullName, name)).FullName;
		private static string Folder3D(string root) => Path.Combine(root, Tileset.FolderName);

		// Land in the north-east, a bay to the south-west under water at 21 m.
		private static Terrain Shore() => Fixtures.Terrain((x, y) => 10 + 0.1 * (x + y), water: 21);

		private static async Task<DirectBitmap> RenderDrape(Terrain terrain) {
			await using var cache = new TextureCache((_, _) => throw new InvalidOperationException("Verified blank needs no asset read."));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache) { DrawWaterSurface = false };
			var drape = new DirectBitmap(32, 32);
			await renderer.RenderDrapeAsync(terrain, new Vector2(1000, 1000), drape, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default));
			return drape;
		}

		private static void StageLand(RegionTilesetOutput output, int x, int y, double height, SKColor colour, StructureMesh structure = null) {
			using var drape = new SKBitmap(new SKImageInfo(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul));
			drape.Erase(colour);
			output.StageRegion(x, y, Fixtures.Terrain((i, j) => height + 0.05 * (i - j), 20), drape,
				structure == null ? null : new RegionStructure(structure, false, null, null), CancellationToken.None);
		}

		/// <summary>Every file of a 3D folder by name, with its bytes.</summary>
		private static SortedDictionary<string, byte[]> Files(string root) =>
			new(Directory.GetFiles(Folder3D(root)).ToDictionary(Path.GetFileName, File.ReadAllBytes), StringComparer.Ordinal);

		/// <summary>
		/// Land, water and structure regions under several parents at every level, committed in full and then incrementally (one region changed,
		/// one dropped), at degree 1 and at 4: the indexes and every file are identical.
		/// </summary>
		[Test]
		public async Task AParallelCommitPublishesExactlyTheSerialIndexAndFiles() {
			var shore = Shore();
			using var water = await RenderDrape(shore);
			var all = new[] { (1000, 1000), (1001, 1000), (1002, 1001), (1003, 1003), (1004, 1000), (1006, 1002), (1009, 1005), (1013, 1001) };
			SortedDictionary<string, byte[]>[] Run(int degree) {
				using var _ = RenderParallelism.Use(degree);
				string root = Root($"degree-{degree}");
				var output = new RegionTilesetOutput(root, 5, 32) { LookSalt = UnitTests.Eep.TestSalt.Value };
				void StageAll(double lift) {
					for (int i = 0; i < all.Length; ++i) {
						var (x, y) = all[i];
						if (i % 3 == 0) output.StageRegion(x, y, shore, water.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), water.Water);
						else StageLand(output, x, y, 22 + i + lift, new SKColor((byte)(40 * i), 120, (byte)(200 - 20 * i)),
							i % 2 == 0 ? StructureBakeTests.BoxMesh(10, 10, 21, 20 + i, 20, 25 + i) : null);
					}
				}
				StageAll(0);
				Assert.That(output.Commit(Set(all), true, true, null, CancellationToken.None).Failed, Is.False);
				var first = Files(root);
				// An incremental commit: one region redrawn, one gone from the grid.
				output.BeginUpdate();
				StageLand(output, 1002, 1001, 30, SKColors.Orange, StructureBakeTests.BoxMesh(5, 5, 21, 30, 30, 33));
				Assert.That(output.Commit(Set(all.Where(p => p != (1013, 1001))), true, false, null, CancellationToken.None).Failed, Is.False);
				return new[] { first, Files(root) };
			}
			var serial = Run(1);
			var parallel = Run(4);
			for (int commit = 0; commit < 2; ++commit) {
				Assert.That(parallel[commit].Keys, Is.EqualTo(serial[commit].Keys), $"commit {commit}: the same file names");
				foreach (var (name, bytes) in serial[commit]) Assert.That(parallel[commit][name], Is.EqualTo(bytes), $"commit {commit}: {name}");
				Assert.That(serial[commit].Keys.Count(n => n.StartsWith("3-", StringComparison.Ordinal) && n.EndsWith(".glb", StringComparison.Ordinal)),
					Is.GreaterThan(1), "several parents at a level, so the level is composed at once");
				Assert.That(serial[commit].Keys.Any(n => n.Contains("-structure-", StringComparison.Ordinal) && n.StartsWith("2-", StringComparison.Ordinal)));
			}
			Assert.That(serial[0].ContainsKey(Tileset.IndexName));
		}

		/// <summary>
		/// A zoom 3 parent whose carried-over zoom 2 child is damaged is composed serially, and rebuilding that child drops a damaged region tile
		/// below it. A later zoom 3 parent that holds that region in its edge ring was composed ahead while the region was still in the tree (its
		/// water panes used the region's water, not the default): the drop, found only inside the rebuild, must invalidate it, so the parallel
		/// commit names and holds exactly what a serial one does.
		/// </summary>
		[Test]
		public async Task ADropInsideARebuildInvalidatesALaterParentWhoseRingHoldsTheRegion() {
			var shore = Shore();
			using var water = await RenderDrape(shore);
			var all = new[] { (1000, 1000), (1002, 1000), (1003, 1000), (1004, 1000), (1006, 1002) };
			(string Index, SortedDictionary<string, byte[]> Files) Run(int degree) {
				using var _ = RenderParallelism.Use(degree);
				string root = Root($"drop-{degree}");
				var output = new RegionTilesetOutput(root, 3, 32) { LookSalt = UnitTests.Eep.TestSalt.Value };
				void Water(int x, int y) => output.StageRegion(x, y, shore, water.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), water.Water);
				Water(1003, 1000); Water(1004, 1000);
				foreach (var (x, y) in all.Where(p => p != (1003, 1000) && p != (1004, 1000))) StageLand(output, x, y, 25, SKColors.Teal);
				Assert.That(output.Commit(Set(all), true, true, null, CancellationToken.None).Failed, Is.False);
				// Damage a carried-over zoom 2 tile and, below it, a region tile whose neighbour (1004,1000) holds water.
				foreach (var key in new[] { new NodeKey(2, 1002, 1000), new NodeKey(1, 1003, 1000) }) File.Delete(Path.Combine(Folder3D(root), output.Current[key].Name));
				// Redraw one region under each of the level's parents, away from the damage, so both are composed and the damaged tile is not.
				output.BeginUpdate();
				StageLand(output, 1000, 1000, 31, SKColors.Orange);
				StageLand(output, 1006, 1002, 32, SKColors.Purple);
				Assert.That(output.Commit(Set(all), true, false, null, CancellationToken.None).Failed, Is.False);
				Assert.That(output.Current.ContainsKey(new NodeKey(1, 1003, 1000)), Is.False, "the damaged region tile was dropped");
				return (File.ReadAllText(Path.Combine(Folder3D(root), Tileset.IndexName)), Files(root));
			}
			var serial = Run(1);
			var parallel = Run(4);
			Assert.That(parallel.Index, Is.EqualTo(serial.Index), "the same index");
			foreach (var (name, bytes) in serial.Files) {
				Assert.That(parallel.Files.ContainsKey(name), Is.True, $"{name} is held");
				Assert.That(parallel.Files[name], Is.EqualTo(bytes), name);
			}
			// A parent composed ahead and then composed again leaves its first files unreferenced; the index names none of them.
			foreach (string extra in parallel.Files.Keys.Except(serial.Files.Keys)) Assert.That(parallel.Index, Does.Not.Contain(extra), $"{extra} is unreferenced");
		}

		/// <summary>Two parents with identical children, composed at the same moment: each writes its own files, named by its own node.</summary>
		[Test]
		public void TwoIdenticalParentsComposedAtOnceWriteTheirOwnFiles() {
			using var _ = RenderParallelism.Use(4);
			string root = Root("twins");
			var output = new RegionTilesetOutput(root, 2, 32);
			var both = new[] { (1000, 1000), (1002, 1000) };
			foreach (var (x, y) in both) StageLand(output, x, y, 25, SKColors.Teal, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			using var meet = new Barrier(2);
			var met = new List<bool>();
			output.BeforeParentBake = (_, _) => { bool together = meet.SignalAndWait(TimeSpan.FromSeconds(30)); lock (met) met.Add(together); };
			Assert.That(output.Commit(Set(both), true, true, null, CancellationToken.None).Failed, Is.False);
			Assert.That(met, Is.EqualTo(new[] { true, true }), "both parents were being composed at the same moment");
			var west = output.Current[new NodeKey(2, 1000, 1000)];
			var east = output.Current[new NodeKey(2, 1002, 1000)];
			Assert.That(west.Name, Is.Not.EqualTo(east.Name));
			Assert.That(west.Structure, Is.Not.EqualTo(east.Structure));
			byte[] westBytes = File.ReadAllBytes(Path.Combine(Folder3D(root), west.Name)), eastBytes = File.ReadAllBytes(Path.Combine(Folder3D(root), east.Name));
			Assert.That(eastBytes, Is.EqualTo(westBytes), "identical children compose identical content");
			foreach (string name in new[] { west.Name, east.Name, west.Structure, east.Structure })
				Assert.That(Tileset.Hash(File.ReadAllBytes(Path.Combine(Folder3D(root), name))), Is.EqualTo(Tileset.HashOf(name)), name);
			Assert.That(Directory.GetFiles(Folder3D(root), ".anax-*.tmp"), Is.Empty);
		}

		/// <summary>Writers of the same path at once each publish a whole file through their own temporary; the last rename wins.</summary>
		[Test]
		public void AtomicWritesOfOnePathAtOnceLeaveOneWholeFile() {
			string path = Path.Combine(_folder.FullName, "same.glb");
			var bytes = Enumerable.Range(0, 1 << 18).Select(i => (byte)(i * 7)).ToArray();
			Parallel.For(0, 32, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ => AtomicFile.Write(path, stream => stream.Write(bytes)));
			Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
			Assert.That(Directory.GetFiles(_folder.FullName, ".anax-*.tmp"), Is.Empty);
		}

		/// <summary>
		/// A composition that fails (a child written in this update cannot be read back) cancels the level's other composition, which finishes
		/// before the failure is rethrown as itself; nothing is published.
		/// </summary>
		[Test]
		public void AFailedCompositionCancelsItsSiblingsAndIsRethrownAfterThem() {
			using var _ = RenderParallelism.Use(4);
			string root = Root("failure");
			var output = new RegionTilesetOutput(root, 3, 32);
			var both = new[] { (1000, 1000), (1004, 1000) };
			foreach (var (x, y) in both) StageLand(output, x, y, 25, SKColors.Teal, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			bool siblingCancelled = false, siblingFinished = false;
			using var siblingBaking = new ManualResetEventSlim();
			// The failing parent reads its children only once its sibling is in its bake.
			output.BeforeParentCompose = (node, _) => {
				if (node == new NodeKey(3, 1000, 1000)) Assert.That(siblingBaking.Wait(TimeSpan.FromSeconds(30)), Is.True, "the sibling reached its bake");
			};
			output.BeforeParentBake = (node, ct) => {
				// The zoom 2 node's terrain was written just before its bake: losing it fails its zoom 3 parent.
				if (node == new NodeKey(2, 1000, 1000))
					foreach (string file in Directory.GetFiles(Folder3D(root), "2-1000-1000-*.glb").Where(f => !f.Contains("-structure-") && !f.Contains("-plants-")))
						File.Delete(file);
				if (node != new NodeKey(3, 1004, 1000)) return;
				siblingBaking.Set();
				try {
					try { Task.Delay(TimeSpan.FromSeconds(30), ct).Wait(CancellationToken.None); }
					catch (AggregateException e) when (e.InnerException is TaskCanceledException) { siblingCancelled = true; }
					ct.ThrowIfCancellationRequested();
				}
				finally { Volatile.Write(ref siblingFinished, true); }
			};
			var error = Assert.Throws<IOException>(() => output.Commit(Set(both), true, true, null, CancellationToken.None));
			Assert.That(error.Message, Does.Contain("cannot be read back"));
			Assert.That(Volatile.Read(ref siblingFinished), Is.True, "the sibling finished before the failure was rethrown");
			Assert.That(siblingCancelled, Is.True, "the failure cancelled the sibling");
			Assert.That(File.Exists(Path.Combine(Folder3D(root), Tileset.IndexName)), Is.False, "nothing is published");
			Assert.That(Directory.GetFiles(Folder3D(root), ".anax-*.tmp"), Is.Empty);
		}

		/// <summary>The caller's cancellation during a level's compositions: every started one finishes, then the cancellation is rethrown as itself.</summary>
		[Test]
		public void CancellationDrainsTheLevelThenRethrows() {
			using var _ = RenderParallelism.Use(4);
			string root = Root("cancel");
			var output = new RegionTilesetOutput(root, 2, 32);
			var all = new[] { (1000, 1000), (1002, 1000), (1004, 1000), (1006, 1000) };
			foreach (var (x, y) in all) StageLand(output, x, y, 25, SKColors.Teal, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			using var stop = new CancellationTokenSource();
			int started = 0, finished = 0;
			output.BeforeParentBake = (node, ct) => {
				Interlocked.Increment(ref started);
				try {
					if (node == new NodeKey(2, 1000, 1000)) stop.Cancel();
					try { Task.Delay(TimeSpan.FromSeconds(30), ct).Wait(CancellationToken.None); }
					catch (AggregateException e) when (e.InnerException is TaskCanceledException) { }
					Thread.Sleep(50); // A slow finish: still waited for.
				}
				finally { Interlocked.Increment(ref finished); }
			};
			Assert.Catch<OperationCanceledException>(() => output.Commit(Set(all), true, true, null, stop.Token));
			Assert.That(Volatile.Read(ref started), Is.GreaterThan(0));
			Assert.That(Volatile.Read(ref finished), Is.EqualTo(Volatile.Read(ref started)), "every started composition finished first");
			Assert.That(output.Current, Is.Empty, "nothing is published");
			Assert.That(File.Exists(Path.Combine(Folder3D(root), Tileset.IndexName)), Is.False);
		}
	}
}
