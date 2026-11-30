using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Anaximander.Eep;
using NUnit.Framework;

namespace UnitTests.Eep;

/// <summary>
/// E7, the water surface (ADR 0050): pure tests of the wave coordinates, the viewer's fresnel and glitter terms, the footprint average and the
/// surface keys' parsing. Viewer arithmetic restated from Firestorm 26.5.0 <c>waterV.glsl</c>, <c>waterF.glsl</c> and <c>deferredUtil.glsl</c>.
/// </summary>
[TestFixture]
public class WaterSurfaceTests {
    private static readonly Vec3 Up = new(0, 0, 1);

    private static EnvironmentFrame Frame(Func<WaterWaves, WaterWaves> waves = null, Func<SkySettings, SkySettings> sky = null) =>
        TestFrames.Edited(sky, w => w with { Waves = waves?.Invoke(w.Waves) ?? w.Waves });

    [Test]
    public void TheSweepWarpIsTheViewersPerVertexFormulaEvaluatedAtThePoint() {
        Assert.That(WaterSurface.WarpedPosition(0, 0), Is.EqualTo((6.0, 0.0)));
        foreach (var (x, y) in new[] { (10.0, 3.0), (256000.5, 131072.25), (-40.0, 77.0) }) {
            var (wx, wy) = WaterSurface.WarpedPosition(x, y);
            Assert.That(wx, Is.EqualTo(x + (Math.Cos(0.08 * x) + Math.Sin(0.02 * y)) * 6).Within(1e-9));
            Assert.That(wy, Is.EqualTo(y));
        }
    }

    [Test]
    public void TheThreeLayersReadTheMapAtTheViewersScalesOfTheWarpedGlobalPosition() {
        var map = WaterTestMaps.Ripples();
        var surface = new WaterSurface(EnvironmentFrame.Default, map);
        foreach (var (x, y) in new[] { (256000.0 + 12.3, 256000.0 + 200.7), (1.0, 2.0), (65535.0 * 256, 3.0) }) {
            var (vx, vy) = WaterSurface.WarpedPosition(x, y);
            var (w1, w2, w3) = surface.Normals(x, y);
            Assert.That(w1, Is.EqualTo(map.Sample(vx * 0.04, vy * 0.04)));
            Assert.That(w2, Is.EqualTo(map.Sample(vx * 0.45, vy * 0.9)));
            Assert.That(w3, Is.EqualTo(map.Sample(vx * 0.1, vy * 0.2)));
        }
        // Fixed phase: the wave directions add direction * time * k, which is 0 at time 0, so they move nothing.
        var turned = new WaterSurface(Frame(w => w with { Wave1 = new Vec3(-20, 20, 0), Wave2 = new Vec3(13, -7, 0) }), map);
        Assert.That(turned.Normals(1234.5, 678.9), Is.EqualTo(surface.Normals(1234.5, 678.9)));
    }

    [Test]
    public void SamplingIsBilinearAndWrapsWithTFromTheBottom() {
        // A 2 x 2 map: rows from the top (0, 0) (255, 0) / (0, 255) (255, 255) in red, green carries the row.
        var map = WaterNormalMap.FromRgb(2, 2, new byte[] { 0, 255, 128, 255, 255, 128, 0, 0, 128, 255, 0, 128 });
        Assert.That(map.Sample(0.25, 0.75).X, Is.EqualTo(-1).Within(1e-6), "the top-left texel centre: t counts from the bottom");
        Assert.That(map.Sample(0.25, 0.75).Y, Is.EqualTo(1).Within(1e-6));
        Assert.That(map.Sample(0.75, 0.25).X, Is.EqualTo(1).Within(1e-6));
        Assert.That(map.Sample(0.5, 0.75).X, Is.EqualTo(0).Within(1e-6), "halfway between texel centres");
        Assert.That(map.Sample(0.0, 0.75).X, Is.EqualTo(0).Within(1e-6), "the edge mixes with the opposite edge: wrap");
        Assert.That(map.Sample(7.25, -3.25), Is.EqualTo(map.Sample(0.25, 0.75)));
    }

    [Test]
    public void FlatWaterSeenStraightDownGivesTheViewersDf2() {
        var flat = WaterSurface.Combine(Up, Up, Up);
        Assert.That(flat, Is.EqualTo(Up));
        var (x, y) = WaterSurface.Fresnel(Up, Up, Up, flat, 0.4, 0.5);
        Assert.That(x, Is.EqualTo(0.03).Within(1e-12));
        Assert.That(y, Is.EqualTo(0.1).Within(1e-12));
        // Halcyon's default water carries those values.
        var defaults = EnvironmentFrame.Default.WaterWaves;
        Assert.That((defaults.FresnelScale, defaults.FresnelOffset), Is.EqualTo((0.4, 0.5)));
        var (dx, dy) = new WaterSurface(EnvironmentFrame.Default, WaterSurface.Flat).Fresnel(Up, Up, Up, flat);
        Assert.That(dx, Is.EqualTo(0.03).Within(1e-12));
        Assert.That(dy, Is.EqualTo(0.1).Within(1e-12));
        // Steeper wave faces see a little more reflection.
        var tilted = new Vec3(0.3, 0, 0.954);
        Assert.That(WaterSurface.Fresnel(tilted, tilted, tilted, tilted, 0.4, 0.5).X, Is.GreaterThan(0.03));
    }

    [Test]
    public void FlatWaterIsTheViewersMixOfRefractionAndSky() {
        var frame = EnvironmentFrame.Default;
        var surface = new WaterSurface(frame, WaterSurface.Flat);
        var refracted = new Vec3(0.02, 0.05, 0.1);
        var sky = surface.Reflection(Up);
        var glitter = surface.Glitter(Up);
        var expected = refracted * 0.97 + sky * (0.1 * 0.03) + glitter;
        var shaded = surface.Shade(refracted, Up, Up, Up, Up, 1);
        Assert.That(shaded.Near(expected, 1e-12), $"{shaded} vs {expected}");
        // The sky straight up through the viewer's legacy sky colour, in linear light.
        Assert.That(sky.Near(new SkyRadiance(frame).Linear(Up), 1e-12));
        // In shadow the glitter goes, nothing else.
        Assert.That(surface.Shade(refracted, Up, Up, Up, Up, 0).Near(refracted * 0.97 + sky * 0.003, 1e-12));
    }

    [Test]
    public void AtTheDefaultSunTheGlitterPeaksOnNormalsTiltedHalfwayToTheSun() {
        var frame = EnvironmentFrame.Default;
        var light = frame.LightDirection;
        double elevation = Math.Asin(light.Z) * 180 / Math.PI;
        Assert.That(elevation, Is.EqualTo(73.3).Within(0.2), "Halcyon's default midday sun");
        double expectedTilt = (90 - elevation) / 2;
        Assert.That(expectedTilt, Is.EqualTo(8.35).Within(0.15));
        var surface = new WaterSurface(frame, WaterSurface.Flat);
        double azimuth = Math.Atan2(light.Y, light.X);
        var tilts = new List<(double Tilt, double Glitter)>();
        for (double tilt = 0; tilt <= 20; tilt += 0.01) {
            double t = tilt * Math.PI / 180;
            var normal = new Vec3(Math.Sin(t) * Math.Cos(azimuth), Math.Sin(t) * Math.Sin(azimuth), Math.Cos(t));
            tilts.Add((tilt, surface.Glitter(normal).X));
        }
        double best = tilts.Max(t => t.Glitter);
        // The punctual term is clamped at 10, so the peak is a plateau: its middle is the half vector.
        var top = tilts.Where(t => t.Glitter >= best * (1 - 1e-9)).ToArray();
        double bestTilt = (top[0].Tilt + top[^1].Tilt) / 2;
        TestContext.Out.WriteLine($"sun {elevation:F2} degrees up; glitter plateau {top[0].Tilt:F2} to {top[^1].Tilt:F2} degrees");
        Assert.That(bestTilt, Is.EqualTo(expectedTilt).Within(0.1));
        // Sharp: roughness is blur_multiplier * 2 = 0.08, so a normal 3 degrees off the peak, or one tilted away from the sun, barely glints.
        double away = surface.Glitter(new Vec3(-Math.Sin(0.15) * Math.Cos(azimuth), -Math.Sin(0.15) * Math.Sin(azimuth), Math.Cos(0.15))).X;
        Assert.That(away, Is.LessThan(best * 1e-3));
        double t3 = (expectedTilt + 4) * Math.PI / 180;
        double off = surface.Glitter(new Vec3(Math.Sin(t3) * Math.Cos(azimuth), Math.Sin(t3) * Math.Sin(azimuth), Math.Cos(t3))).X;
        Assert.That(off, Is.LessThan(best * 0.2));
        // The peak is the clamped punctual term times the sunlight: a pixel full of it is white.
        Assert.That(best, Is.GreaterThan(1));
    }

    /// <summary>An independent write-out of the viewer's chain for the water's sun term (lldrawpoolwater.cpp 174-187, 255, 268; waterF.glsl
    /// 289-323; deferredUtil.glsl 457-520), for a camera straight above.</summary>
    private static Vec3 ViewerGlitter(EnvironmentFrame frame, Vec3 n) {
        var l = frame.LightDirection;
        var c = frame.SunlightColor;
        double mag = Math.Sqrt(c.X * c.X + c.Y * c.Y + c.Z * c.Z);
        var diffuse = c * ((1.5 + 6 * (l.X * l.X + l.Y * l.Y)) / mag);
        var specular = diffuse.Map(WaterFog.SrgbToLinear);
        double pr = Math.Max(Math.Max(frame.WaterWaves.BlurMultiplier, 0) * 2, 8.0 / 255), a = pr * pr;
        double reflectance = Math.Max(specular.X, Math.Max(specular.Y, specular.Z));
        double r90 = Math.Clamp(reflectance * 25, 0, 1);
        var v = Up;
        var h = (l + v).Normalized();
        double nl = Math.Clamp(n.Dot(l), 0.001, 1), nv = Math.Clamp(Math.Abs(n.Dot(v)), 0.001, 1), nh = Math.Clamp(n.Dot(h), 0, 1), vh = Math.Clamp(v.Dot(h), 0, 1);
        double geometric = 2 * nl / (nl + Math.Sqrt(a * a + (1 - a * a) * nl * nl)) * 2 * nv / (nv + Math.Sqrt(a * a + (1 - a * a) * nv * nv));
        double f = (nh * a * a - nh) * nh + 1, d = a * a / (Math.PI * f * f);
        Vec3 F = specular + (new Vec3(r90, r90, r90) - specular) * Math.Pow(1 - vh, 5);
        var spec = F * (geometric * d / (4 * nl * nv));
        var punctual = (spec * nl).Clamp(0, 10);
        return punctual * new SkyLight(frame).Direct;
    }

    [Test]
    public void TheGlitterIsTheViewersPunctualTerm() {
        var frames = new[] {
            EnvironmentFrame.Default,
            Frame(w => w with { BlurMultiplier = 0.3 }),
            Frame(w => w with { BlurMultiplier = -0.4 }, s => s with { SunlightColor = new Vec3(2.5, 0.4, 0.1) }),
            TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(35, 200) }),
        };
        var normals = new[] { Up, new Vec3(0.1, 0.05, 0.99).Normalized(), new Vec3(-0.3, 0.2, 0.9).Normalized(), new Vec3(0.6, 0.6, 0.5).Normalized() };
        foreach (var frame in frames)
            foreach (var n in normals) {
                var mine = new WaterSurface(frame, WaterSurface.Flat).Glitter(n);
                var viewer = ViewerGlitter(frame, n);
                Assert.That(mine.Near(viewer, 1e-9 * Math.Max(1, viewer.Length)), $"{mine} vs {viewer}");
            }
        // No body up: no specular colour and no sunlight, so no glitter.
        var night = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(-30, 0), MoonRotation = TestFrames.Body(-20, 90) });
        Assert.That(new WaterSurface(night, WaterSurface.Flat).Glitter(Up), Is.EqualTo(default(Vec3)));
    }

    [Test]
    public void TheRefractionWobbleIsTheViewersScreenOffsetAtTheNominalCamera() {
        // Screen offset wavef.xy * 3 * scale_above * 2 / sqrt(256) of a 60-degree view 256 m up, which spans 2 * 256 * tan(30) metres.
        double metres = WaterSurface.RefractionMetres(0.03);
        Assert.That(metres, Is.EqualTo(6 * 0.03 / 16 * 2 * 256 * Math.Tan(Math.PI / 6)).Within(1e-9));
        Assert.That(metres, Is.EqualTo(3.3255).Within(1e-3));
        var surface = new WaterSurface(EnvironmentFrame.Default, WaterSurface.Flat);
        Assert.That(surface.RefractionOffset(new Vec3(0.1, -0.2, 1)), Is.EqualTo((0.1 * metres, -0.2 * metres)));
        Assert.That(WaterSurface.RefractionMetres(0), Is.EqualTo(0));
    }

    [Test]
    public void AveragingTheShadedFootprintConvergesAsSamplesGrow() {
        var surface = new WaterSurface(EnvironmentFrame.Default, WaterTestMaps.Ripples());
        var refracted = new Vec3(0.01, 0.03, 0.06);
        // 1 m pixels across a strip; the reference is a 48 x 48 average of the same pixel.
        var errors = new List<double>();
        foreach (int n in new[] { 1, 2, 4, 8, 16 }) {
            double sum = 0;
            for (int p = 0; p < 120; ++p) {
                double west = 256000 + p * 1.0, south = 256000 + 37;
                var reference = WaterSurfacePass.FootprintMean(surface, west, south, 1, 1000 + p, 77, 48, refracted, 1);
                var estimate = WaterSurfacePass.FootprintMean(surface, west, south, 1, 1000 + p, 77, n, refracted, 1);
                var e = estimate - reference;
                sum += e.Dot(e);
            }
            errors.Add(sum / 120);
        }
        TestContext.Out.WriteLine("mean squared error by samples per axis 1, 2, 4, 8, 16: " + string.Join(", ", errors.Select(e => e.ToString("G3"))));
        for (int i = 1; i < errors.Count; ++i) Assert.That(errors[i], Is.LessThan(errors[i - 1]), $"step {i}");
        Assert.That(errors[^1], Is.LessThan(errors[0] / 20));
        // The glints are there to average: some single samples are far brighter than their pixel's mean.
        Assert.That(Enumerable.Range(0, 3600).Max(p => WaterSurfacePass.FootprintMean(surface, 256000 + (p % 60) * 0.37, 256100 + (p / 60) * 0.37, 0.01, p, 0, 1, refracted, 1).X),
            Is.GreaterThan(0.5));
    }

    [Test]
    public void TheSampleCountFollowsThePixelSizeAndIsBounded() {
        Assert.That(WaterSurfacePass.SamplesPerAxis(256d / 4096), Is.EqualTo(1));
        Assert.That(WaterSurfacePass.SamplesPerAxis(256d / 1024), Is.EqualTo(1));
        Assert.That(WaterSurfacePass.SamplesPerAxis(256d / 512), Is.EqualTo(2));
        Assert.That(WaterSurfacePass.SamplesPerAxis(1), Is.EqualTo(4));
        Assert.That(WaterSurfacePass.SamplesPerAxis(2), Is.EqualTo(8));
        Assert.That(WaterSurfacePass.SamplesPerAxis(128), Is.EqualTo(8));
        Assert.That(WaterSurfacePass.SampleOffset(1, 0, 0, 5, 6), Is.EqualTo((0.5, 0.5)));
        for (int i = 0; i < 4; ++i)
            for (int j = 0; j < 4; ++j) {
                var (x, y) = WaterSurfacePass.SampleOffset(4, i, j, 123456789, -5);
                Assert.That(x, Is.InRange(i / 4.0, (i + 1) / 4.0));
                Assert.That(y, Is.InRange(j / 4.0, (j + 1) / 4.0));
            }
    }

    [Test]
    public void TheFootprintIsTheSameInAnyOrderAndOnAnyThread() {
        var surface = new WaterSurface(EnvironmentFrame.Default, WaterTestMaps.Ripples());
        var refracted = new Vec3(0.02, 0.04, 0.05);
        Vec3 Pixel(int p) => WaterSurfacePass.FootprintMean(surface, 3000 + (p % 50), 9000 + p / 50, 1, 3000 + p % 50, 9000 + p / 50, 4, refracted, 0.7);
        var forward = Enumerable.Range(0, 2500).Select(Pixel).ToArray();
        var backward = new Vec3[2500];
        for (int p = 2499; p >= 0; --p) backward[p] = Pixel(p);
        var parallel = new Vec3[2500];
        Parallel.For(0, 2500, p => parallel[p] = Pixel(p));
        Assert.That(backward, Is.EqualTo(forward));
        Assert.That(parallel, Is.EqualTo(forward));
    }

    [Test]
    public void TheViewersGreyImageLeansDownSoMissingMapsShowSkyNotGlitter() {
        var grey = WaterNormalMap.Grey;
        Assert.That(grey.IsGrey);
        var surface = new WaterSurface(EnvironmentFrame.Default, grey);
        var (w1, w2, w3) = surface.Normals(256000.3, 256000.7);
        double c = 0x7f / 255.0 * 2 - 1;
        Assert.That(w1.Near(new Vec3(c, c, c), 1e-6) && w2 == w1 && w3 == w1);
        var wavef = WaterSurface.Combine(w1, w2, w3);
        var (dx, dy) = surface.Fresnel(w1, w2, w3, wavef);
        Assert.That(dx, Is.EqualTo(3 * Math.Pow(-c * 0.4 + 0.5, 2)).Within(1e-6));
        Assert.That(dx, Is.GreaterThan(0.75));
        Assert.That(dy, Is.EqualTo(-c * 0.4 + 0.5).Within(1e-6));
        Assert.That(surface.Glitter(wavef).Length, Is.LessThan(1e-5));
        Assert.That(surface.RefractionOffset(wavef).East, Is.EqualTo(c * WaterSurface.RefractionMetres(0.03)).Within(1e-9));
    }

    // ---- parsing: the surface keys in frames and in script overrides

    private static string WaterFrameText(string extra) =>
        "{'type':'water','name':'w','water_fog_color':[r0.1,r0.2,r0.3],'water_fog_density':r3" + extra + "}";

    private static string Cycle(string water, string water2 = null) {
        string sky = TestNotation.Write(TestNotation.Sky("s", HalcyonDefaultEnvironment.ClearDay));
        string track0 = water2 == null ? "[{'key_keyframe':r0,'key_name':'w0'}]" : "[{'key_keyframe':r0,'key_name':'w0'},{'key_keyframe':r0.5,'key_name':'w1'}]";
        string frames = "'w0':" + water + (water2 == null ? "" : ",'w1':" + water2) + ",'s0':" + sky;
        return "{'type':'daycycle','name':'d','tracks':[" + track0 + ",[{'key_keyframe':r0,'key_name':'s0'}],[],[],[]],'frames':{" + frames + "}}";
    }

    private static EnvironmentFrame Resolve(string cycle, string overrides = null, List<string> warnings = null) =>
        EnvironmentResolver.Resolve(new EnvironmentInputs(cycle, overrides), message => { if (warnings != null) warnings.Add(message); else Assert.Fail(message); });

    private static readonly Guid Custom = Guid.Parse("0f1e2d3c-4b5a-4968-8776-655443322110");

    [Test]
    public void EverySurfaceKeyIsReadFromAWaterFrame() {
        var frame = Resolve(Cycle(WaterFrameText(
            $",'normal_map':u{Custom:D},'wave1_direction':[r2,r-3],'wave2_direction':[r0.5,r0.25,r0,r1],'normal_scale':[r1,r4,r9],"
            + "'fresnel_scale':r0.7,'fresnel_offset':r0.2,'scale_above':r0.6,'blur_multiplier':r0.15,'scale_below':r9,'underwater_fog_mod':r3")));
        var w = frame.WaterWaves;
        Assert.That(w.NormalMap, Is.EqualTo(Custom));
        Assert.That(w.NextNormalMap, Is.EqualTo(Guid.Empty));
        Assert.That(w.Wave1, Is.EqualTo(new Vec3(2, -3, 0)));
        Assert.That(w.Wave2, Is.EqualTo(new Vec3(0.5, 0.25, 0)));
        Assert.That(w.NormalScale, Is.EqualTo(new Vec3(1, 4, 9)));
        Assert.That((w.FresnelScale, w.FresnelOffset, w.ScaleAbove, w.BlurMultiplier), Is.EqualTo((0.7, 0.2, 0.6, 0.15)));
        Assert.That(frame.IsDefault, Is.False);
        // A string holding an id is read as Halcyon's check reads it.
        Assert.That(Resolve(Cycle(WaterFrameText($",'normal_map':'{Custom:D}'"))).WaterWaves.NormalMap, Is.EqualTo(Custom));
    }

    [Test]
    public void AFrameWithoutSurfaceKeysTakesHalcyonsDefaultWaterForThem() {
        var frame = Resolve(Cycle(WaterFrameText("")));
        Assert.That(frame.WaterWaves, Is.EqualTo(WaterWaves.HalcyonCalm));
        Assert.That(WaterWaves.HalcyonCalm.NormalMap, Is.EqualTo(Guid.Parse("60c1bc21-3363-5e73-a52b-06e527c48a78")));
        Assert.That(HalcyonDefaultEnvironment.CalmWater.Waves, Is.EqualTo(WaterWaves.HalcyonCalm));
        Assert.That(EnvironmentFrame.Default.WaterWaves, Is.EqualTo(WaterWaves.HalcyonCalm));
        var h = WaterWaves.HalcyonCalm;
        Assert.That((h.FresnelScale, h.FresnelOffset, h.ScaleAbove, h.BlurMultiplier), Is.EqualTo((0.4, 0.5, 0.03, 0.04)));
        Assert.That((h.Wave1, h.Wave2, h.NormalScale), Is.EqualTo((new Vec3(1.05, -0.42, 0), new Vec3(1.1, -1.16, 0), new Vec3(2, 2, 2))));
    }

    [Test]
    public void HostileSurfaceValuesAreClampedToTheViewersRanges() {
        var frame = Resolve(Cycle(WaterFrameText(
            ",'wave1_direction':[r1e300,r-1e300],'wave2_direction':[i99,i-99],'normal_scale':[r-5,r1e9,r3],"
            + "'fresnel_scale':r1e308,'fresnel_offset':r-4,'scale_above':r99,'blur_multiplier':r-9")));
        var w = frame.WaterWaves;
        Assert.That(w.Wave1, Is.EqualTo(new Vec3(20, -20, 0)));
        Assert.That(w.Wave2, Is.EqualTo(new Vec3(20, -20, 0)));
        Assert.That(w.NormalScale, Is.EqualTo(new Vec3(0, 10, 3)));
        Assert.That((w.FresnelScale, w.FresnelOffset, w.ScaleAbove, w.BlurMultiplier), Is.EqualTo((1.0, 0.0, 3.0, -0.5)));
        // Everything the surface computes from them stays finite and in range, also for a normal scale of zero.
        var zero = Frame(x => x with { NormalScale = default });
        foreach (var f in new[] { frame, zero }) {
            var surface = new WaterSurface(f, WaterTestMaps.Ripples());
            for (int i = 0; i < 200; ++i) {
                var (w1, w2, w3) = surface.Normals(i * 1.7, i * 0.3);
                var c = surface.Shade(new Vec3(0.2, 0.3, 0.4), w1, w2, w3, WaterSurface.Combine(w1, w2, w3), 1);
                Assert.That(c.IsFinite && c.X is >= 0 and <= 1 && c.Y is >= 0 and <= 1 && c.Z is >= 0 and <= 1, $"{c}");
            }
            Assert.That(double.IsFinite(surface.RefractionScale) && surface.RefractionScale <= WaterSurface.RefractionMetres(3));
        }
    }

    [Test]
    public void MalformedSurfaceKeysRefuseTheCycleWithAWarning() {
        foreach (string bad in new[] {
            ",'normal_map':'not an id'", ",'normal_map':i5", ",'wave1_direction':[r1]", ",'wave2_direction':r1", ",'normal_scale':[r1,r2]",
            ",'fresnel_scale':i1", ",'scale_above':'x'", ",'blur_multiplier':[r1]", ",'fresnel_offset':rnan",
        }) {
            var warnings = new List<string>();
            var frame = Resolve(Cycle(WaterFrameText(bad)), warnings: warnings);
            Assert.That(warnings, Has.Count.EqualTo(1), bad);
            Assert.That(frame.HasSameValues(EnvironmentFrame.Default), bad);
        }
    }

    [Test]
    public void ScriptOverridesSetTheSurfaceKeysOnEveryWaterKeyframe() {
        string overrides = $"{{'water':{{'normal_map':u{Custom:D},'fresnel_scale':r0.9,'fresnel_offset':r0.05,'normal_scale':[r3,r3,r3],"
            + "'scale_above':r1.5,'blur_multiplier':r0.2,'wave1_direction':[r-1,r1],'wave2_direction':[r4,r5]}}";
        var frame = Resolve(Cycle(WaterFrameText(""), WaterFrameText(",'normal_map':u11111111-2222-4333-8444-555555555555")), overrides);
        var w = frame.WaterWaves;
        Assert.That(w.NormalMap, Is.EqualTo(Custom));
        Assert.That(w.NextNormalMap, Is.EqualTo(Custom), "both keyframes take the overriding map, so nothing blends");
        Assert.That((w.FresnelScale, w.FresnelOffset, w.ScaleAbove, w.BlurMultiplier), Is.EqualTo((0.9, 0.05, 1.5, 0.2)));
        Assert.That((w.Wave1, w.Wave2, w.NormalScale), Is.EqualTo((new Vec3(-1, 1, 0), new Vec3(4, 5, 0), new Vec3(3, 3, 3))));
        Assert.That(frame.OverridesApplied);
        // Out of range values are clamped; a wrongly shaped key ignores the whole layer with a warning.
        var clamped = Resolve(Cycle(WaterFrameText("")), "{'water':{'scale_above':r50,'blur_multiplier':r9}}").WaterWaves;
        Assert.That((clamped.ScaleAbove, clamped.BlurMultiplier), Is.EqualTo((3.0, 0.5)));
        var warnings = new List<string>();
        var ignored = Resolve(Cycle(WaterFrameText("")), "{'water':{'normal_map':r1,'fresnel_scale':r0.9}}", warnings);
        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(ignored.WaterWaves.FresnelScale, Is.EqualTo(0.4));
    }

    [Test]
    public void TwoWaterKeyframesBlendTheirNumbersAndNameTheNextMap() {
        var other = Guid.Parse("11111111-2222-4333-8444-555555555555");
        // One sky keyframe: the sun never moves, so midday is 0.5, exactly the second water keyframe.
        var frame = Resolve(Cycle(WaterFrameText(",'fresnel_scale':r0.2"), WaterFrameText($",'fresnel_scale':r0.6,'normal_map':u{other:D}")));
        Assert.That(frame.DayPosition, Is.EqualTo(0.5));
        Assert.That(frame.WaterWaves.NormalMap, Is.EqualTo(other), "at a keyframe the earlier map is that keyframe's");
        Assert.That(frame.WaterWaves.NormalBlend, Is.EqualTo(0));
        var blended = WaterWaves.Blend(WaterWaves.HalcyonCalm, WaterWaves.HalcyonCalm with { NormalMap = other, FresnelScale = 0.8 }, 0.25);
        Assert.That((blended.NormalMap, blended.NextNormalMap, blended.NormalBlend), Is.EqualTo((WaterWaves.HalcyonNormalMap, other, 0.25)));
        Assert.That(blended.FresnelScale, Is.EqualTo(0.5).Within(1e-12));
        // Two different maps mix by the factor, as BlendNormal does; the same map twice does not blend.
        var a = WaterTestMaps.Ripples(); var b = WaterNormalMap.Grey;
        var mixed = new WaterSurface(Frame(w => blended), a, b);
        var (m1, _, _) = mixed.Normals(10, 20);
        var (a1, _, _) = new WaterSurface(Frame(w => blended), a).Normals(10, 20);
        var (b1, _, _) = new WaterSurface(Frame(w => blended), b).Normals(10, 20);
        Assert.That(m1.Near(Vec3.Lerp(a1, b1, 0.25), 1e-12));
    }

    [Test]
    public void TheFrameCodecCarriesTheSurfaceAndRefusesItsOutOfRangeValues() {
        var frame = Resolve(Cycle(WaterFrameText($",'normal_map':u{Custom:D},'fresnel_scale':r0.7,'normal_scale':[r1,r4,r9],'wave1_direction':[r2,r-3]")));
        var decoded = EnvironmentFrameCodec.Decode(EnvironmentFrameCodec.Encode(frame));
        Assert.That(decoded.WaterWaves, Is.EqualTo(frame.WaterWaves));
        Assert.That(decoded.HasSameValues(frame));
        var bytes = EnvironmentFrameCodec.Encode(frame);
        // The fresnel scale is the 9th double after the two ids; push it out of range.
        int fresnel = 13 + 34 * 8 + 32 + 8 * 8;
        BitConverter.TryWriteBytes(bytes.AsSpan(fresnel), 5.0);
        Assert.Throws<System.IO.InvalidDataException>(() => EnvironmentFrameCodec.Decode(bytes));
        Assert.That(EnvironmentFrame.SchemaVersion, Is.EqualTo(3));
    }

    [Test]
    public void TheVoidOceanIsFlatDeepWaterUnderTheFlatSurface() {
        var frame = EnvironmentFrame.Default;
        var deep = WaterFog.Deep(frame);
        var flat = WaterSurface.FlatOver(deep, frame);
        var surface = new WaterSurface(frame, WaterSurface.Flat);
        Vec3 Linear(SkiaSharp.SKColor c) => new(WaterFog.SrgbToLinear(c.Red / 255d), WaterFog.SrgbToLinear(c.Green / 255d), WaterFog.SrgbToLinear(c.Blue / 255d));
        var expected = surface.Shade(Linear(deep), Up, Up, Up, Up, 1);
        Assert.That(flat.Red, Is.EqualTo(WaterSurface.Encode(expected.X)));
        Assert.That(flat.Green, Is.EqualTo(WaterSurface.Encode(expected.Y)));
        Assert.That(flat.Blue, Is.EqualTo(WaterSurface.Encode(expected.Z)));
        Assert.That(EnvironmentLook.VoidOcean(frame), Is.EqualTo(new Haze(frame).Apply(flat)));
        TestContext.Out.WriteLine($"deep {deep}, under the flat surface {flat}, void ocean {EnvironmentLook.VoidOcean(frame)}");
    }
}
