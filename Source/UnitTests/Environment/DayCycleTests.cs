using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Anaximander.Eep;
using NUnit.Framework;

namespace UnitTests.Eep;

[TestFixture]
public class DayCycleTests {
    private static DayCycle Parse(string text) => DayCycle.FromLlsd(LlsdNotation.Parse(text));
    private static DayCycle Parse(TestNotation.Map map) => Parse(TestNotation.Write(map));
    private static double Elevation(Vec3 direction) => Math.Asin(direction.Z) * 180 / Math.PI;

    private static SkySettings SkyWith(double sunElevation, double gamma = 1, double hazeDensity = 0.7) => SkySettings.Create(
        TestNotation.SunAt(sunElevation), TestNotation.SunAt(sunElevation - 180), new Vec3(1, 1, 1), 0.5, new Vec3(0.3, 0.3, 0.3),
        new Vec3(0.2, 0.3, 0.4), new Vec3(0.4, 0.4, 0.5), hazeDensity, 0.2, 0.0002, 0.8, 1500, gamma, 0.2);
    private static readonly WaterSettings PlainWater = WaterSettings.Create(new Vec3(0.1, 0.2, 0.3), 3);

    private static TestNotation.Map CycleOf(params (double Position, SkySettings Sky)[] keys) =>
        TestNotation.Cycle(new DayCycle(new[] { new Keyframe<WaterSettings>(0, PlainWater) },
            keys.Select(k => new Keyframe<SkySettings>(k.Position, k.Sky)).ToArray()));

    // ---- parsing and validation

    [Test]
    public void ParsesASynthesizedCycle() {
        var cycle = Parse(LlsdNotationTests.Fixture("murky-water.llsd"));
        Assert.That(cycle.Water.Select(k => k.Position), Is.EqualTo(new[] { 0d }));
        Assert.That(cycle.Water[0].Frame.FogColor, Is.EqualTo(new Vec3(0.12, 0.2, 0.06)));
        Assert.That(cycle.Water[0].Frame.FogDensity, Is.EqualTo(14));
        Assert.That(cycle.Sky.Select(k => k.Position), Is.EqualTo(new[] { 0.125, 0.375 }));
        var high = cycle.Sky[1].Frame;
        Assert.That(Elevation(high.SunRotation.RotatedXAxis()), Is.EqualTo(60).Within(1e-4));
        Assert.That(high.HazeDensity, Is.EqualTo(3));
        Assert.That(high.Ambient, Is.EqualTo(new Vec3(0.35, 0.38, 0.34)));
        Assert.That(high.SunlightColor, Is.EqualTo(new Vec3(0.9, 0.85, 0.7))); // The fourth component is ignored.
    }

    private static IEnumerable<TestCaseData> InvalidCycles() {
        var good = CycleOf((0.25, SkyWith(50)));
        TestNotation.Map With(Action<TestNotation.Map> change) {
            var copy = (TestNotation.Map)LlsdClone(good);
            change(copy);
            return copy;
        }
        object Tracks(TestNotation.Map map) => map.Single(p => p.Key == "tracks").Value;
        TestNotation.Map Frames(TestNotation.Map map) => (TestNotation.Map)map.Single(p => p.Key == "frames").Value;
        TestNotation.Map SkyFrame(TestNotation.Map map) => (TestNotation.Map)Frames(map).Single(p => p.Key == "sky:0").Value;
        void Set(TestNotation.Map map, string key, object value) {
            int index = map.FindIndex(p => p.Key == key);
            if (index >= 0) map.RemoveAt(index);
            if (value != null) map.Add(key, value);
        }
        object[] TrackList(TestNotation.Map map) => (object[])Tracks(map);
        yield return new TestCaseData("[r1]").SetName("NotAMap");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "type", "sky")))).SetName("WrongType");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "name", new string('n', 64))))).SetName("NameTooLong");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", null)))).SetName("NoTracks");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "frames", null)))).SetName("NoFrames");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { TrackList(m)[0] })))).SetName("OneTrack");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", TrackList(m).Concat(new object[] { Array.Empty<object>() }).ToArray())))).SetName("SixTracks");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { Array.Empty<object>(), TrackList(m)[1] })))).SetName("EmptyWaterTrack");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { TrackList(m)[0], Array.Empty<object>() })))).SetName("EmptyGroundTrack");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { TrackList(m)[0],
            Enumerable.Range(0, 57).Select(i => TestNotation.Keyframe(i / 57d, "sky:0")).ToArray() })))).SetName("TooManyKeyframes");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { TrackList(m)[0],
            new object[] { TestNotation.Keyframe(0.1, "sky:missing") } })))).SetName("MissingFrame");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { TrackList(m)[0],
            new object[] { TestNotation.Keyframe(0.1, "water:0") } })))).SetName("WaterFrameOnSkyTrack");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { new object[] { TestNotation.Keyframe(0, "sky:0") },
            TrackList(m)[1] })))).SetName("SkyFrameOnWaterTrack");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { TrackList(m)[0],
            new object[] { new TestNotation.Map { { "key_keyframe", 0.1 }, { "key_name", "sky:0" }, { "key_id", Guid.NewGuid() } } } })))).SetName("AssetKeyframe");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { TrackList(m)[0],
            new object[] { new TestNotation.Map { { "key_keyframe", 0 }, { "key_name", "sky:0" } } } })))).SetName("IntegerKeyframeLeavesTrackEmpty");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(m, "tracks", new object[] { TrackList(m)[0],
            new object[] { new TestNotation.Map { { "key_keyframe", 0.2 }, { "key_name", new string('k', 129) } } } })))).SetName("FrameNameTooLong");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "sun_rotation", null)))).SetName("MissingSunRotation");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "gamma", null)))).SetName("MissingGamma");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "sun_rotation", new object[] { 0d, 0d, 0d, 0d })))).SetName("ZeroQuaternion");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "sun_rotation", new object[] { 1e-7, 0d, 0d, 0d })))).SetName("NearZeroQuaternion");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "sun_rotation", new object[] { 0d, 0d, 1d })))).SetName("ThreeComponentRotation");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "sunlight_color", new object[] { 1d, 1d })))).SetName("TwoComponentColor");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "sunlight_color", new object[] { 1d, "x", 1d })))).SetName("TextColorComponent");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "gamma", 1)))).SetName("IntegerScalar");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "legacy_haze", 1d)))).SetName("HazeNotAMap");
        yield return new TestCaseData(TestNotation.Write(With(m => Set(SkyFrame(m), "type", "water")))).SetName("SkyFrameTypedWater");
        yield return new TestCaseData(TestNotation.Write(With(m => {
            var frames = Frames(m);
            for (int i = 0; i < 300; ++i) frames.Add($"extra:{i}", new TestNotation.Map());
        }))).SetName("TooManyFrames");
    }

    private static object LlsdClone(object value) => value switch {
        TestNotation.Map map => map.Aggregate(new TestNotation.Map(), (copy, pair) => { copy.Add(pair.Key, LlsdClone(pair.Value)); return copy; }),
        object[] items => items.Select(LlsdClone).ToArray(),
        _ => value,
    };

    [TestCaseSource(nameof(InvalidCycles))]
    public void RefusesInvalidCycles(string text) {
        Assert.Throws<EnvironmentFormatException>(() => Parse(text));
    }

    [Test]
    public void ClampsPositionsAndValuesAndKeepsTheLaterOfEqualPositions() {
        var map = CycleOf((0.25, SkyWith(50)));
        var frames = (TestNotation.Map)map.Single(p => p.Key == "frames").Value;
        frames.Add("sky:later", TestNotation.Sky("later", SkyWith(30, gamma: 2)));
        frames.Add("sky:high", TestNotation.Sky("high", SkyWith(10) with { }));
        var water = (TestNotation.Map)frames.Single(p => p.Key == "water:0").Value;
        water.RemoveAll(p => p.Key is "water_fog_density" or "water_fog_color");
        water.Add("water_fog_color", new object[] { 2d, -1d, 0.5d, 1d });
        water.Add("water_fog_density", 1000d);
        int index = map.FindIndex(p => p.Key == "tracks");
        var tracks = (object[])map[index].Value;
        map[index] = new("tracks", new object[] { tracks[0], new object[] {
            TestNotation.Keyframe(0.25, "sky:0"), TestNotation.Keyframe(-0.5, "sky:high"), TestNotation.Keyframe(0.25, "sky:later"),
            TestNotation.Keyframe(1.5, "sky:high"), new TestNotation.Map { { "key_keyframe", 1 }, { "key_name", "sky:0" } } } });
        var cycle = Parse(map);
        Assert.That(cycle.Sky.Select(k => k.Position), Is.EqualTo(new[] { 0d, 0.25, 1d }));
        Assert.That(cycle.Sky[1].Frame.Gamma, Is.EqualTo(2)); // Later keyframe at the same position wins.
        Assert.That(cycle.Water[0].Frame.FogColor, Is.EqualTo(new Vec3(1, 0, 0.5)));
        Assert.That(cycle.Water[0].Frame.FogDensity, Is.EqualTo(100));
        var thin = Parse(TestNotation.Write(map).Replace("r1000", "r0"));
        Assert.That(thin.Water[0].Frame.FogDensity, Is.EqualTo(0.001));
    }

    [Test]
    public void NormalizesRotationsAndReadsHazeFromEitherLevel() {
        string text = TestNotation.Write(CycleOf((0.25, SkyWith(50))));
        var scaled = SkyWith(50).SunRotation; // Exactly the value the cycle text was written from.
        string doubled = text.Replace(TestNotation.Write(TestNotation.Rotation(scaled)),
            TestNotation.Write(TestNotation.Rotation(new Quat(scaled.X * 2, scaled.Y * 2, scaled.Z * 2, scaled.W * 2))));
        Assert.That(doubled, Is.Not.EqualTo(text));
        var sky = Parse(doubled).Sky[0].Frame;
        Assert.That(Math.Sqrt(sky.SunRotation.LengthSquared), Is.EqualTo(1).Within(1e-12));
        Assert.That(Elevation(sky.SunRotation.RotatedXAxis()), Is.EqualTo(50).Within(1e-9));

        var flat = LlsdNotation.Parse("{'type':'sky','sun_rotation':[r0,r0,r0,r1],'moon_rotation':[r0,r0,r0,r1],'sunlight_color':[r1,r1,r1]," +
            "'gamma':r1,'max_y':r1000,'cloud_shadow':r0,'haze_density':r2,'legacy_haze':{'haze_horizon':r0.4}}");
        var parsed = DayCycle.ParseSky((LlsdMap)flat);
        Assert.That(parsed.HazeDensity, Is.EqualTo(2)); // Top level when legacy_haze lacks it.
        Assert.That(parsed.HazeHorizon, Is.EqualTo(0.4));
        Assert.That(parsed.Ambient, Is.EqualTo(SkySettings.DefaultAmbient)); // Viewer fallback.
        Assert.That(parsed.MoonBrightness, Is.EqualTo(SkySettings.DefaultMoonBrightness));
    }

    // ---- interpolation

    [Test]
    public void BlendsLinearlyBetweenKeyframesAndWrapsAcrossOne() {
        var cycle = Parse(CycleOf((0.8, SkyWith(10, gamma: 1, hazeDensity: 1)), (0.2, SkyWith(10, gamma: 3, hazeDensity: 2))));
        Assert.That(DayCycleBlender.Sky(cycle, 0.5).Gamma, Is.EqualTo(2).Within(1e-12)); // 0.2 -> 0.8, halfway.
        Assert.That(DayCycleBlender.Sky(cycle, 0.0).Gamma, Is.EqualTo(2).Within(1e-12)); // 0.8 -> 1.2 wraps; 0 is halfway.
        Assert.That(DayCycleBlender.Sky(cycle, 0.9).Gamma, Is.EqualTo(1.5).Within(1e-12));
        Assert.That(DayCycleBlender.Sky(cycle, 0.2).Gamma, Is.EqualTo(3));
        Assert.That(DayCycleBlender.Sky(cycle, 0.35).HazeDensity, Is.EqualTo(1.75).Within(1e-12));
        var single = Parse(CycleOf((0.6, SkyWith(10, gamma: 4))));
        Assert.That(new[] { 0, 0.3, 0.6, 0.99 }.Select(p => DayCycleBlender.Sky(single, p).Gamma), Is.All.EqualTo(4));
    }

    [Test]
    public void SlerpsRotationsOnTheShortestArc() {
        var a = TestNotation.SunAt(20); var b = TestNotation.SunAt(80);
        var negatedB = new Quat(-b.X, -b.Y, -b.Z, -b.W);
        for (double t = 0; t <= 1; t += 0.125) {
            double expected = 20 + 60 * t;
            Assert.That(Elevation(Quat.Slerp(a, b, t).RotatedXAxis()), Is.EqualTo(expected).Within(1e-9));
            Assert.That(Elevation(Quat.Slerp(a, negatedB, t).RotatedXAxis()), Is.EqualTo(expected).Within(1e-9));
        }
        var near = new Quat(a.X + 1e-7, a.Y, a.Z, a.W);
        Assert.That(Quat.Slerp(a, near, 0.5).X, Is.EqualTo(a.X + 0.5e-7).Within(1e-15)); // Linear when nearly equal.
    }

    // ---- midday

    [Test]
    public void MiddayIsWhereTheGroundTrackSunIsHighest() {
        var cycle = Parse(LlsdNotationTests.Fixture("murky-water.llsd"));
        Assert.That(DayCycleBlender.MiddayPosition(cycle), Is.EqualTo(0.375));
    }

    [Test]
    public void MiddayTiesGoToTheLowestPosition() {
        // 30 degrees east at 0 and 30 degrees west at 0.5: the sun passes the zenith at 0.25 and again at 0.75.
        var cycle = Parse(CycleOf((0, SkyWith(30)), (0.5, SkyWith(150))));
        Assert.That(Elevation(DayCycleBlender.Sky(cycle, 0.25).SunRotation.RotatedXAxis()), Is.EqualTo(90).Within(1e-6));
        Assert.That(DayCycleBlender.MiddayPosition(cycle), Is.EqualTo(0.25));
    }

    [Test]
    public void MiddayFallsBackToHalfWhenTheSunNeverRisesOrNeverMoves() {
        Assert.That(DayCycleBlender.MiddayPosition(Parse(LlsdNotationTests.Fixture("night-only.llsd"))), Is.EqualTo(0.5));
        Assert.That(DayCycleBlender.MiddayPosition(Parse(CycleOf((0.1, SkyWith(40, gamma: 1)), (0.6, SkyWith(40, gamma: 2))))), Is.EqualTo(0.5));
        Assert.That(DayCycleBlender.MiddayPosition(Parse(CycleOf((0.3, SkyWith(70))))), Is.EqualTo(0.5));
    }

    [Test]
    public void EmbeddedDefaultResolvesNearPosition0Point27() {
        var frame = EnvironmentFrame.Default;
        Assert.That(frame.IsDefault);
        Assert.That(frame.DayPosition, Is.EqualTo(69d / 256)); // 0.26953125; position 0.5 is the default's sunset.
        Assert.That(Elevation(frame.SunDirection), Is.EqualTo(73.3).Within(0.1));
        Assert.That(frame.SunUp && frame.LightDirection == frame.SunDirection);
        // Clear Day blended 7.8125 percent of the way to Sunset (independent arithmetic on the transcribed values).
        const double t = (69d / 256 - 0.25) / 0.25;
        Assert.That(frame.HazeDensity, Is.EqualTo(0.7 + (0.8 - 0.7) * t).Within(1e-12));
        Assert.That(frame.HazeHorizon, Is.EqualTo(0.2 + (0.32 - 0.2) * t).Within(1e-12));
        Assert.That(frame.SunlightColor.X, Is.EqualTo(0.95 + (1.4 - 0.95) * t).Within(1e-12));
        Assert.That(frame.Ambient.Z, Is.EqualTo(1 + (0.45 - 1) * t).Within(1e-12));
        Assert.That(frame.MoonBrightness, Is.EqualTo(0.2 * t).Within(1e-12));
        Assert.That(frame.WaterFogColor, Is.EqualTo(new Vec3(0.03, 0.18, 0.28)));
        Assert.That(frame.WaterFogDensity, Is.EqualTo(2));
        Assert.That(frame.SourceHash, Is.EqualTo(EnvironmentInputs.None.Hash()));
    }
}
