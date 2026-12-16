using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using DataReader;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;

namespace UnitTests.Rendering {
	/// <summary>
	/// The look file in the 3D output (ADR 0058's ownership, ADR 0064): written before the index that names it, built from the published region
	/// leaves (staged or carried over, also across a restart), absent with environments disabled, kept through retention like the content
	/// files, and never written through a name the operator took with a link or directory.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class AerialOutputTests {
		private DirectoryInfo _folder;
		private string Folder3D => Path.Combine(_folder.FullName, Tileset.FolderName);
		private string Index => Path.Combine(Folder3D, Tileset.IndexName);

		[SetUp] public void Create() => _folder = Directory.CreateTempSubdirectory("anax-aerial-");
		[TearDown] public void Delete() => _folder?.Delete(true);

		private static readonly TimeSpan Day = TimeSpan.FromHours(24);

		private sealed class ManualClock : TimeProvider {
			private long _ticks = TimeSpan.FromDays(1000).Ticks;
			public override long TimestampFrequency => TimeSpan.TicksPerSecond;
			public override long GetTimestamp() => _ticks;
			internal void Advance(TimeSpan by) => _ticks += by.Ticks;
		}

		private static Terrain Flat() => Fixtures.Terrain((_, _) => 25, 21);

		private static void Stage(RegionTilesetOutput output, int x, int y, EnvironmentFrame frame) {
			using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
			drape.Erase(SKColors.Green);
			output.StageRegion(x, y, Flat(), drape, null, CancellationToken.None, EnvironmentField.Uniform(frame));
		}

		private static System.Collections.Generic.HashSet<(int X, int Y)> Set(params (int, int)[] p) => p.ToHashSet();

		private string NamedLooks() => Tileset.ReadEnvironmentName(File.ReadAllBytes(Index));
		private string[] LookFiles() => Directory.GetFiles(Folder3D, "environment-*.json").Select(Path.GetFileName).OrderBy(n => n).ToArray();

		[Test]
		public void TheLookFileIsWrittenFirstAndNamedByTheIndex() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			Stage(output, 1000, 1000, EnvironmentFrame.Default);
			Stage(output, 1001, 1000, TestFrames.DenseFog());
			Assert.That(output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			string name = NamedLooks();
			Assert.That(name, Does.Match("^environment-[0-9a-f]{16}\\.json$"));
			Assert.That(LookFiles(), Is.EqualTo(new[] { name }));
			byte[] bytes = File.ReadAllBytes(Path.Combine(Folder3D, name));
			Assert.That(Tileset.EnvironmentNameFor(bytes), Is.EqualTo(name), "content-addressed");
			Assert.That(File.GetLastWriteTimeUtc(Path.Combine(Folder3D, name)), Is.LessThanOrEqualTo(File.GetLastWriteTimeUtc(Index)));
			var regions = AerialLookFile.Read(bytes);
			Assert.That(regions.Select(r => (r.X, r.Y)), Is.EqualTo(new[] { (1000, 1000), (1001, 1000) }));
			Assert.That(regions[1].LookOfCell(0, 0), Is.Not.EqualTo(regions[0].LookOfCell(0, 0)), "the fog region has its own look");
			Assert.That(regions[0].Water, Is.EqualTo(AerialRegion.WaterCode(Flat().WaterHeight)));
		}

		[Test]
		public void WithEnvironmentsDisabledThereIsNoLookFileAndNoReference() {
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			using (var drape = new SKBitmap(16, 16)) output.StageRegion(5, 5, Flat(), drape, CancellationToken.None);
			output.Commit(Set((5, 5)), true, true, null, CancellationToken.None);
			Assert.That(NamedLooks(), Is.Null);
			Assert.That(LookFiles(), Is.Empty);
			using var document = JsonDocument.Parse(File.ReadAllBytes(Index));
			Assert.That(document.RootElement.GetProperty("root").TryGetProperty("extras", out _), Is.False);
		}

		[Test]
		public void CarriedOverRegionsKeepTheirEntriesAcrossARestart() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			Stage(output, 10, 10, EnvironmentFrame.Default);
			Stage(output, 11, 10, TestFrames.DenseFog());
			output.Commit(Set((10, 10), (11, 10)), true, true, null, CancellationToken.None);
			string first = NamedLooks();
			// A restart, then only one region drawn again with the same look: the same file, the fog region carried over from it.
			var restarted = new RegionTilesetOutput(_folder.FullName, 2, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			Stage(restarted, 10, 10, EnvironmentFrame.Default);
			restarted.Commit(Set((10, 10), (11, 10)), true, true, null, CancellationToken.None);
			Assert.That(NamedLooks(), Is.EqualTo(first));
			// The region drawn again without an environment leaves the file; the other region's entry stays.
			restarted.BeginUpdate();
			using (var drape = new SKBitmap(16, 16)) restarted.StageRegion(10, 10, Flat(), drape, CancellationToken.None);
			restarted.Commit(Set((10, 10), (11, 10)), true, false, null, CancellationToken.None);
			var regions = AerialLookFile.Read(File.ReadAllBytes(Path.Combine(Folder3D, NamedLooks())));
			Assert.That(regions.Select(r => (r.X, r.Y)), Is.EqualTo(new[] { (11, 10) }));
		}

		[Test]
		public void ASupersededLookFileGoesOnlyAfterRetention() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock) { LookSalt = UnitTests.Eep.TestSalt.Value };
			Stage(output, 3, 3, EnvironmentFrame.Default);
			output.Commit(Set((3, 3)), true, true, null, CancellationToken.None);
			string first = NamedLooks();
			output.BeginUpdate();
			Stage(output, 3, 3, TestFrames.DenseFog());
			output.Commit(Set((3, 3)), true, false, null, CancellationToken.None);
			string second = NamedLooks();
			Assert.That(second, Is.Not.EqualTo(first));
			Assert.That(LookFiles(), Is.EquivalentTo(new[] { first, second }), "kept for readers of the previous index");
			clock.Advance(Day + TimeSpan.FromSeconds(1));
			output.BeginUpdate();
			output.Commit(Set((3, 3)), true, false, null, CancellationToken.None);
			Assert.That(LookFiles(), Is.EqualTo(new[] { second }));
		}

		[Test]
		public void ALookNameTakenByALinkOrDirectoryFailsTheCommitAndIsLeftAlone() {
			// Learn the name the content gets, in another folder.
			var probe = Directory.CreateTempSubdirectory("anax-aerial-probe-");
			string name;
			try {
				var other = new RegionTilesetOutput(probe.FullName, 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
				Stage(other, 7, 7, TestFrames.DenseFog());
				other.Commit(Set((7, 7)), true, true, null, CancellationToken.None);
				name = Tileset.ReadEnvironmentName(File.ReadAllBytes(Path.Combine(probe.FullName, Tileset.FolderName, Tileset.IndexName)));
			} finally { probe.Delete(true); }
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			Stage(output, 7, 7, EnvironmentFrame.Default);
			output.Commit(Set((7, 7)), true, true, null, CancellationToken.None);
			byte[] index = File.ReadAllBytes(Index);
			string taken = Path.Combine(Folder3D, name);
			Directory.CreateDirectory(taken);
			output.BeginUpdate();
			Stage(output, 7, 7, TestFrames.DenseFog());
			Assert.That(output.CommitOrDefer(Set((7, 7)), true, false, null, CancellationToken.None).Failed, Is.True);
			Assert.That(Directory.Exists(taken), Is.True);
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(index), "the published index is kept");
			// A link is refused like the directory, and its target is never written through.
			Directory.Delete(taken);
			string target = Path.Combine(_folder.FullName, "operator.json");
			File.WriteAllText(target, "operator");
			File.CreateSymbolicLink(taken, target);
			output.BeginUpdate();
			Stage(output, 7, 7, TestFrames.DenseFog());
			Assert.That(output.CommitOrDefer(Set((7, 7)), true, false, null, CancellationToken.None).Failed, Is.True);
			Assert.That(File.ReadAllText(target), Is.EqualTo("operator"));
		}

		[Test]
		public void TheDrapeTakesTheDisplayStepOnlyWhenItIsNotTheIdentity() {
			var gamma = TestFrames.Edited(s => s with { Gamma = 1.6 });
			using var bitmap = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Premul));
			bitmap.Erase(new SKColor(90, 120, 60));
			var identity = PixelEnvironment.Uniform(EnvironmentFrame.Default, 4, 4);
			identity.BuildLooks(SceneLights.Create(Array.Empty<SceneLight>()));
			identity.ApplyDisplay(bitmap, CancellationToken.None);
			Assert.That(bitmap.GetPixel(1, 1), Is.EqualTo(new SKColor(90, 120, 60)), "gamma 1: not a byte changes");
			var stepped = PixelEnvironment.Uniform(gamma, 4, 4);
			stepped.BuildLooks(SceneLights.Create(Array.Empty<SceneLight>()));
			stepped.ApplyDisplay(bitmap, CancellationToken.None);
			var step = new DisplayStep(gamma);
			Assert.That(bitmap.GetPixel(1, 1), Is.EqualTo(step.Apply(new SKColor(90, 120, 60))));
			Assert.That(bitmap.GetPixel(1, 1), Is.Not.EqualTo(new SKColor(90, 120, 60)));
		}
	}
}
