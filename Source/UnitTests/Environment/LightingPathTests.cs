using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander;
using Anaximander.Eep;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

/// <summary>
/// The viewer's paths for a sky by its <c>reflection_probe_ambiance</c> (ADR 0049 amendment, review 04 M1): absent is classic mode, 0 the
/// legacy path of Halcyon's default skies, above 0 the HDR path. Oracles are written out here from the viewer's shaders, not from the map's code.
/// </summary>
[TestFixture]
public class LightingPathTests {
    private static double S2L(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    private static double L2S(double c) { c = Math.Clamp(c, 0, 1); return c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055; }

    private static EnvironmentFrame Classic(Func<SkySettings, SkySettings> edit = null) =>
        TestFrames.Fixed(s => (edit?.Invoke(s) ?? s) with { ProbePresent = false, ProbeAmbiance = 0 });

    /// <summary>softenLightF.glsl's legacy branch in classic mode (159-160, 226-233, 279-283) with atmosphericsFuncs.glsl's unlinearized terms.</summary>
    private static Vec3 ClassicOracle(EnvironmentFrame f, Vec3 n, double lit) {
        var c = f.SunlightColor;
        double max = Math.Max(c.X, Math.Max(c.Y, c.Z));
        if (max > 1) c = c * (1 / max);
        if (!f.SunUp && !f.MoonUp) c = default;
        var L = f.LightDirection;
        double z = Math.Max(L.Z, 1e-6);
        double Body(double col, double blue) => col * Math.Exp(-(blue + 0.25 * f.HazeDensity) * f.DensityMultiplier * f.MaxY / z);
        double half = 0.5 * Math.Min(Math.Abs(n.Dot(L)), 1), facing = 1 - half * half;
        double Amb(double a) => Math.Pow(a + (1 - a) * f.CloudShadow * 0.5, 0.9) * 0.57 * facing;
        double da = Math.Clamp(n.Dot(L), 0, 1);
        double sun = L2S(Math.Min(Math.Pow(da, 1.2), lit));
        double Channel(double amb, double body) => 1.1 * S2L(amb * 0.9 + sun * body * 1.35 * 0.7);
        return new Vec3(Channel(Amb(f.Ambient.X), Body(c.X, f.BlueDensity.X)), Channel(Amb(f.Ambient.Y), Body(c.Y, f.BlueDensity.Y)),
            Channel(Amb(f.Ambient.Z), Body(c.Z, f.BlueDensity.Z)));
    }

    [Test]
    public void TheKeyPicksThePath() {
        Assert.That(EnvironmentFrame.Default.Path, Is.EqualTo(LightingPath.Legacy));
        Assert.That(Classic().Path, Is.EqualTo(LightingPath.Classic));
        Assert.That(TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 }).Path, Is.EqualTo(LightingPath.Hdr));
        // Parsed: a sky without the key is classic, with 0 legacy, with 2 HDR; the glow is the sky's own, clamped as the viewer's validator does.
        EnvironmentFrame Parse(string extra) {
            var sky = TestNotation.Sky("s", HalcyonDefaultEnvironment.ClearDay);
            sky.RemoveAll(p => p.Key == "reflection_probe_ambiance" || p.Key == "glow");
            if (extra == "0") sky.Add("reflection_probe_ambiance", 0d);
            if (extra == "2") sky.Add("reflection_probe_ambiance", 2d);
            if (extra == "glow") sky.Add("glow", new object[] { 99d, 0.5d, -20d, 1d });
            var cycle = new TestNotation.Map {
                { "type", "daycycle" }, { "name", "d" },
                { "tracks", new object[] { new object[] { TestNotation.Keyframe(0, "w") }, new object[] { TestNotation.Keyframe(0, "s") }, Array.Empty<object>(),
                    Array.Empty<object>(), Array.Empty<object>() } },
                { "frames", new TestNotation.Map { { "w", TestNotation.Water("w", HalcyonDefaultEnvironment.CalmWater) }, { "s", sky } } },
            };
            return EnvironmentResolver.Resolve(new EnvironmentInputs(TestNotation.Write(cycle), null), message => Assert.Fail(message));
        }
        Assert.That(Parse(null).Path, Is.EqualTo(LightingPath.Classic));
        Assert.That(Parse(null).Glow, Is.EqualTo(SkySettings.DefaultGlow));
        Assert.That(Parse("0").Path, Is.EqualTo(LightingPath.Legacy));
        Assert.That(Parse("2").Path, Is.EqualTo(LightingPath.Hdr));
        Assert.That(Parse("2").ProbeAmbiance, Is.EqualTo(2));
        Assert.That(Parse("glow").Glow, Is.EqualTo(new Vec3(40, 0.5, -10)));
        // Halcyon's default day stores the key (0) and its own glow, and the explicit default is still the default.
        Assert.That(EnvironmentFrame.Default.Glow, Is.EqualTo(HalcyonDefaultEnvironment.HalcyonGlow));
        Assert.That(EnvironmentResolver.Resolve(new EnvironmentInputs(TestNotation.Write(TestNotation.Cycle(HalcyonDefaultEnvironment.DayCycle)), null),
            message => Assert.Fail(message)).IsDefault, Is.True);
    }

    [Test]
    public void BlendingAndScriptOverridesFollowTheViewerAndHalcyon() {
        var withKey = HalcyonDefaultEnvironment.ClearDay with { ProbeAmbiance = 0.4 };
        var withoutKey = HalcyonDefaultEnvironment.Sunset with { ProbePresent = false, ProbeAmbiance = 0 };
        // LLSettingsSky::blend: the value is lerped, the key's presence is the later keyframe's (llsettingssky.cpp 611-617).
        var blend = SkySettings.Blend(withKey, withoutKey, 0.25);
        Assert.That(blend.ProbeAmbiance, Is.EqualTo(0.3).Within(1e-12));
        Assert.That(blend.ProbePresent, Is.False);
        Assert.That(SkySettings.Blend(withoutKey, withKey, 0.25).ProbePresent, Is.True);
        Assert.That(blend.Glow, Is.EqualTo(HalcyonDefaultEnvironment.HalcyonGlow));
        // A script's SKY_REFLECTION_PROBE_AMBIANCE writes the key; its glow replaces the frame's.
        var overrides = ScriptOverrides.FromLlsd(LlsdNotation.Parse("{'sky':{'all':{'reflection_probe_ambiance':r1.5,'glow':[r3,r0,r-1,r1]}}}"));
        var applied = overrides.Ground.ApplyTo(withoutKey);
        Assert.That(applied.ProbePresent, Is.True);
        Assert.That(applied.ProbeAmbiance, Is.EqualTo(1.5));
        Assert.That(applied.Glow, Is.EqualTo(new Vec3(3, 0, -1)));
        // An override layer without those keys keeps the frame's.
        var other = ScriptOverrides.FromLlsd(LlsdNotation.Parse("{'sky':{'all':{'gamma':r1.2}}}")).Ground.ApplyTo(withoutKey);
        Assert.That(other.ProbePresent, Is.False);
        Assert.That(other.Glow, Is.EqualTo(withoutKey.Glow));
    }

    [Test]
    public void TheCodecCarriesThePathAndTheGlow() {
        foreach (var frame in new[] { EnvironmentFrame.Default, Classic(), TestFrames.Fixed(s => s with { ProbeAmbiance = 3.25, Glow = new Vec3(7, 0.1, -2) }) }) {
            var decoded = EnvironmentFrameCodec.Decode(EnvironmentFrameCodec.Encode(frame));
            Assert.That(decoded.HasSameValues(frame), Is.True);
            Assert.That(decoded.Path, Is.EqualTo(frame.Path));
            Assert.That(decoded.Glow, Is.EqualTo(frame.Glow));
        }
        Assert.That(EnvironmentFrame.SchemaVersion, Is.EqualTo(3));
        Assert.That(Classic().HasSameValues(TestFrames.Fixed(s => s)), Is.False);
    }

    [Test]
    public void ClassicModeLightsByTheViewersClassicChain() {
        var frames = new[] {
            Classic(), Classic(s => s with { SunRotation = TestFrames.Sun(12), SunlightColor = new Vec3(2.4, 1.2, 0.3), Ambient = new Vec3(3, 2, 0.1) }),
            Classic(s => s with { SunRotation = TestFrames.Body(40, 120), CloudShadow = 1, Ambient = new Vec3(0.1, 0.2, 0.5) }),
            Classic(s => s with { SunRotation = TestFrames.Sun(-40), MoonRotation = TestFrames.Sun(-60) }),
        };
        var rng = new Random(9);
        foreach (var frame in frames) {
            var sky = new SkyLight(frame);
            Assert.That(sky.Path, Is.EqualTo(LightingPath.Classic));
            for (int i = 0; i < 60; ++i) {
                var n = new Vec3(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1).Normalized();
                double shadow = rng.NextDouble();
                var got = sky.Irradiance(n, shadow);
                var want = ClassicOracle(frame, n, 1 - shadow);
                Assert.That(got.X, Is.EqualTo(want.X).Within(1e-12));
                Assert.That(got.Y, Is.EqualTo(want.Y).Within(1e-12));
                Assert.That(got.Z, Is.EqualTo(want.Z).Within(1e-12));
            }
        }
        // Brighter and with a coloured ambient: the same sky with the key (0) lights flat white ground less than classic mode does.
        var white = new SKColor(255, 255, 255);
        var flat = SurfacePoint.Flat(1, 1, 1);
        var legacy = new LightGrade(TestFrames.Fixed(s => s), null).Shade(white, flat);
        var classic = new LightGrade(Classic(), null).Shade(white, flat);
        Assert.That(classic.Red + classic.Green + classic.Blue, Is.GreaterThan(legacy.Red + legacy.Green + legacy.Blue));
        // Prim lights are scaled by 0.9 in classic mode (pointLightF.glsl 153-156).
        var lamp = SceneLights.Create(new[] { new SceneLight(1, 1, 5, new Vec3(1, 1, 1), 20, 0.4) });
        var night = Classic(s => s with { SunRotation = TestFrames.Sun(-40), MoonRotation = TestFrames.Sun(-60), Ambient = default, CloudShadow = 0 });
        var withLamp = new LightGrade(night, lamp).Irradiance(flat);
        var withoutLamp = new LightGrade(night, null).Irradiance(flat);
        Assert.That(withLamp.X - withoutLamp.X, Is.EqualTo(lamp.Irradiance(1, 1, 1, SurfacePoint.Up).X * 0.9).Within(1e-12));
        // The water's glitter is lit by the unlinearized sunlit in classic mode (waterF.glsl 217, 256).
        Assert.That(new SkyLight(Classic()).WaterSunlit, Is.EqualTo(new SkyLight(Classic()).BodyColor));
    }

    [Test]
    public void TheHdrPathDoublesTheHazeAndTonemapsWithoutTheLegacyGamma() {
        var legacy = TestFrames.Fixed(s => s);
        var hdr = TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 });
        Assert.That(new SkyLight(hdr).HdrScale, Is.EqualTo(2));
        Assert.That(new SkyLight(legacy).HdrScale, Is.EqualTo(1));
        // sky_hdr_scale = sqrt(gamma) * 2 multiplies the haze colour (llsettingsvo.cpp 831-834; hazeF.glsl 89-91).
        var (_, plain) = Haze.Terms(legacy);
        var (_, doubled) = Haze.Terms(hdr);
        Assert.That(doubled.X, Is.EqualTo(plain.X * 2).Within(1e-12));
        Assert.That(doubled.Z, Is.EqualTo(plain.Z * 2).Within(1e-12));
        Assert.That(new SkyLight(TestFrames.Fixed(s => s with { ProbeAmbiance = 1, Gamma = 2.25 })).HdrScale, Is.EqualTo(3).Within(1e-12));
        // The display: exposure 1, the ACES fit mixed 0.7, linear_to_srgb, no legacy gamma (an oracle from tonemapUtilF.glsl 37-90, 121-150).
        static double Fit(double x) => (x * (x + 0.0245786) - 0.000090537) / (x * (0.983729 * x + 0.4329510) + 0.238081);
        foreach (var c in new[] { new Vec3(0, 0, 0), new Vec3(0.18, 0.18, 0.18), new Vec3(0.5, 0.2, 0.05), new Vec3(1, 1, 1), new Vec3(4, 2, 1) }) {
            double r = 0.59719 * c.X + 0.35458 * c.Y + 0.04823 * c.Z, g = 0.07600 * c.X + 0.90834 * c.Y + 0.01566 * c.Z, b = 0.02840 * c.X + 0.13383 * c.Y + 0.83777 * c.Z;
            r = Fit(r); g = Fit(g); b = Fit(b);
            var aces = new Vec3(Math.Clamp(1.60475 * r - 0.53108 * g - 0.07367 * b, 0, 1), Math.Clamp(-0.10208 * r + 1.10813 * g - 0.00605 * b, 0, 1),
                Math.Clamp(-0.00327 * r - 0.07276 * g + 1.07602 * b, 0, 1));
            var mixed = (c + (aces - c) * 0.7).Clamp(0, 1);
            var shown = DisplayTransform.DisplayHdr(c);
            Assert.That(shown.X, Is.EqualTo(L2S(mixed.X)).Within(1e-12), $"{c}");
            Assert.That(shown.Y, Is.EqualTo(L2S(mixed.Y)).Within(1e-12), $"{c}");
            Assert.That(shown.Z, Is.EqualTo(L2S(mixed.Z)).Within(1e-12), $"{c}");
        }
        // Monotonic in brightness and finite for hostile input.
        double previous = -1;
        for (int i = 0; i <= 100; ++i) {
            double v = DisplayTransform.DisplayHdr(new Vec3(i / 20d, i / 20d, i / 20d)).Y;
            Assert.That(v, Is.GreaterThanOrEqualTo(previous - 1e-12));
            previous = v;
        }
        Assert.That(DisplayTransform.DisplayHdr(new Vec3(double.NaN, double.PositiveInfinity, -1)).IsFinite, Is.True);
        // The haze stage of an HDR frame applies that display (no table): grey 128 under a clear HDR sky differs from the legacy display.
        Assert.That(new Haze(hdr).Apply(new SKColor(128, 128, 128)), Is.Not.EqualTo(new Haze(legacy).Apply(new SKColor(128, 128, 128))));
    }

    [Test]
    public void LightAboveOneReachesTheWaterFogUnclamped() {
        // Review 04 L4: a hot sky (sunlight (2.4, 1.2, 0.3), ambient (3, 2, 0.1), sun 8 degrees) lights a white bed above 1; under 5 m of water the
        // viewer fogs that unclamped value and clamps once at the end. An oracle of that chain, against Compose.
        var hot = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(8), SunlightColor = new Vec3(2.4, 1.2, 0.3), Ambient = new Vec3(3, 2, 0.1) });
        var look = new EnvironmentLook(hot, null);
        var flat = SurfacePoint.Flat(1, 1, 15);
        var irradiance = look.Light.Irradiance(flat);
        Assert.That(irradiance.X, Is.GreaterThan(1));
        double kd = hot.WaterFogDensity, ks = WaterFog.LightScatter(hot), l = 5;
        double inScatter = Math.Pow(Math.Min(kd / (kd + ks) * (1 - Math.Pow(0.98, (kd + ks) * l)), 1), 1 / 1.7), transmittance = Math.Pow(0.98, l * kd);
        var (atten, haze) = Haze.Terms(hot);
        byte Oracle(double lit, double fog, double b) => (byte)Math.Round(L2S(Math.Clamp((lit * transmittance + S2L(fog) * inScatter) * atten + b, 0, 1)) * 255,
            MidpointRounding.AwayFromZero);
        var expected = new SKColor(Oracle(irradiance.X, hot.WaterFogColor.X, haze.X), Oracle(irradiance.Y, hot.WaterFogColor.Y, haze.Y),
            Oracle(irradiance.Z, hot.WaterFogColor.Z, haze.Z));
        var got = look.Compose(new SKColor(255, 255, 255), 5, flat);
        TestContext.Out.WriteLine($"hot white bed under 5 m: map {got}, viewer chain {expected}");
        Assert.That(Math.Abs(got.Red - expected.Red), Is.LessThanOrEqualTo(1));
        Assert.That(Math.Abs(got.Green - expected.Green), Is.LessThanOrEqualTo(1));
        Assert.That(Math.Abs(got.Blue - expected.Blue), Is.LessThanOrEqualTo(1));
        // Dry, the lit value is still stored as a byte (clamped at 1) before the haze: the remaining difference, measured and bounded here.
        byte Dry(double lit, double b) => (byte)Math.Round(L2S(Math.Clamp(lit * atten + b, 0, 1)) * 255, MidpointRounding.AwayFromZero);
        var dryExpected = new SKColor(Dry(irradiance.X, haze.X), Dry(irradiance.Y, haze.Y), Dry(irradiance.Z, haze.Z));
        var dry = look.Compose(new SKColor(255, 255, 255), null, flat);
        TestContext.Out.WriteLine($"hot white ground, dry: map {dry}, viewer chain {dryExpected}");
        Assert.That(Math.Abs(dry.Red - dryExpected.Red) + Math.Abs(dry.Green - dryExpected.Green) + Math.Abs(dry.Blue - dryExpected.Blue), Is.LessThanOrEqualTo(12));
    }

    [Test]
    public void ARendererNamesANonDefaultPathOncePerRegionAndPath() {
        var notes = new List<string>();
        var renderer = new OBBRenderer(Rendering.EnvironmentScene.Config(), null) { PathNote = notes.Add };
        var region = Guid.NewGuid();
        renderer.NotePaths(region, EnvironmentField.Uniform(EnvironmentFrame.Default));
        Assert.That(notes, Is.Empty);
        renderer.NotePaths(region, EnvironmentField.Uniform(Classic()));
        renderer.NotePaths(region, EnvironmentField.Uniform(Classic()));
        renderer.NotePaths(region, EnvironmentField.Uniform(TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 })));
        renderer.NotePaths(Guid.NewGuid(), EnvironmentField.Uniform(Classic()));
        Assert.That(notes, Has.Count.EqualTo(3));
        Assert.That(notes[0], Does.Contain("classic mode").And.Contain(region.ToString()));
        Assert.That(notes[1], Does.Contain("HDR path").And.Contain("0.5"));
    }
}
