using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.Eep;
using Anaximander.Geometry;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

/// <summary>The pure E2 (light) and E3 (haze) functions of ADR 0034 in the absolute viewer terms of ADR 0049 (no calibration to the default sky), the
/// display step, the default water and the void ocean: values, monotonicity, exemption and light accumulation.</summary>
[TestFixture]
public class LightAndHazeTests {
    private static readonly SurfacePoint Flat = SurfacePoint.Flat(128, 128, 30);
    private static double Luma(SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
    private static LightGrade Grade(EnvironmentFrame frame, params SceneLight[] lights) => new(frame, SceneLights.Create(lights));

    // ---- the default sky is lit by its own values (ADR 0049)

    /// <summary>The viewer's deferred chain for a legacy diffuse surface under a sky with probe ambiance 0, written out independently of
    /// <see cref="SkyLight"/>: <c>amblit</c> = luminance(srgb_to_linear(pow(tmpAmbient, 0.9) * 0.57 * ambientLighting)), <c>sunlit</c> =
    /// srgb_to_linear(normalized sunlight * exp(-light_atten / L.z)), irradiance = amblit + min(n . L, lit) * sunlit.</summary>
    private static Vec3 ViewerIrradiance(EnvironmentFrame frame, Vec3 normal, double lit = 1) {
        var light = frame.LightDirection;
        var c = frame.SunlightColor;
        double max = Math.Max(c.X, Math.Max(c.Y, c.Z));
        if (max > 1) c = new Vec3(c.X / max, c.Y / max, c.Z / max);
        if (!frame.SunUp && !frame.MoonUp) c = default;
        double Atten(double blue) => (blue + 0.25 * frame.HazeDensity) * frame.DensityMultiplier * frame.MaxY;
        double z = Math.Max(light.Z, 1e-6);
        var sunlit = new Vec3(WaterFog.SrgbToLinear(c.X * Math.Exp(-Atten(frame.BlueDensity.X) / z)),
            WaterFog.SrgbToLinear(c.Y * Math.Exp(-Atten(frame.BlueDensity.Y) / z)), WaterFog.SrgbToLinear(c.Z * Math.Exp(-Atten(frame.BlueDensity.Z) / z)));
        double half = 0.5 * Math.Min(Math.Abs(normal.Dot(light)), 1), facing = 1 - half * half;
        double Amb(double a) => WaterFog.SrgbToLinear(Math.Pow(a + (1 - a) * frame.CloudShadow * 0.5, 0.9) * 0.57 * facing);
        double ambient = 0.2126 * Amb(frame.Ambient.X) + 0.7152 * Amb(frame.Ambient.Y) + 0.0722 * Amb(frame.Ambient.Z);
        double direct = Math.Min(Math.Clamp(normal.Dot(light), 0, 1), lit);
        return new Vec3(ambient + sunlit.X * direct, ambient + sunlit.Y * direct, ambient + sunlit.Z * direct);
    }

    [Test]
    public void TheDefaultSkyLightsFlatGroundByItsOwnSunAndAmbientWithNoNormalization() {
        var flat = new SkyLight(EnvironmentFrame.Default).Irradiance(SurfacePoint.Up);
        var expected = ViewerIrradiance(EnvironmentFrame.Default, SurfacePoint.Up);
        Assert.That(flat.X, Is.EqualTo(expected.X).Within(1e-12));
        Assert.That(flat.Y, Is.EqualTo(expected.Y).Within(1e-12));
        Assert.That(flat.Z, Is.EqualTo(expected.Z).Within(1e-12));
        // Halcyon's midday (sun 73.3 degrees, sunlight 0.95/0.94/0.9 through the default air): about 0.82, 0.66, 0.48 of a white surface's
        // linear light, warm and below one. Pinned from an independent re-implementation of the same chain (ADR 0049).
        Assert.That(flat.X, Is.EqualTo(0.8187).Within(5e-4));
        Assert.That(flat.Y, Is.EqualTo(0.6569).Within(5e-4));
        Assert.That(flat.Z, Is.EqualTo(0.4837).Within(5e-4));
        var grade = Grade(EnvironmentFrame.Default);
        Assert.That(grade.Shade(new SKColor(255, 255, 255), Flat), Is.EqualTo(new SKColor(233, 212, 185)));
        Assert.That(grade.Shade(new SKColor(128, 128, 128, 77), Flat), Is.EqualTo(new SKColor(117, 105, 91, 77)));
        Assert.That(grade.Shade(new SKColor(0, 0, 0), Flat), Is.EqualTo(new SKColor(0, 0, 0)));
        Assert.That(grade.CastsShadows, Is.True);
        // And the default sky hazes and displays like any other: black ground is lifted by the default haze, white is dimmed by its transmittance.
        var haze = new Haze(EnvironmentFrame.Default);
        Assert.That(haze.Apply(new SKColor(0, 0, 0)), Is.EqualTo(new SKColor(7, 11, 21)));
        Assert.That(haze.Apply(new SKColor(233, 212, 185)), Is.EqualTo(new SKColor(229, 209, 183)));
    }

    [Test]
    public void TheIrradianceIsTheViewersChainForAnyFrameNormalAndShadow() {
        var frames = new[] {
            EnvironmentFrame.Default, TestFrames.Moonlit(), TestFrames.PitchBlack(), TestFrames.DenseFog(),
            TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(8), SunlightColor = new Vec3(2.4, 1.2, 0.3), Ambient = new Vec3(3, 2, 0.1) }),
            TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(35, 200), CloudShadow = 1, Ambient = default }),
        };
        var rng = new Random(5);
        foreach (var frame in frames) {
            var sky = new SkyLight(frame);
            for (int i = 0; i < 50; ++i) {
                var n = new Vec3(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1).Normalized();
                double shadow = rng.NextDouble();
                var got = sky.Irradiance(n, shadow);
                var want = ViewerIrradiance(frame, n, 1 - shadow);
                Assert.That(got.X, Is.EqualTo(want.X).Within(1e-12));
                Assert.That(got.Y, Is.EqualTo(want.Y).Within(1e-12));
                Assert.That(got.Z, Is.EqualTo(want.Z).Within(1e-12));
                Assert.That(got.IsFinite, Is.True);
            }
        }
    }

    [Test]
    public void SunlightAboveOneIsScaledToAMaximumOfOneAsTheViewerHandsItToItsShaders() {
        var bright = Grade(TestFrames.Fixed(s => s with { SunlightColor = new Vec3(3, 1.5, 0.75) }));
        var unit = Grade(TestFrames.Fixed(s => s with { SunlightColor = new Vec3(1, 0.5, 0.25) }));
        Assert.That(bright.Sky.LightColor, Is.EqualTo(new Vec3(1, 0.5, 0.25)));
        var color = new SKColor(180, 160, 140);
        Assert.That(bright.Shade(color, Flat), Is.EqualTo(unit.Shade(color, Flat)));
        Assert.That(SkyLight.BodyLightColor(new Vec3(0.5, 0.2, 0.1)), Is.EqualTo(new Vec3(0.5, 0.2, 0.1)));
    }

    [Test]
    public void TheDefaultFrameShadesSlopesAndShadowsLikeAnyOther() {
        var grade = Grade(EnvironmentFrame.Default);
        var color = new SKColor(90, 120, 40);
        var light = EnvironmentFrame.Default.LightDirection;
        double horizontal = Math.Sqrt(light.X * light.X + light.Y * light.Y);
        // A slope that faces the sun squarely is brighter than flat ground, one that faces away is darker, and a shadow darkens flat ground.
        double tilt = Math.Acos(light.Z);
        var facing = new Vec3(light.X / horizontal * Math.Sin(tilt), light.Y / horizontal * Math.Sin(tilt), Math.Cos(tilt));
        var away = new Vec3(-facing.X, -facing.Y, facing.Z);
        var flat = grade.Irradiance(Flat);
        Assert.That(grade.Irradiance(new SurfacePoint(100, 100, 30, facing, false)).X, Is.GreaterThan(flat.X));
        Assert.That(grade.Irradiance(new SurfacePoint(100, 100, 30, away, false)).X, Is.LessThan(flat.X));
        Assert.That(Luma(grade.Shade(color, new SurfacePoint(100, 100, 30, away, false))), Is.LessThan(Luma(grade.Shade(color, Flat))));
        Assert.That(Luma(grade.Shade(color, new SurfacePoint(100, 100, 30, SurfacePoint.Up, false, 1))), Is.LessThan(Luma(grade.Shade(color, Flat))));
    }

    [Test]
    public void FlatGroundAtTheDefaultSunElevationIsLitAsInTheDefaultWhateverTheAzimuth() {
        var frame = TestFrames.DefaultElevationOtherAzimuth();
        Assert.That(frame.IsDefault, Is.False);
        var grade = Grade(frame);
        var reference = Grade(EnvironmentFrame.Default);
        var a = grade.Irradiance(Flat); var b = reference.Irradiance(Flat);
        Assert.That(a.X, Is.EqualTo(b.X).Within(1e-9));
        Assert.That(a.Y, Is.EqualTo(b.Y).Within(1e-9));
        Assert.That(a.Z, Is.EqualTo(b.Z).Within(1e-9));
    }

    [Test]
    public void SrgbRoundTripIsTheIdentityOnEveryByte() {
        for (int v = 0; v < 256; ++v)
            Assert.That(Math.Round(WaterFog.LinearToSrgb(WaterFog.SrgbToLinear(v / 255d)) * 255), Is.EqualTo(v));
    }

    [Test]
    public void FramesThatDifferOnlyInWaterOrInHazeFieldsOutsideTheSunsPathLightLikeTheDefault() {
        foreach (var frame in new[] {
                TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.5, 0.1, 0.1), 9)),
                TestFrames.Edited(sky => sky with { HazeHorizon = 2.5, DistanceMultiplier = 40, BlueHorizon = new Vec3(0.9, 0.2, 0.2) }) }) {
            Assert.That(frame.IsDefault, Is.False);
            // The lighting inputs are the default's, so the grade is the default's grade: flat ground, a hill and a lamp light exactly as there.
            var hill = new SurfacePoint(100, 100, 30, new Vec3(0.6, 0, 0.8), false);
            var surface = new SKColor(90, 120, 40);
            Assert.That(Grade(frame).Shade(surface, Flat), Is.EqualTo(Grade(EnvironmentFrame.Default).Shade(surface, Flat)));
            Assert.That(Grade(frame).Shade(surface, hill), Is.EqualTo(Grade(EnvironmentFrame.Default).Shade(surface, hill)));
            Assert.That(Grade(frame).Shade(surface, hill), Is.Not.EqualTo(surface));
            var lamp = new SceneLight(100, 100, 40, new Vec3(1, 1, 1), 20, 0.4);
            Assert.That(Grade(frame, lamp).Shade(surface, hill), Is.EqualTo(Grade(EnvironmentFrame.Default, lamp).Shade(surface, hill)));
            Assert.That(Luma(Grade(frame, lamp).Shade(surface, hill)), Is.GreaterThan(Luma(Grade(frame).Shade(surface, hill))));
        }
        // Haze that differs and light that does not: a different haze.
        var hazy = new Haze(TestFrames.Edited(sky => sky with { HazeHorizon = 2.5, DistanceMultiplier = 40 }));
        var standard = new Haze(EnvironmentFrame.Default);
        Assert.That(hazy.Scale != standard.Scale || hazy.Offset != standard.Offset, Is.True);
        // Water that differs and haze that does not: the default's haze, exactly.
        var water = new Haze(TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.5, 0.1, 0.1), 9)));
        Assert.That(water.Scale, Is.EqualTo(standard.Scale));
        Assert.That(water.Offset, Is.EqualTo(standard.Offset));
    }

    [Test]
    public void TheSunsAtmosphericPathAlsoCountsAsLighting() {
        // blue_density, haze_density, density_multiplier and max_y attenuate the sun in the viewer, so they are lighting inputs too.
        var standard = Grade(EnvironmentFrame.Default).Irradiance(Flat);
        foreach (var frame in new[] {
                TestFrames.Edited(sky => sky with { HazeDensity = 3 }), TestFrames.Edited(sky => sky with { DensityMultiplier = 0.01 }),
                TestFrames.Edited(sky => sky with { MaxY = 800 }), TestFrames.Edited(sky => sky with { BlueDensity = new Vec3(1, 1, 1) }) })
            Assert.That(Grade(frame).Irradiance(Flat), Is.Not.EqualTo(standard));
    }

    // ---- E2 light

    [Test]
    public void ASlopeFacingTheSunIsBrighterThanFlatGroundAndOneFacingAwayIsDarker() {
        var frame = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Sun(25) }); // The sun in the east.
        var grade = Grade(frame);
        var surface = new SKColor(120, 140, 90);
        static SurfacePoint Tilted(double degrees, double towardEast) {
            double t = degrees * Math.PI / 180;
            return new SurfacePoint(100, 100, 30, new Vec3(Math.Sin(t) * towardEast, 0, Math.Cos(t)), false);
        }
        double facing = Luma(grade.Shade(surface, Tilted(30, 1))), flat = Luma(grade.Shade(surface, Flat)), away = Luma(grade.Shade(surface, Tilted(30, -1)));
        Assert.That(facing, Is.GreaterThan(flat));
        Assert.That(flat, Is.GreaterThan(away));
        Assert.That(away, Is.GreaterThan(0)); // The ambient light is left.
        // A face turned fully from the sun gets only the ambient light; the viewer's ambientLighting takes a little more of it the more squarely
        // the face looks along the light's line, so it is not the same on every such face.
        foreach (double degrees in new[] { 80, 85 }) {
            var turned = Tilted(degrees, -1);
            double ambient = grade.Sky.AmbientIrradiance(turned.Normal);
            Assert.That(grade.Irradiance(turned), Is.EqualTo(new Vec3(ambient, ambient, ambient)));
        }
    }

    [Test]
    public void DarkeningIsMonotonicAsTheSunSinksAndTheMoonLightsWithTheSunlightColour() {
        double previous = double.PositiveInfinity;
        foreach (double elevation in new[] { 85, 70, 55, 40, 25, 12, 6, 3, 1, 0.2, -5, -40 }) {
            var frame = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Sun(elevation), MoonRotation = TestFrames.Sun(-60) });
            double luma = Luma(Grade(frame).Shade(new SKColor(200, 200, 200), Flat));
            Assert.That(luma, Is.LessThanOrEqualTo(previous + 1e-9), $"sun at {elevation}");
            previous = luma;
        }
        // The viewer's deferred shaders light by the moon with the sky's sunlight colour (getMoonlightColor returns it) and never read
        // moon_brightness, so the moon brightness does not change a surface; a lower moon or a darker sunlight colour does.
        var moonlit = Grade(TestFrames.Moonlit(0.5)).Shade(new SKColor(200, 200, 200), Flat);
        foreach (double brightness in new[] { 0, 0.1, 0.25, 0.75, 1 })
            Assert.That(Grade(TestFrames.Moonlit(brightness)).Shade(new SKColor(200, 200, 200), Flat), Is.EqualTo(moonlit), $"moon {brightness}");
        Assert.That(Luma(moonlit), Is.GreaterThan(Luma(Grade(TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Sun(-40), MoonRotation = TestFrames.Sun(10),
            SunlightColor = new Vec3(0.4, 0.45, 0.7), Ambient = new Vec3(0.02, 0.025, 0.05), CloudShadow = 0 })).Shade(new SKColor(200, 200, 200), Flat))));
        // Darker sunlight and darker ambient darken, brighter ones lighten.
        var dayColor = new SKColor(150, 150, 150);
        double Day(Func<SkySettings, SkySettings> sky) => Luma(Grade(TestFrames.Fixed(sky)).Shade(dayColor, Flat));
        Assert.That(Day(s => s with { SunlightColor = s.SunlightColor * 0.5 }), Is.LessThan(Day(s => s)));
        Assert.That(Day(s => s with { Ambient = s.Ambient * 0.5 }), Is.LessThan(Day(s => s)));
        // The sky's gamma is not a light: the viewer applies it to the finished picture (DisplayTransform).
        Assert.That(Day(s => s with { Gamma = 0.5 }), Is.EqualTo(Day(s => s)));
        var dim = new Haze(TestFrames.Fixed(s => s with { Gamma = 0.5 })).Apply(new SKColor(150, 150, 150));
        var plain = new Haze(TestFrames.Fixed(s => s)).Apply(new SKColor(150, 150, 150));
        Assert.That(Luma(dim), Is.LessThan(Luma(plain)));
    }

    [Test]
    public void PitchBlackNightIsBlackAndEmissiveSurfacesKeepTheirColour() {
        var frame = TestFrames.PitchBlack();
        var grade = Grade(frame);
        var color = new SKColor(200, 180, 60, 255);
        Assert.That(grade.Shade(color, Flat), Is.EqualTo(new SKColor(0, 0, 0, 255)));
        Assert.That(grade.Shade(color, SurfacePoint.Flat(128, 128, 30, emissive: true)), Is.EqualTo(color));
        // Lights do not touch an emissive surface either, and brighten an ordinary one.
        var lit = Grade(frame, new SceneLight(128, 128, 32, new Vec3(1, 1, 1), 20, 0.4));
        Assert.That(lit.Shade(color, SurfacePoint.Flat(128, 128, 30, emissive: true)), Is.EqualTo(color));
        Assert.That(Luma(lit.Shade(color, Flat)), Is.GreaterThan(30));
    }

    [Test]
    public void GradeKeepsAlphaIsDeterministicAndStaysInRangeForAnyInput() {
        var rng = new Random(7);
        var frames = new[] { TestFrames.PitchBlack(), TestFrames.Moonlit(), TestFrames.DenseFog(), TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(3) }) };
        foreach (var frame in frames) {
            var grade = Grade(frame, new SceneLight(50, 60, 20, new Vec3(0.9, 0.7, 0.2), 15, 0.3));
            var haze = new Haze(frame);
            for (int i = 0; i < 400; ++i) {
                var color = new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
                var n = new Vec3(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble()).Normalized();
                var point = new SurfacePoint(rng.NextDouble() * 256, rng.NextDouble() * 256, rng.NextDouble() * 100, n, false);
                var shaded = grade.Shade(color, point);
                Assert.That(shaded.Alpha, Is.EqualTo(color.Alpha));
                Assert.That(grade.Shade(color, point), Is.EqualTo(shaded));
                var hazy = haze.Apply(shaded);
                Assert.That(hazy.Alpha, Is.EqualTo(color.Alpha));
            }
        }
    }

    [Test]
    public void ChannelOrderOfTheColourIsKept() {
        var grade = Grade(TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(45) }));
        var shaded = grade.Shade(new SKColor(250, 100, 20), Flat);
        Assert.That(shaded.Red, Is.GreaterThan(shaded.Green));
        Assert.That(shaded.Green, Is.GreaterThan(shaded.Blue));
    }

    [Test]
    public void TheLowSunIsDimmerAndRedderThanTheHighSun() {
        var highFrame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(70) });
        var lowFrame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(5) });
        var white = new SKColor(200, 200, 200);
        Assert.That(Luma(Grade(lowFrame).Shade(white, Flat)), Is.LessThan(Luma(Grade(highFrame).Shade(white, Flat))));
        // The atmosphere removes blue from low sunlight faster than red, so the direct light reddens (the sky's ambient light does not).
        var high = new SkyLight(highFrame).Direct; var low = new SkyLight(lowFrame).Direct;
        Assert.That(low.X / low.Z, Is.GreaterThan(high.X / high.Z));
        Assert.That(low.X, Is.LessThan(high.X));
    }

    // ---- lights

    private static SceneLight Light(double x, double y, double z, double r = 1, double g = 1, double b = 1, double radius = 10, double falloff = 0.75) =>
        SceneLight.From(x, y, z, new PrimLightParams((float)r, (float)g, (float)b, 1f, (float)radius, 0f, (float)falloff));

    [Test]
    public void ALightFollowsTheViewersRadiusAndFalloffSemantics() {
        var light = Light(100, 100, 30, radius: 10, falloff: 1); // Viewer size 15 m, falloff 0.5.
        Assert.That(light.Size, Is.EqualTo(15));
        Assert.That(light.Falloff, Is.EqualTo(0.5));
        Assert.That(light.Attenuation(0), Is.EqualTo(2 * Math.Pow(1 - 0.5 / 1.5, 2)).Within(1e-12));
        Assert.That(light.Attenuation(15), Is.EqualTo(0));
        Assert.That(light.Attenuation(15.0001), Is.EqualTo(0));
        Assert.That(light.Attenuation(1e9), Is.EqualTo(0));
        double last = double.PositiveInfinity;
        for (double d = 0; d < 15; d += 0.5) { Assert.That(light.Attenuation(d), Is.LessThanOrEqualTo(last)); last = light.Attenuation(d); }
        // Higher falloff drops faster; the parameter's cutoff does not enter.
        Assert.That(Light(0, 0, 0, falloff: 2).Attenuation(7), Is.LessThan(Light(0, 0, 0, falloff: 0).Attenuation(7)));
        Assert.That(SceneLight.From(1, 2, 3, new PrimLightParams(1, 1, 1, 1, 5, 0, 1)), Is.EqualTo(SceneLight.From(1, 2, 3, new PrimLightParams(1, 1, 1, 1, 5, 150, 1))));
        // Intensity scales the colour.
        Assert.That(SceneLight.From(0, 0, 0, new PrimLightParams(1, 0.5f, 0, 0.5f, 5, 0, 1)).Color, Is.EqualTo(new Vec3(0.5, 0.25, 0)));
    }

    [Test]
    public void LightsAddAndFacingMatters() {
        var a = Light(100, 100, 35, 1, 0, 0);
        var b = Light(104, 100, 35, 0, 0, 1);
        var both = SceneLights.Create(new[] { a, b });
        var single = SceneLights.Create(new[] { a });
        var other = SceneLights.Create(new[] { b });
        var up = SurfacePoint.Up;
        var sum = single.Irradiance(102, 100, 30, up) + other.Irradiance(102, 100, 30, up);
        var together = both.Irradiance(102, 100, 30, up);
        Assert.That(together.X, Is.EqualTo(sum.X).Within(1e-12));
        Assert.That(together.Z, Is.EqualTo(sum.Z).Within(1e-12));
        Assert.That(together.Y, Is.EqualTo(0));
        // A surface turned away from the light gets none of it; one under the light gets the most.
        Assert.That(single.Irradiance(100, 100, 30, new Vec3(0, 0, -1)), Is.EqualTo(new Vec3(0, 0, 0)));
        Assert.That(single.Irradiance(100, 100, 30, up).X, Is.GreaterThan(single.Irradiance(108, 100, 30, up).X));
        // Nothing beyond the light's reach.
        Assert.That(single.Irradiance(100 + 16, 100, 30, up), Is.EqualTo(new Vec3(0, 0, 0)));
        Assert.That(SceneLights.None.Irradiance(1, 1, 1, up), Is.EqualTo(new Vec3(0, 0, 0)));
    }

    [Test]
    public void LightAccumulationIsOrderIndependentAndRepeatable() {
        var rng = new Random(11);
        var lights = Enumerable.Range(0, 60).Select(_ => Light(rng.NextDouble() * 256, rng.NextDouble() * 256, rng.NextDouble() * 60,
            rng.NextDouble(), rng.NextDouble(), rng.NextDouble(), 1 + rng.NextDouble() * 19, rng.NextDouble() * 2)).ToList();
        var reference = SceneLights.Create(lights);
        for (int round = 0; round < 5; ++round) {
            var shuffled = lights.OrderBy(_ => rng.Next()).ToList();
            var other = SceneLights.Create(shuffled);
            Assert.That(other.Lights, Is.EqualTo(reference.Lights));
            for (int i = 0; i < 200; ++i) {
                double x = rng.NextDouble() * 256, y = rng.NextDouble() * 256, z = rng.NextDouble() * 80;
                var n = new Vec3(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, 1).Normalized();
                // Bit-identical, not merely close.
                Assert.That(other.Irradiance(x, y, z, n), Is.EqualTo(reference.Irradiance(x, y, z, n)));
            }
        }
    }

    [Test]
    public void TheLightCountIsBoundedKeepingTheBrightestWhateverTheInputOrder() {
        // 300 white lights of growing size; the brightest 128 are the largest radii.
        var offered = Enumerable.Range(0, 300).Select(i => Light(10 + i % 200, 20 + (i * 7) % 200, 30, radius: 1 + (i % 20) * 0.95)).ToList();
        var kept = SceneLights.Create(offered);
        Assert.That(kept.Count, Is.EqualTo(SceneLights.MaxLights));
        Assert.That(kept.Dropped, Is.EqualTo(300 - SceneLights.MaxLights));
        Assert.That(SceneLights.Create(Enumerable.Reverse(offered)).Lights, Is.EqualTo(kept.Lights));
        double weakestKept = kept.Lights.Min(l => l.Power);
        var strongestDropped = offered.Except(kept.Lights).Max(l => l.Power);
        Assert.That(weakestKept, Is.GreaterThanOrEqualTo(strongestDropped));
    }

    [Test]
    public void UnusableAndUnreachableLightsAreDroppedWithoutTakingASlot() {
        var good = Light(50, 50, 20);
        var offered = new[] {
            good,
            new SceneLight(double.NaN, 0, 0, new Vec3(1, 1, 1), 5, 0.1),             // Not finite.
            new SceneLight(10, 10, 10, new Vec3(0, 0, 0), 5, 0.1),                   // Black.
            new SceneLight(10, 10, 10, new Vec3(1, 1, 1), 0, 0.1),                   // No radius.
            new SceneLight(10, 10, 10, new Vec3(-1, 1, 1), 5, 0.1),                  // Negative colour.
            new SceneLight(10, 10, 10, new Vec3(1, 1, double.PositiveInfinity), 5, 0.1),
            Light(-100, 50, 20), Light(400, 50, 20), Light(50, 500, 20),            // Out of the region's reach.
        };
        var kept = SceneLights.Create(offered);
        Assert.That(kept.Lights, Is.EqualTo(new[] { good }));
        Assert.That(kept.Dropped, Is.EqualTo(offered.Length - 1));
        Assert.That(SceneLights.Create(Array.Empty<SceneLight>()), Is.SameAs(SceneLights.None));
        // A light just outside an edge still reaches in.
        Assert.That(SceneLights.Create(new[] { Light(-5, 100, 20) }).Count, Is.EqualTo(1));
    }

    [Test]
    public void ThePrimLightColourBytesAreLinearAndMultipliedByTheIntensityAsTheViewerDoes() {
        var light = SceneLight.From(0, 0, 0, new PrimLightParams(200 / 255f, 100 / 255f, 0, 128 / 255f, 10, 0, 0.75f));
        Assert.That(light.Color.X, Is.EqualTo(200 / 255d * (128 / 255d)).Within(1e-6));
        Assert.That(light.Color.Y, Is.EqualTo(100 / 255d * (128 / 255d)).Within(1e-6));
    }

    // ---- E3 haze

    [Test]
    public void DenseFogGreysTheWholePictureOutToTheHazeColour() {
        var frame = TestFrames.DenseFog();
        var haze = new Haze(frame);
        Assert.That(haze.Scale, Is.LessThan(1e-6));
        var black = haze.Apply(new SKColor(0, 0, 0)); var white = haze.Apply(new SKColor(255, 255, 255)); var red = haze.Apply(new SKColor(255, 0, 0));
        Assert.That(black, Is.EqualTo(white));
        Assert.That(black, Is.EqualTo(red));
        Assert.That(Luma(black), Is.GreaterThan(60)); // Fog is light, not black, in a bright sky.
        // The hue of the fog follows the sky's colours, not the surface.
        Assert.That(black.Blue, Is.GreaterThanOrEqualTo(black.Red));
    }

    [Test]
    public void ThickerAirMovesEveryColourMonotonicallyTowardTheHazeColour() {
        double scale = double.PositiveInfinity, contrast = double.PositiveInfinity;
        foreach (double multiplier in new[] { 0.0002, 0.0005, 0.001, 0.002, 0.004, 0.01, 0.05 }) {
            var haze = new Haze(TestFrames.Edited(sky => sky with { HazeDensity = 2, DensityMultiplier = multiplier, DistanceMultiplier = 1.5, HazeHorizon = 0.6 }));
            Assert.That(haze.Scale, Is.LessThan(scale), $"multiplier {multiplier}");
            // Thicker air greys the picture: the gap between a white and a black surface only closes.
            double gap = Luma(haze.Apply(new SKColor(255, 255, 255))) - Luma(haze.Apply(new SKColor(0, 0, 0)));
            Assert.That(gap, Is.LessThanOrEqualTo(contrast + 1e-9), $"multiplier {multiplier}");
            scale = haze.Scale; contrast = gap;
        }
        Assert.That(contrast, Is.LessThan(2));
    }

    [Test]
    public void TheDefaultSkyHazesFromTheSameNominalCameraAsAnyOtherAndTheHazeIsContinuous() {
        // ADR 0049: no calibration against the default and no identity for it. The default's haze is its own transmittance and colour.
        var standard = new Haze(EnvironmentFrame.Default);
        var (atten, color) = Haze.Terms(EnvironmentFrame.Default);
        Assert.That(standard.Scale, Is.EqualTo(atten));
        Assert.That(standard.Offset, Is.EqualTo(color));
        Assert.That(standard.Scale, Is.LessThan(1).And.GreaterThan(0.9));
        Assert.That(standard.Apply(new SKColor(0, 0, 0)), Is.Not.EqualTo(new SKColor(0, 0, 0)));
        // A frame whose haze is a hair off the default's changes a hazed pixel by at most a unit or so; thinner air lets more through, never more than all.
        var near = new Haze(TestFrames.Edited(sky => sky with { HazeHorizon = EnvironmentFrame.Default.HazeHorizon + 0.002 }));
        foreach (var c in new[] { new SKColor(0, 0, 0), new SKColor(128, 128, 128), new SKColor(255, 255, 255), new SKColor(200, 30, 60) }) {
            SKColor a = near.Apply(c), b = standard.Apply(c);
            Assert.That(Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue), Is.LessThanOrEqualTo(3));
        }
        var thin = new Haze(TestFrames.Edited(sky => sky with { DensityMultiplier = 0.00001 }));
        Assert.That(thin.Scale, Is.GreaterThan(standard.Scale).And.LessThanOrEqualTo(1));
    }

    [Test]
    public void TheHazeCameraIsClampedToMaxYAndMissingAirMeansNoHaze() {
        double Scale(double maxY) => new Haze(TestFrames.Edited(sky => sky with { MaxY = maxY, HazeDensity = 3, DensityMultiplier = 0.01 })).Scale;
        Assert.That(Scale(256), Is.EqualTo(Scale(5000)).Within(1e-12)); // Beyond the nominal 256 m the height is the nominal one.
        Assert.That(Scale(100), Is.GreaterThan(Scale(256)));
        Assert.That(Scale(0), Is.GreaterThan(Scale(100)));
        Assert.That(Haze.NominalCameraHeight, Is.EqualTo(256));
    }

    [Test]
    public void HazeTouchesEmissiveSurfacesToo() {
        var frame = TestFrames.DenseFog();
        var look = new EnvironmentLook(frame, SceneLights.None);
        var composed = look.Compose(new SKColor(255, 255, 255), null, SurfacePoint.Flat(1, 1, 1, emissive: true));
        Assert.That(composed, Is.EqualTo(look.Haze.Apply(new SKColor(255, 255, 255))));
        Assert.That(composed, Is.Not.EqualTo(new SKColor(255, 255, 255)));
    }

    // ---- composition

    [Test]
    public void ComposeIsLightThenWaterFogThenHazeSoWaterKeepsItsFogColourAtNight() {
        var night = TestFrames.PitchBlack();
        var look = new EnvironmentLook(night, SceneLights.None);
        var bed = new SKColor(200, 190, 150);
        // Deep water: the (black, unlit) bed is gone and what is left is the water's fog colour, exactly as without any night.
        var deep = look.Compose(bed, 400, SurfacePoint.Flat(10, 10, -380));
        Assert.That(deep, Is.EqualTo(look.Haze.Apply(WaterFog.Shade(new SKColor(0, 0, 0), 400, night))));
        Assert.That(deep.Green, Is.GreaterThan(0));
        // Shallow water at night is the fog colour over a black bed, not a darkened fog.
        Assert.That(WaterFog.Shade(new SKColor(0, 0, 0), 400, night).Green, Is.GreaterThan(20));
        // The same chain with the order of the stages written out.
        var day = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(60) });
        var dayLook = new EnvironmentLook(day, SceneLights.None);
        var point = new SurfacePoint(40, 50, 5, new Vec3(0.2, 0.1, 0.9).Normalized(), false);
        var expected = dayLook.Haze.Apply(WaterFog.Shade(dayLook.Light.Shade(bed, point), 7, day));
        Assert.That(dayLook.Compose(bed, 7, point), Is.EqualTo(expected));
        Assert.That(dayLook.Compose(bed, null, point), Is.EqualTo(dayLook.Haze.Apply(dayLook.Light.Shade(bed, point))));
    }

    [Test]
    public void WaterOnlyFramesComposeLikeTheDefaultOnDryGroundAndFogWithTheirOwnWater() {
        var frame = TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.3, 0.1, 0.1), 5));
        var look = new EnvironmentLook(frame, SceneLights.None);
        var standard = new EnvironmentLook(EnvironmentFrame.Default, SceneLights.None);
        var surface = new SKColor(120, 200, 50, 255);
        Assert.That(look.Compose(surface, null, Flat), Is.EqualTo(standard.Compose(surface, null, Flat)));
        Assert.That(look.Compose(surface, 6, Flat), Is.EqualTo(look.Haze.Apply(WaterFog.Encode(WaterFog.ShadeLinear(look.Light.ShadeLinear(surface, Flat), 6, frame), 255))));
        Assert.That(look.Compose(surface, 6, Flat), Is.Not.EqualTo(standard.Compose(surface, 6, Flat)));
    }

    [Test]
    public void TheDefaultWaterIsFoggedByTheDefaultWaterSettingsWithNoPalette() {
        // ADR 0049: the default frame's water is E1's fog of its own (Halcyon calm water: colour 0.03/0.18/0.28, density 2), so a shallow bed
        // shows through and deeper water tends to the bottomless colour; there is no beach colour.
        var frame = EnvironmentFrame.Default;
        Assert.That(frame.WaterFogColor, Is.EqualTo(new Vec3(0.03, 0.18, 0.28)));
        Assert.That(frame.WaterFogDensity, Is.EqualTo(2));
        var sand = new SKColor(200, 180, 130);
        var shallow = WaterFog.Shade(sand, 0.5, frame);
        var deeper = WaterFog.Shade(sand, 10, frame);
        var deepest = WaterFog.Shade(sand, 2000, frame);
        Assert.That(Luma(shallow), Is.GreaterThan(Luma(deeper)));
        Assert.That(Luma(deeper), Is.GreaterThan(Luma(deepest)));
        Assert.That(deepest, Is.EqualTo(WaterFog.Deep(frame)));
        Assert.That(WaterFog.Deep(frame), Is.EqualTo(new SKColor(4, 33, 53)));
        // Whatever lies beneath, deep enough water is the same colour.
        Assert.That(WaterFog.Shade(new SKColor(0, 0, 0), 2000, frame), Is.EqualTo(WaterFog.Deep(frame)));
        Assert.That(WaterFog.Shade(new SKColor(255, 255, 255), 2000, frame), Is.EqualTo(WaterFog.Deep(frame)));
    }

    [Test]
    public void TheVoidOceanIsBottomlessDefaultWaterHazedAndDisplayedByTheDefaultSky() {
        var frame = EnvironmentFrame.Default;
        var ocean = EnvironmentLook.VoidOcean(frame);
        // ADR 0050: under a flat water surface (the viewer's fresnel, sky and glitter for flat water seen straight down).
        Assert.That(ocean, Is.EqualTo(new Haze(frame).Apply(WaterSurface.FlatOver(WaterFog.Deep(frame), frame))));
        var look = new EnvironmentLook(frame, SceneLights.None);
        var bottomless = WaterFog.Shade(look.Light.Shade(new SKColor(255, 0, 0), SurfacePoint.Flat(1, 1, -4980)), 5000, frame);
        Assert.That(bottomless, Is.EqualTo(WaterFog.Deep(frame)));
        Assert.That(ocean, Is.EqualTo(new SKColor(28, 42, 60)));
        Assert.That(ocean, Is.Not.EqualTo(new Haze(frame).Apply(WaterFog.Deep(frame))), "E6's surface-less (11, 36, 58) is gone");
        Assert.That(ocean.Alpha, Is.EqualTo(255));
        // Another environment's ocean differs: a custom region meets the void ocean at a hard seam.
        Assert.That(EnvironmentLook.VoidOcean(TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.5, 0.1, 0.1), 9))), Is.Not.EqualTo(ocean));
    }

    // ---- the display step: no exposure, no tonemap, the sky's legacy gamma (ADR 0049)

    [Test]
    public void TheDisplayStepIsTheClampedSrgbEncodingAtGammaOne() {
        Assert.That(DisplayTransform.Exposure, Is.EqualTo(1));
        foreach (double linear in new[] { 0, 1e-6, 0.001, 0.0031308, 0.01, 0.18, 0.5, 0.9, 1 })
            Assert.That(DisplayTransform.Display(linear, 1), Is.EqualTo(WaterFog.LinearToSrgb(linear)).Within(1e-15), $"{linear}");
        // No tonemap: values above one clip to white rather than rolling off, and black stays black.
        foreach (double bright in new[] { 1.0001, 2, 10, 1e6, double.PositiveInfinity }) {
            Assert.That(DisplayTransform.Display(bright, 1), Is.EqualTo(DisplayTransform.Display(1, 1)));
            Assert.That(DisplayTransform.DisplayByte(bright, 1), Is.EqualTo(255));
        }
        foreach (double dark in new[] { 0, -0.5, double.NegativeInfinity, double.NaN }) Assert.That(DisplayTransform.Display(dark, 1), Is.EqualTo(0));
        for (int v = 0; v < 256; ++v) Assert.That(DisplayTransform.DisplayByte(WaterFog.SrgbToLinear(v / 255d), 1), Is.EqualTo(v));
    }

    [Test]
    public void TheLegacyGammaIsMonotonicFiniteAndFollowsTheViewersFormula() {
        foreach (double gamma in new[] { 0, 0.2, 0.5, 1, 1.7, 3, 20, double.NaN, double.PositiveInfinity }) {
            double previous = -1;
            for (int i = 0; i <= 200; ++i) {
                double linear = i / 100d - 0.5;
                double shown = DisplayTransform.Display(linear, gamma);
                Assert.That(double.IsFinite(shown) && shown >= 0 && shown <= 1, Is.True, $"gamma {gamma} at {linear}");
                Assert.That(shown, Is.GreaterThanOrEqualTo(previous), $"gamma {gamma} at {linear}");
                previous = shown;
            }
        }
        // 1 - (1 - c)^gamma on the encoded value: gamma below one darkens, above one brightens.
        double c = WaterFog.LinearToSrgb(0.2);
        Assert.That(DisplayTransform.Display(0.2, 0.5), Is.EqualTo(1 - Math.Pow(1 - c, 0.5)).Within(1e-15));
        Assert.That(DisplayTransform.Display(0.2, 2), Is.EqualTo(1 - Math.Pow(1 - c, 2)).Within(1e-15));
        Assert.That(DisplayTransform.Display(0.2, 0.5), Is.LessThan(c));
        Assert.That(DisplayTransform.Display(0.2, 2), Is.GreaterThan(c));
    }

    [Test]
    public void TheWholeChainIsMonotonicAndFiniteFromNightToVeryBrightSkies() {
        var white = new SKColor(255, 255, 255);
        // Brighter sunlight, brighter ambient and a higher sun never darken a surface, at any of several skies.
        foreach (var ambient in new[] { 0, 0.1, 0.4, 1, 3 }) {
            double previous = -1;
            foreach (var sun in new[] { 0, 0.05, 0.2, 0.5, 0.8, 1, 2, 3 }) {
                var frame = TestFrames.Fixed(s => s with { SunlightColor = new Vec3(sun, sun, sun), Ambient = new Vec3(ambient, ambient, ambient) });
                var look = new EnvironmentLook(frame, SceneLights.None);
                var shown = look.Compose(new SKColor(140, 120, 100), null, Flat);
                Assert.That(Luma(shown), Is.GreaterThanOrEqualTo(previous - 1e-9), $"ambient {ambient} sun {sun}");
                previous = Luma(shown);
                Assert.That(look.Light.Irradiance(Flat).IsFinite, Is.True);
            }
        }
        double last = -1;
        foreach (var ambient in new[] { 0, 0.05, 0.2, 0.6, 1, 2, 3 }) {
            var frame = TestFrames.Fixed(s => s with { Ambient = new Vec3(ambient, ambient, ambient) });
            double luma = Luma(new LightGrade(frame, SceneLights.None).Shade(new SKColor(140, 120, 100), Flat));
            Assert.That(luma, Is.GreaterThanOrEqualTo(last), $"ambient {ambient}");
            last = luma;
        }
        // Very bright: a maximal sky clips white ground to white, not beyond, with no NaN anywhere.
        var blinding = new EnvironmentLook(TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(90), SunlightColor = new Vec3(3, 3, 3),
            Ambient = new Vec3(3, 3, 3), BlueDensity = default, HazeDensity = 0, Gamma = 20 }), SceneLights.None);
        Assert.That(blinding.Compose(white, null, Flat), Is.EqualTo(white));
        // Night: the default day's own night keyframe lights ground dimly by its moon and ambient, and a pitch-black sky shows black ground as only its haze.
        var night = TestFrames.Fixed(_ => HalcyonDefaultEnvironment.Night);
        var nightShown = new LightGrade(night, SceneLights.None).Shade(white, Flat);
        Assert.That(Luma(nightShown), Is.GreaterThan(0).And.LessThan(Luma(new LightGrade(EnvironmentFrame.Default, SceneLights.None).Shade(white, Flat)) / 3));
        var black = new EnvironmentLook(TestFrames.PitchBlack(), SceneLights.None);
        Assert.That(black.Light.Shade(white, Flat), Is.EqualTo(new SKColor(0, 0, 0)));
    }


    [Test]
    public void TheFrameLightingFieldsNeverReadHazeColourFields() {
        // Documented dependency: the sun's atmospheric path reads blue_density, haze_density, density_multiplier and max_y only.
        var a = TestFrames.Edited(sky => sky with { HazeHorizon = 0.1, BlueHorizon = new Vec3(0.1, 0.1, 0.1), DistanceMultiplier = 0.1 });
        var b = TestFrames.Edited(sky => sky with { HazeHorizon = 4, BlueHorizon = new Vec3(2, 2, 2), DistanceMultiplier = 90 });
        Assert.That(new SkyLight(a).Direct, Is.EqualTo(new SkyLight(b).Direct));
        Assert.That(new SkyLight(a).Ambient, Is.EqualTo(new SkyLight(b).Ambient));
    }
}
