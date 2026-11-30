using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Eep;
using UnitTests.Geometry;

namespace UnitTests.Rendering {
	/// <summary>
	/// L5 of review 02: production shares ONE <see cref="OBBRenderer"/> (and one texture cache) between all parallel region renders
	/// (<c>TileGenerator</c>), so the concurrency tests must use that topology. Differing scenes rendered at once through the one instance each
	/// equal the same scene rendered alone by a renderer of its own: no mutable state is shared between renders.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class EnvironmentSharedRendererTests {
		private DirectoryInfo _folder;
		[SetUp] public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("anax-shared-");
		[TearDown] public void DeleteFolder() => _folder?.Delete(true);

		private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<StratusAsset>(null));
		private static readonly Color4 Grey = new(0.7f, 0.7f, 0.7f, 1f);

		private sealed record Scene(string Name, EnvironmentField Field, Terrain Terrain, Prim[] Prims, PrimLight[] Lights);

		private static ParcelClaim Claim(int n, byte[] bitmap, EnvironmentFrame frame) => new(new Guid($"00000000-0000-0000-0000-{n:D12}"), bitmap, () => frame);

		private static Scene[] Scenes() {
			var towers = EnvironmentScene.IslandPrims().Concat(new[] {
				EnvironmentShadowTests.Tower(60, 150, 40, 10, 10, 40, Grey), EnvironmentShadowTests.Tower(200, 60, 40, 12, 6, 25, Grey) }).ToArray();
			var lamp = EnvironmentLightTests.Box(60, 160, 36, new Color4(0.5f, 0.5f, 0.5f, 1f), size: 6,
				extraParams: ExtraParamsLightTests.LightBlob(255, 255, 255, 255, 12, 0, 0.5f));
			var night = new[] { EnvironmentLightTests.Box(70, 160, 31, new Color4(0.8f, 0.8f, 0.8f, 1f), size: 8), lamp };
			var flat = Fixtures.Terrain((_, _) => 30, water: 20);
			var murky = EnvironmentResolver.Resolve(new EnvironmentInputs(LlsdNotationTests.Fixture("murky-water.llsd"), null), message => Assert.Fail(message));
			var west = ParcelFieldTests.Bitmap((x, _) => x < 32);
			var thirds = Enumerable.Range(0, 3).Select(i => Claim(i + 1, ParcelFieldTests.Bitmap((x, _) => x * 3 / 64 == i), EnvironmentShadowTests.SunAt(14 + 6 * i, 40 + 110 * i))).ToArray();
			return new[] {
				new Scene("default", null, EnvironmentScene.Islands(), EnvironmentScene.IslandPrims(), null),
				new Scene("murky water", EnvironmentField.Uniform(murky), EnvironmentScene.Islands(), EnvironmentScene.IslandPrims(), null),
				new Scene("shadows", EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(18, 215)), EnvironmentScene.Islands(), towers, null),
				new Scene("fog", EnvironmentField.Uniform(TestFrames.DenseFog()), EnvironmentScene.Islands(), EnvironmentScene.IslandPrims(), null),
				new Scene("moonlit with a lamp", EnvironmentField.Uniform(TestFrames.Moonlit()), flat, night, EnvironmentLightTests.LightsOf(night)),
				new Scene("night west, default east", EnvironmentField.Build(EnvironmentFrame.Default, new[] { Claim(1, west, TestFrames.Moonlit()) }, null),
					EnvironmentScene.Islands(), EnvironmentScene.IslandPrims(), null),
				new Scene("three suns, three directions", EnvironmentField.Build(EnvironmentFrame.Default, thirds, null), EnvironmentScene.Islands(), towers, null),
			};
		}

		private static async Task<string> RenderAsync(OBBRenderer renderer, Scene scene) {
			using var image = new DirectBitmap(256, 256);
			await renderer.RenderAsync(scene.Terrain, new Vector2(1000, 1000), scene.Prims, image, CancellationToken.None, scene.Field, scene.Lights).ConfigureAwait(false);
			return EnvironmentScene.Hash(image);
		}

		[Test]
		public async Task DifferingScenesRenderedAtOnceThroughOneRendererEqualTheirOwnSoloRenders() {
			// A non-uniform overlay is in the configuration; with environments it is ignored (ADR 0049), so it must not leak into any scene either.
			var config = EnvironmentScene.Config(EnvironmentScene.WriteGradientOverlay(_folder.FullName));
			var scenes = Scenes();
			var solo = new List<string>();
			foreach (var scene in scenes) {
				await using var cache = EmptyCache();
				solo.Add(await RenderAsync(new OBBRenderer(config, cache) { CastShadows = true }, scene));
			}
			Assert.That(solo.Distinct().Count(), Is.EqualTo(scenes.Length), "the scenes differ, so a mix-up cannot go unseen");

			await using var sharedCache = EmptyCache();
			var shared = new OBBRenderer(config, sharedCache);
			// Every scene three times over, interleaved, started on separate threads: real concurrency inside the one instance. Each render gets
			// scene objects of its own, as every region's render has its own terrain and prims.
			var work = Enumerable.Range(0, scenes.Length * 3).Select(i => {
				int index = (i * 5) % scenes.Length;
				return Task.Run(async () => (index, hash: await RenderAsync(shared, Scenes()[index]).ConfigureAwait(false)));
			}).ToArray();
			foreach (var (index, hash) in await Task.WhenAll(work))
				Assert.That(hash, Is.EqualTo(solo[index]), scenes[index].Name);
			// And again after the concurrent burst: nothing was left behind in the renderer.
			for (int i = 0; i < scenes.Length; ++i) Assert.That(await RenderAsync(shared, Scenes()[i]), Is.EqualTo(solo[i]), "after the burst: " + scenes[i].Name);
			Assert.That(shared.LastShadowMilliseconds, Is.GreaterThanOrEqualTo(0), "last-writer-wins diagnostic, never torn");
		}
	}
}
