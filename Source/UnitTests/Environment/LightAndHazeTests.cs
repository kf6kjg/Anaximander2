using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.Eep;
using Anaximander.Geometry;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

/// <summary>The pure E2 (light) and E3 (haze) functions of ADR 0034: calibration, neutrality, monotonicity, exemption and light accumulation.</summary>
[TestFixture]
public class LightAndHazeTests {
    private static readonly SurfacePoint Flat = SurfacePoint.Flat(128, 128, 30);
    private static double Luma(SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
    private static LightGrade Grade(EnvironmentFrame frame, params SceneLight[] lights) => new(frame, SceneLights.Create(lights));

    // ---- calibration

    [Test]
    public void FlatGroundInTheDefaultSkyHasGainOneExactly() {
        var reference = SkyLight.Reference;
        var flat = SkyLight.Default.Irradiance(SurfacePoint.Up);
        Assert.That(flat.X / reference.X, Is.EqualTo(1).Within(1e-12));
        Assert.That(flat.Y / reference.Y, Is.EqualTo(1).Within(1e-12));
        Assert.That(flat.Z / reference.Z, Is.EqualTo(1).Within(1e-12));
        Assert.That(reference.X, Is.GreaterThan(0.5));
        // ADR 0043: the default frame's grade runs like any other (nothing is skipped); flat, unshadowed ground is its fixed point, and
        // only the haze, being the identity by construction, is skipped.
        var grade = Grade(EnvironmentFrame.Default);
        Assert.That(new Haze(EnvironmentFrame.Default).IsNeutral, Is.True);
        foreach (var color in new[] { new SKColor(0, 0, 0), new SKColor(255, 255, 255), new SKColor(12, 200, 99, 77) })
            Assert.That(grade.Shade(color, Flat), Is.EqualTo(color));
        Assert.That(grade.CastsShadows, Is.True);
    }

    [Test]
    public void TheDefaultFrameShadesSlopesAndShadowsLikeAnyOther() {
        var grade = Grade(EnvironmentFrame.Default);
        var color = new SKColor(90, 120, 40);
        var light = EnvironmentFrame.Default.LightDirection;
        double horizontal = Math.Sqrt(light.X * light.X + light.Y * light.Y);
        // A 30 degree slope that faces the sun is brighter than flat ground, one that faces away is darker, and a shadow darkens flat ground.
        // The default sun is high (its flat-ground gain is the unit), so a slope tilted toward it gains a little and one tilted away loses.
        double tilt = Math.Acos(light.Z); // the slope that faces the sun squarely
        var facing = new Vec3(light.X / horizontal * Math.Sin(tilt), light.Y / horizontal * Math.Sin(tilt), Math.Cos(tilt));
        var away = new Vec3(-facing.X, -facing.Y, facing.Z);
        Assert.That(grade.Gain(new SurfacePoint(100, 100, 30, facing, false)).X, Is.GreaterThan(1));
        Assert.That(grade.Gain(new SurfacePoint(100, 100, 30, away, false)).X, Is.LessThan(1));
        Assert.That(Luma(grade.Shade(color, new SurfacePoint(100, 100, 30, away, false))), Is.LessThan(Luma(color)));
        Assert.That(Luma(grade.Shade(color, new SurfacePoint(100, 100, 30, SurfacePoint.Up, false, 1))), Is.LessThan(Luma(color)));
    }

    [Test]
    public void FlatGroundAtTheDefaultSunElevationKeepsItsColourWhateverTheAzimuth() {
        var frame = TestFrames.DefaultElevationOtherAzimuth();
        Assert.That(frame.IsDefault, Is.False);
        var grade = Grade(frame);
        // The sun is elsewhere; flat ground is the grade's fixed point.
        for (int v = 0; v < 256; ++v) {
            var color = new SKColor((byte)v, (byte)(255 - v), (byte)(v / 2), 200);
            Assert.That(grade.Shade(color, Flat), Is.EqualTo(color), $"value {v}");
        }
        var gain = grade.Gain(Flat);
        Assert.That(gain.X, Is.EqualTo(1).Within(1e-12));
        Assert.That(gain.Y, Is.EqualTo(1).Within(1e-12));
        Assert.That(gain.Z, Is.EqualTo(1).Within(1e-12));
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
            // The lighting inputs are the default's, so the grade is the default's grade (ADR 0043: it runs, it is not skipped): flat ground is
            // untouched, a hill is shaded and a lamp lights it, exactly as for the default frame.
            var hill = new SurfacePoint(100, 100, 30, new Vec3(0.6, 0, 0.8), false);
            var surface = new SKColor(90, 120, 40);
            Assert.That(Grade(frame).Shade(surface, Flat), Is.EqualTo(surface));
            Assert.That(Grade(frame).Shade(surface, hill), Is.EqualTo(Grade(EnvironmentFrame.Default).Shade(surface, hill)));
            Assert.That(Grade(frame).Shade(surface, hill), Is.Not.EqualTo(surface));
            var lamp = new SceneLight(100, 100, 40, new Vec3(1, 1, 1), 20, 0.4);
            Assert.That(Grade(frame, lamp).Shade(surface, hill), Is.EqualTo(Grade(EnvironmentFrame.Default, lamp).Shade(surface, hill)));
            Assert.That(Luma(Grade(frame, lamp).Shade(surface, hill)), Is.GreaterThan(Luma(Grade(frame).Shade(surface, hill))));
        }
        // Haze that differs and light that does not: E3 only.
        var hazy = TestFrames.Edited(sky => sky with { HazeHorizon = 2.5, DistanceMultiplier = 40 });
        Assert.That(new Haze(hazy).IsNeutral, Is.False);
        // Water that differs and haze that does not: nothing for E3 to do.
        Assert.That(new Haze(TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.5, 0.1, 0.1), 9))).IsNeutral, Is.True);
    }

    [Test]
    public void TheSunsAtmosphericPathAlsoCountsAsLighting() {
        // blue_density, haze_density, density_multiplier and max_y attenuate the sun in the viewer, so they are lighting inputs too.
        foreach (var frame in new[] {
                TestFrames.Edited(sky => sky with { HazeDensity = 3 }), TestFrames.Edited(sky => sky with { DensityMultiplier = 0.01 }),
                TestFrames.Edited(sky => sky with { MaxY = 800 }), TestFrames.Edited(sky => sky with { BlueDensity = new Vec3(1, 1, 1) }) })
            Assert.That(Grade(frame).Gain(Flat).X != 1 || Grade(frame).Gain(Flat).Y != 1 || Grade(frame).Gain(Flat).Z != 1, Is.True);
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
        // A face turned fully from the sun gets only the ambient light, the same on every such face.
        Assert.That(grade.Shade(surface, Tilted(85, -1)), Is.EqualTo(grade.Shade(surface, Tilted(80, -1))));
    }

    [Test]
    public void DarkeningIsMonotonicAsTheSunSinksAndTheMoonDims() {
        double previous = double.PositiveInfinity;
        foreach (double elevation in new[] { 85, 70, 55, 40, 25, 12, 6, 3, 1, 0.2, -5, -40 }) {
            var frame = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Sun(elevation), MoonRotation = TestFrames.Sun(-60) });
            double luma = Luma(Grade(frame).Shade(new SKColor(200, 200, 200), Flat));
            Assert.That(luma, Is.LessThanOrEqualTo(previous + 1e-9), $"sun at {elevation}");
            previous = luma;
        }
        double earlier = -1;
        foreach (double brightness in new[] { 0, 0.1, 0.25, 0.5, 0.75, 1 }) {
            double luma = Luma(Grade(TestFrames.Moonlit(brightness)).Shade(new SKColor(200, 200, 200), Flat));
            Assert.That(luma, Is.GreaterThanOrEqualTo(earlier), $"moon {brightness}");
            earlier = luma;
        }
        // Darker sunlight and darker ambient darken, brighter ones lighten.
        var dayColor = new SKColor(150, 150, 150);
        double Day(Func<SkySettings, SkySettings> sky) => Luma(Grade(TestFrames.Fixed(sky)).Shade(dayColor, Flat));
        Assert.That(Day(s => s with { SunlightColor = s.SunlightColor * 0.5 }), Is.LessThan(Day(s => s)));
        Assert.That(Day(s => s with { Ambient = s.Ambient * 0.5 }), Is.LessThan(Day(s => s)));
        Assert.That(Day(s => s with { Gamma = 0.5 }), Is.LessThan(Day(s => s)));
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
        Assert.That(haze.IsNeutral, Is.False);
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
    public void HazeCalibrationIsContinuousAroundTheDefault() {
        // A frame whose haze is a hair off the default changes a pixel by at most a unit, and less haze lifts the picture a little.
        var near = new Haze(TestFrames.Edited(sky => sky with { HazeHorizon = EnvironmentFrame.Default.HazeHorizon + 0.002 }));
        Assert.That(near.IsNeutral, Is.False);
        foreach (var color in new[] { new SKColor(0, 0, 0), new SKColor(128, 128, 128), new SKColor(255, 255, 255), new SKColor(200, 30, 60) }) {
            var shaded = near.Apply(color);
            Assert.That(Math.Abs(shaded.Red - color.Red) + Math.Abs(shaded.Green - color.Green) + Math.Abs(shaded.Blue - color.Blue), Is.LessThanOrEqualTo(3));
        }
        Assert.That(new Haze(TestFrames.Edited(sky => sky with { DensityMultiplier = 0.00001 })).Scale, Is.GreaterThan(1));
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
    public void WaterOnlyFramesComposeToExactlyTheE1ColourOnFlatGround() {
        var frame = TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.3, 0.1, 0.1), 5));
        var look = new EnvironmentLook(frame, SceneLights.None);
        Assert.That(look.Haze.IsNeutral, Is.True);
        var surface = new SKColor(120, 200, 50, 255);
        Assert.That(look.Compose(surface, 6, Flat), Is.EqualTo(WaterFog.Shade(surface, 6, frame)));
        Assert.That(look.Compose(surface, null, Flat), Is.EqualTo(surface));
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
