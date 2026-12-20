using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Configuration;
using Anaximander.Sprites;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>Anax-rendered live sprites (ADR 0056): snapshot rows become prims drawn by the tile renderer's own per-prim path.</summary>
	[TestFixture, Category("Rendering")]
	public class SpriteTests {
		private static readonly UUID Blank = new(Texture.BLANK_TEXTURE_ID);

		private static byte[] Tinted(UUID texture, float red, float green, float blue) {
			var entry = new Primitive.TextureEntry(texture);
			entry.DefaultTexture.RGBA = new Color4(red, green, blue, 1f);
			return entry.GetBytes();
		}

		private static SpritePart Box(int link, float x, float y, float z, float sx, float sy, float sz, byte[] texture = null, PrimShape shape = null) =>
			new(link, [x, y, z], [0, 0, 0, 1], [sx, sy, sz], shape ?? PrimShape.Box, texture ?? Tinted(Blank, 32 / 255f, 84 / 255f, 191 / 255f));

		// The demonstration truck: a seat at the root (the pivot), the body, four wheels and the cab, 8 m by 12 m in all.
		private static SpriteSnapshot Truck() => new([
			Box(1, 0, 0, 0, .5f, .5f, .5f), Box(2, .75f, 1, 0, 6, 12, 2),
			Box(3, -2.75f, -3, 0, 1, 2, 1), Box(4, -2.75f, 5, 0, 1, 2, 1), Box(5, 4.25f, -3, 0, 1, 2, 1), Box(6, 4.25f, 5, 0, 1, 2, 1),
			Box(7, .75f, 4, 1.4f, 4, 3, 1, Tinted(Blank, 0.96f, 0.72f, 0.18f)),
		]);

		private static OBBRenderer Renderer() => new(new AppConfiguration(), null);

		[Test]
		public async Task TheTruckIsDrawnAtTileDensityWithItsRootPivot() {
			var sprite = await Renderer().RenderSpriteAsync(Truck().ToPrims(), 256, null, CancellationToken.None);
			using var bitmap = SKBitmap.Decode(sprite.Png);
			Assert.That((bitmap.Width, bitmap.Height), Is.EqualTo((8, 12)), "one pixel per meter at a 256 px tile");
			Assert.That((sprite.WidthM, sprite.HeightM), Is.EqualTo((8d, 12d)));
			Assert.That(sprite.PivotX, Is.EqualTo(3.25 / 8).Within(1e-6), "the root sits 3.25 m from the west edge");
			Assert.That(sprite.PivotY, Is.EqualTo(7d / 12).Within(1e-6), "and 7 m from the north edge");
			// Unlit, the blank texture shows its tint: the body near the rear, then the yellow cab on top of it.
			var body = bitmap.GetPixel(4, 10);
			Assert.That(body.Red, Is.EqualTo(32).Within(1));
			Assert.That(body.Green, Is.EqualTo(84).Within(1));
			Assert.That(body.Blue, Is.EqualTo(191).Within(1));
			Assert.That(body.Alpha, Is.EqualTo(255));
			var cab = bitmap.GetPixel(4, 3);
			Assert.That(cab.Red, Is.GreaterThan(200), "the cab is drawn above the body");
			Assert.That(bitmap.GetPixel(0, 0).Alpha, Is.EqualTo(0), "outside the truck the sprite is transparent");
		}

		[Test]
		public async Task DensityIsCappedAtFourPixelsPerMeterThenFittedInto64Pixels() {
			var capped = await Renderer().RenderSpriteAsync(Truck().ToPrims(), 2048, null, CancellationToken.None);
			using (var bitmap = SKBitmap.Decode(capped.Png)) Assert.That((bitmap.Width, bitmap.Height), Is.EqualTo((32, 48)));
			var large = new SpriteSnapshot([Box(1, 0, 0, 0, 40, 100, 1)]);
			var fitted = await Renderer().RenderSpriteAsync(large.ToPrims(), 1024, null, CancellationToken.None);
			using var fit = SKBitmap.Decode(fitted.Png);
			Assert.That(fit.Height, Is.EqualTo(64));
			Assert.That(fit.Width, Is.EqualTo(26), "uniform: 40 m of 100 m");
		}

		[Test]
		public async Task SpritesUseTheTileShapeNotJustItsCurves() {
			// A hollow box (hollow 50%) leaves its middle transparent; a box built from the curves alone would fill it.
			var hollow = PrimShape.Box with { ProfileHollow = 25000 };
			var sprite = await Renderer().RenderSpriteAsync(new SpriteSnapshot([Box(1, 0, 0, 0, 16, 16, 1, shape: hollow)]).ToPrims(), 256, null, CancellationToken.None);
			using var bitmap = SKBitmap.Decode(sprite.Png);
			Assert.That(bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2).Alpha, Is.EqualTo(0));
			Assert.That(bitmap.GetPixel(1, bitmap.Height / 2).Alpha, Is.EqualTo(255));
		}

		[Test]
		public void WithoutAnAssetSourceOnlyTheBlankTextureIsDrawn() {
			var textured = new SpriteSnapshot([Box(1, 0, 0, 0, 4, 4, 1, Tinted(new UUID(Guid.NewGuid()), 1, 1, 1))]);
			Assert.ThrowsAsync<InvalidDataException>(() => Renderer().RenderSpriteAsync(textured.ToPrims(), 256, null, CancellationToken.None),
				"its only face is omitted, so nothing is left to draw");
		}

		[Test]
		public void APlantOrAnUnplaceablePrimRejectsTheSprite() {
			var tree = new SpriteSnapshot([Box(1, 0, 0, 0, 4, 4, 4, shape: PrimShape.Box with { PCode = Prim.TreePCode })]);
			Assert.ThrowsAsync<InvalidDataException>(() => Renderer().RenderSpriteAsync(tree.ToPrims(), 256, null, CancellationToken.None));
			var flat = new SpriteSnapshot([Box(1, 0, 0, 0, 4, 0, 4)]);
			Assert.ThrowsAsync<InvalidDataException>(() => Renderer().RenderSpriteAsync(flat.ToPrims(), 256, null, CancellationToken.None));
		}

		[Test]
		public void TheSnapshotMustBeOneLinksetRootedAtTheOrigin() {
			SpritePart root = Box(1, 0, 0, 0, 1, 1, 1);
			Assert.That(new SpriteSnapshot([root, Box(2, 3, 0, 0, 1, 1, 1)]).ToPrims(), Has.Count.EqualTo(2));
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([]).ToPrims());
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([root, root]).ToPrims(), "one root");
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([Box(2, 0, 0, 0, 1, 1, 1)]).ToPrims(), "a root is required");
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([Box(1, 1, 0, 0, 1, 1, 1)]).ToPrims(), "the root is the origin");
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([root with { Scale = [1, 1] }]).ToPrims());
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([root with { TextureEntry = [] }]).ToPrims(), "no flat-colour parts");
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([root with { Shape = null }]).ToPrims());
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot(Enumerable.Range(1, 65).Select(i => Box(i, 0, 0, 0, 1, 1, 1)).ToArray()).ToPrims());
		}

		[Test]
		public void ARotatedRootIsRejectedBecauseTheLiveOrientationCarriesIt() {
			// ADR 0088: the root's whole rotation travels as the live orientation, so the snapshot's root is unrotated (either sign of identity).
			float s = (float)Math.Sin(Math.PI / 4), c = (float)Math.Cos(Math.PI / 4);
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([Box(1, 0, 0, 0, 1, 1, 1) with { Rotation = [0, 0, s, c] }, Box(2, 4, 0, 0, 1, 1, 1)]).ToPrims());
			Assert.Throws<InvalidDataException>(() => new SpriteSnapshot([Box(1, 0, 0, 0, 1, 1, 1) with { Rotation = [0.05f, 0, 0, 0.99875f] }]).ToPrims());
			Assert.That(new SpriteSnapshot([Box(1, 0, 0, 0, 1, 1, 1) with { Rotation = [0, 0, 0, -1] }, Box(2, 4, 0, 0, 1, 1, 1)]).ToPrims(), Has.Count.EqualTo(2));
		}

		[Test]
		public async Task AChildIsPlacedInTheRootsFrame() {
			var snapshot = new SpriteSnapshot([Box(1, 0, 0, 0, 1, 1, 1), Box(2, 4, 0, 0, 1, 1, 1)]);
			var sprite = await Renderer().RenderSpriteAsync(snapshot.ToPrims(), 256, null, CancellationToken.None);
			Assert.That((sprite.WidthM, sprite.HeightM), Is.EqualTo((5d, 1d)), "a child 4 m east of the root");
		}

		[Test]
		public void TheSnapshotCarriesEveryPrimFieldTheStructureBakeReads() {
			// Coverage for ADR 0088: a document with every member of the contract becomes prims carrying each field the region bake reads of a
			// prim row (Position, Rotation, Scale, the 19 shape columns, Texture, ExtraParams, Materials; the root frame stands for GroupPosition
			// and RootRotation). The fields the bake also writes into its input key but a live linkset has no use for are listed in the ADR.
			string json = """
			{"parts":[
			 {"linkNumber":1,"position":[0,0,0],"rotation":[0,0,0,1],"scale":[0.5,0.5,0.5],"textureEntry":"AQID",
			  "shape":{"pCode":9,"pathCurve":32,"pathBegin":10,"pathEnd":20,"pathScaleX":90,"pathScaleY":80,"pathShearX":3,"pathShearY":4,
			           "pathSkew":-5,"pathRadiusOffset":-6,"pathRevolutions":7,"pathTaperX":-8,"pathTaperY":9,"pathTwist":-10,"pathTwistBegin":11,
			           "profileCurve":1,"profileBegin":12,"profileEnd":13,"profileHollow":14}},
			 {"linkNumber":2,"position":[1,2,3],"rotation":[0,0,0.7071068,0.7071068],"scale":[4,5,6],"textureEntry":"BAUG",
			  "extraParams":"AQAAAAAA","materials":"Bwg=",
			  "shape":{"pCode":9,"pathCurve":16,"profileCurve":0}}]}
			""";
			var snapshot = System.Text.Json.JsonSerializer.Deserialize<SpriteSnapshot>(json, Anaximander.Sprites.SpriteHost.Json);
			var prims = snapshot.ToPrims();
			var root = prims[0];
			Assert.That(root.Shape, Is.EqualTo(new PrimShape {
				PCode = 9, PathCurve = 32, PathBegin = 10, PathEnd = 20, PathScaleX = 90, PathScaleY = 80, PathShearX = 3, PathShearY = 4,
				PathSkew = -5, PathRadiusOffset = -6, PathRevolutions = 7, PathTaperX = -8, PathTaperY = 9, PathTwist = -10, PathTwistBegin = 11,
				ProfileCurve = 1, ProfileBegin = 12, ProfileEnd = 13, ProfileHollow = 14 }));
			Assert.That(root.Texture, Is.EqualTo(new byte[] { 1, 2, 3 }));
			Assert.That(root.RootRotation, Is.Null, "the root is unrotated: the live orientation carries its rotation");
			Assert.That(root.ExtraParams, Is.Null);
			Assert.That(root.Materials, Is.Null);
			var child = prims[1];
			Assert.That(child.Position, Is.EqualTo(new Vector3(1, 2, 3)));
			Assert.That(child.Scale, Is.EqualTo(new Vector3(4, 5, 6)));
			Assert.That(child.Rotation.Value.Z, Is.EqualTo(0.7071068f).Within(1e-6));
			Assert.That(child.ExtraParams, Is.EqualTo(new byte[] { 1, 0, 0, 0, 0, 0 }));
			Assert.That(child.Materials, Is.EqualTo(new byte[] { 7, 8 }));
			Assert.That(child.PCode, Is.EqualTo(9));
			Assert.That(child.IsPlant, Is.False);
			// A member the contract does not name (a name, an owner, a prim id) is refused, not ignored.
			Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<SpriteSnapshot>(
				"{\"parts\":[{\"linkNumber\":1,\"name\":\"Truck\",\"position\":[0,0,0],\"rotation\":[0,0,0,1],\"scale\":[1,1,1],\"textureEntry\":\"AQ==\",\"shape\":{\"pCode\":9}}]}",
				Anaximander.Sprites.SpriteHost.Json));
		}

		[Test]
		public async Task AnUnlitSpriteCarriesNoLight() {
			var sprite = await Renderer().RenderSpriteAsync(Truck().ToPrims(), 256, null, CancellationToken.None);
			Assert.That(SpritePng.ReadLight(sprite.Png), Is.Null);
		}

		[Test]
		public async Task ALitSpriteCarriesItsHeightsAndTheTileSun() {
			var frame = Anaximander.Eep.EnvironmentFrame.Default;
			var sprite = await Renderer().RenderSpriteAsync(Truck().ToPrims(), 256, frame, CancellationToken.None);
			using var bitmap = SKBitmap.Decode(sprite.Png);
			Assert.That((bitmap.Width, bitmap.Height), Is.EqualTo((8, 12)), "the chunk leaves the picture readable");
			var light = SpritePng.ReadLight(sprite.Png);
			Assert.That(light, Is.Not.Null);
			var sun = new Anaximander.Eep.SkyLight(frame).Direction;
			Assert.That(light.SunEast, Is.EqualTo(sun.X).Within(1e-4));
			Assert.That(light.SunNorth, Is.EqualTo(sun.Y).Within(1e-4));
			Assert.That(light.SunUp, Is.EqualTo(sun.Z).Within(1e-4));
			Assert.That(light.ShadowAlpha, Is.InRange(1, 254), "a shadow darkens the ground without blacking it out");
			// The base is the body's underside at -1 m; the cab's top, 1.9 m, is the tallest at 2.9 m and the body's top is 2 m.
			Assert.That(light.HeightM, Is.EqualTo(2.9).Within(0.01));
			Assert.That(light.Heights, Has.Length.EqualTo(8 * 12));
			Assert.That(light.Heights[3 * 8 + 4], Is.EqualTo(255), "the cab");
			Assert.That(light.Heights[10 * 8 + 4], Is.EqualTo((int)Math.Round(2 / 2.9 * 255)).Within(1), "the body");
			Assert.That(light.Heights[0], Is.EqualTo(0), "the ground beside the truck");
		}

		[Test]
		public void LightingDoesNotDependOnTheHeading() {
			// A face tilted 30 degrees toward the north, then the same face turned a quarter turn to face east: the tile's grade lights
			// them differently, a sprite's grade, lit for every heading at once, identically (ADR 0057).
			var frame = Anaximander.Eep.EnvironmentFrame.Default;
			var tile = new Anaximander.Eep.LightGrade(frame, null);
			var sprite = new Anaximander.Eep.LightGrade(frame, null, yawAveraged: true);
			double s30 = Math.Sin(Math.PI / 6), c30 = Math.Cos(Math.PI / 6);
			Anaximander.Eep.SurfacePoint Facing(double east, double north) => new(10, 10, 20, new Anaximander.Eep.Vec3(east, north, c30), false);
			var north = Facing(0, s30);
			var east = Facing(s30, 0);
			var surface = new SKColor(120, 160, 90);
			Assert.That(tile.Shade(surface, east), Is.Not.EqualTo(tile.Shade(surface, north)), "the default sun is not overhead");
			Assert.That(sprite.Shade(surface, east), Is.EqualTo(sprite.Shade(surface, north)));
		}

		[Test]
		public void AFlatSurfaceIsLitAsTheTileLightsIt() {
			var frame = Anaximander.Eep.EnvironmentFrame.Default;
			var tile = new Anaximander.Eep.LightGrade(frame, null);
			var sprite = new Anaximander.Eep.LightGrade(frame, null, yawAveraged: true);
			var up = Anaximander.Eep.SurfacePoint.Flat(10, 10, 20);
			var surface = new SKColor(120, 160, 90);
			Assert.That(sprite.Shade(surface, up), Is.EqualTo(tile.Shade(surface, up)));
		}

	}

	[TestFixture]
	public class SpriteSchedulerTests {
		private static SpriteRequest Request(uint x, string linkset, string revision = "1") => new(x, 1000, linkset, revision);
		private static readonly SpriteImage Image = new([1], 1, 1, .5, .5);

		[Test]
		public void AnAcceptedRenderIsSharedUntilItsCacheExpires() {
			var clock = new ManualClock();
			var scheduler = new SpriteScheduler(clock);
			var truck = Request(1000, "truck");
			Assert.That(scheduler.Request(truck).Status, Is.EqualTo(202));
			Assert.That(scheduler.Take(), Is.EqualTo(truck));
			Assert.That(scheduler.Request(truck).Status, Is.EqualTo(202), "in progress");
			scheduler.Finish(truck, new SpriteResult(200, Image));
			Assert.That(scheduler.Request(truck).Image, Is.SameAs(Image));
			clock.Advance(TimeSpan.FromMinutes(15));
			Assert.That(scheduler.Request(truck).Status, Is.EqualTo(202), "expired, then admitted again");
			Assert.That(scheduler.Starts, Is.EqualTo(1));
		}

		[Test]
		public void StartsAreLimitedGloballyPerRegionAndPerLinkset() {
			var clock = new ManualClock();
			var scheduler = new SpriteScheduler(clock);
			var a = Request(1000, "a"); var b = Request(1001, "b"); var c = Request(1000, "c");
			scheduler.Request(a); scheduler.Request(b); scheduler.Request(c);
			Assert.That(scheduler.Take(), Is.EqualTo(a));
			scheduler.Finish(a, new SpriteResult(200, Image));
			Assert.That(scheduler.Take(), Is.Null, "one start per ten seconds");
			clock.Advance(TimeSpan.FromSeconds(10));
			scheduler.Request(b); scheduler.Request(c);
			Assert.That(scheduler.Take(), Is.EqualTo(b), "region 1000 waits a minute, so the other region goes first");
			scheduler.Finish(b, new SpriteResult(200, Image));
			clock.Advance(TimeSpan.FromSeconds(10));
			scheduler.Request(c);
			Assert.That(scheduler.Take(), Is.Null, "c's region started a minute ago at most");
			var limited = scheduler.Request(a with { Revision = "2" });
			Assert.That((limited.Status, limited.Retry), Is.EqualTo((429, 880)), "a's linkset waits 15 minutes from its start");
		}

		[Test]
		public void ATransientFailureIsNotCachedAndRetriesAfterAMinute() {
			var clock = new ManualClock();
			var scheduler = new SpriteScheduler(clock);
			var truck = Request(1000, "truck");
			scheduler.Request(truck);
			scheduler.Finish(scheduler.Take(), new SpriteResult(SpriteResult.Transient));
			var waiting = scheduler.Request(truck);
			Assert.That((waiting.Status, waiting.Retry), Is.EqualTo((429, 60)));
			clock.Advance(TimeSpan.FromMinutes(1));
			Assert.That(scheduler.Request(truck).Status, Is.EqualTo(202));
			Assert.That(scheduler.Take(), Is.EqualTo(truck));
		}

		[Test]
		public void ARejectedSnapshotIsCached() {
			var clock = new ManualClock();
			var scheduler = new SpriteScheduler(clock);
			var truck = Request(1000, "truck");
			scheduler.Request(truck);
			scheduler.Finish(scheduler.Take(), new SpriteResult(422));
			Assert.That(scheduler.Request(truck).Status, Is.EqualTo(422));
		}

		[Test]
		public void ANewRevisionReplacesPendingWorkAndTheQueueIsBounded() {
			var clock = new ManualClock();
			var scheduler = new SpriteScheduler(clock);
			scheduler.Request(Request(1000, "truck", "1"));
			scheduler.Request(Request(1000, "truck", "2"));
			Assert.That(scheduler.Take(), Is.EqualTo(Request(1000, "truck", "2")));
			clock.Advance(TimeSpan.FromSeconds(10));
			for (uint i = 0; i < 8; ++i) Assert.That(scheduler.Request(Request(2000 + i, "x")).Status, Is.EqualTo(202));
			var full = scheduler.Request(Request(3000, "x"));
			Assert.That((full.Status, full.Retry), Is.EqualTo((429, 10)));
		}
	}
}
