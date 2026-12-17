using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Anaximander.Eep;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

/// <summary>
/// ADR 0068: the shipped water values (derived, quantized, jittered), the page's water reference against the 2D drape's water seen
/// straight down, its blend, and the golden vectors the page's JavaScript mirror is checked against.
/// </summary>
[TestFixture]
public class WaterViewTests {
    private static readonly Vec3 Down = new(0, 0, -1);

    private static Vec3 Bytes(SKColor c) => new(c.Red / 255d, c.Green / 255d, c.Blue / 255d);

    private static Vec3 RandomNormal(Random random, double tilt) {
        var n = new Vec3((random.NextDouble() * 2 - 1) * tilt, (random.NextDouble() * 2 - 1) * tilt, 1);
        return n.Normalized();
    }

    [Test]
    public void WaterValuesAreDeterministicQuantizedAndJitteredByAtMostOneStep() {
        foreach (var (name, frame) in AerialLookTests.Frames()) {
            var a = WaterLook.Derive(frame, TestSalt.Value);
            var b = WaterLook.Derive(frame, TestSalt.Value);
            Assert.That(a.Key, Is.EqualTo(b.Key), name);
            var exact = WaterLook.Exact(frame);
            var decoded = a.Decode();
            Assert.That(decoded.Fog.Near(exact.Fog, 2.5 / 1024), Is.True, name + " fog");
            for (int k = 0; k < WaterLook.ReflectPoints; ++k) Assert.That(decoded.Reflect[k], Is.EqualTo(exact.Reflect[k]).Within(1.5 / WaterLook.ReflectScale), name + " reflect");
            Assert.That(decoded.Lean.X, Is.EqualTo(exact.Lean.X).Within(2.5 / 256), name + " lean");
            // The glint values sit on a log scale: within half a step of rounding and one of jitter, as a ratio.
            double glintRatio = Math.Pow(2, 1.5 / WaterLook.GlintSteps);
            void Glint(double got, double want, string what) {
                if (want <= Math.Pow(2, 1d / WaterLook.GlintSteps - WaterLook.GlintBias)) return;
                Assert.That(got / want, Is.InRange(1 / glintRatio, glintRatio), $"{name} {what} {got} {want}");
            }
            Glint(decoded.Base.X, exact.Base.X, "base"); Glint(decoded.Base.Y, exact.Base.Y, "base"); Glint(decoded.Base.Z, exact.Base.Z, "base");
            Glint(decoded.Sunlit.X, exact.Sunlit.X, "sunlit"); Glint(decoded.Sunlit.Y, exact.Sunlit.Y, "sunlit"); Glint(decoded.Sunlit.Z, exact.Sunlit.Z, "sunlit");
            Glint(decoded.Alpha, exact.Alpha, "alpha");
            // The sun within half a quarter degree of rounding and one of jitter on each angle.
            Assert.That(Math.Acos(Math.Clamp(decoded.Light.Dot(exact.Light.Normalized()), -1, 1)) * 180 / Math.PI, Is.LessThan(0.55), name + " sun");
            if (exact.Thick > 0) Assert.That(decoded.Thick / exact.Thick, Is.InRange(Math.Pow(2, -1.5 / 128), Math.Pow(2, 1.5 / 128)), name + " thick");
        }
    }

    /// <summary>What the shipped codes give back. A straight-line fit through the positive reflectance points
    /// returns the fresnel scale and offset only roughly; the glint's GGX alpha and sunlight return the blur multiplier and the sun's hue only
    /// roughly; the quarter-degree sun moves the glitter a little more than the sixteenth did.</summary>
    [Test]
    public void TheShippedCodesGiveTheSettingsBackOnlyRoughly() {
        var report = new StringBuilder();
        int inexact = 0, cases = 0;
        foreach (var (name, frame) in AerialLookTests.Frames()) {
            var waves = frame.WaterWaves;
            var decoded = WaterLook.Derive(frame, TestSalt.Value).Decode();
            var points = Enumerable.Range(0, WaterLook.ReflectPoints).Where(k => decoded.Reflect[k] > 0).Select(k => (X: WaterLook.ReflectCosine(k), Y: decoded.Reflect[k])).ToList();
            double scale = double.NaN, offset = double.NaN;
            if (points.Count >= 2) {
                double mx = points.Average(p => p.X), my = points.Average(p => p.Y);
                scale = points.Sum(p => (p.X - mx) * (p.Y - my)) / points.Sum(p => (p.X - mx) * (p.X - mx));
                offset = my - scale * mx;
            }
            double blur = Math.Sqrt(decoded.Alpha) / 2, exactBlur = Math.Max(waves.BlurMultiplier, 0);
            var sunlit = new SkyLight(frame).WaterSunlit;
            static (double, double) Hue(Vec3 c) { double sum = c.X + c.Y + c.Z; return sum > 0 ? (c.X / sum, c.Y / sum) : (0, 0); }
            var (hr, hg) = Hue(decoded.Sunlit); var (er, eg) = Hue(sunlit);
            double sunMoved = Math.Acos(Math.Clamp(decoded.Light.Dot(frame.LightDirection.Normalized()), -1, 1)) * 180 / Math.PI;
            report.AppendLine($"{name,-9} fresnel scale {scale:0.0000} (exact {waves.FresnelScale:0.0000}) offset {offset:0.0000} (exact {waves.FresnelOffset:0.0000}); " +
                $"blur {blur:0.0000} (exact {exactBlur:0.0000}); sun hue r {hr:0.0000} g {hg:0.0000} (exact {er:0.0000} {eg:0.0000}); sun moved {sunMoved:0.000} deg");
            ++cases;
            if (Math.Abs(scale - waves.FresnelScale) > 1e-4 || Math.Abs(offset - waves.FresnelOffset) > 1e-4) ++inexact;
            if (exactBlur > WaterSurface.MinRoughness / 2) Assert.That(Math.Abs(blur - exactBlur), Is.GreaterThan(1e-6), name + " blur converts back exactly");
            if (sunlit.X + sunlit.Y + sunlit.Z > 0) Assert.That(Math.Abs(hr - er) + Math.Abs(hg - eg), Is.GreaterThan(1e-6), name + " hue converts back exactly");
            Assert.That(sunMoved, Is.LessThan(0.55), name);
        }
        TestContext.Out.WriteLine(report.ToString());
        Assert.That(inexact, Is.EqualTo(cases), "no frame's fresnel parameters fit back exactly");
    }

    [Test]
    public void TheLookFileCarriesOnlyIntegerWaterCodes() {
        var bytes = AerialLookFile.Write(AerialLookTests.SampleRegions(), EnvironmentFrame.Default, TestSalt.Value);
        using var document = JsonDocument.Parse(bytes);
        foreach (var look in document.RootElement.GetProperty("looks").EnumerateArray()) {
            var water = look.GetProperty("water");
            foreach (var property in water.EnumerateObject()) {
                if (property.Value.ValueKind == JsonValueKind.Number) Assert.That(property.Value.TryGetInt32(out _), Is.True, property.Name);
                else foreach (var v in property.Value.EnumerateArray()) Assert.That(v.TryGetInt32(out _), Is.True, property.Name);
            }
        }
        // Read back and written again: the same bytes, the water included.
        Assert.That(AerialLookFile.Write(AerialLookFile.Read(bytes), EnvironmentFrame.Default, TestSalt.Value), Is.EqualTo(bytes));
    }

    /// <summary>The 2D drape's water at one sample (E1 then E7, straight down, no refraction offset), displayed, and the page's straight-down target
    /// for the same bed, depth, waves and sun share.</summary>
    private static (Vec3 Drape, Vec3 Page) Pair(EnvironmentFrame frame, AerialValues look, WaterValues water, byte[] sky, Random random) {
        var surface = new WaterSurface(frame, WaterSurface.Flat);
        var bed = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
        var bedLinear = Bytes(bed).Map(WaterFog.SrgbToLinear);
        double depth = random.NextDouble() < 0.2 ? random.NextDouble() * 0.5 : random.NextDouble() * 30;
        depth = WaterView.DepthOf(WaterView.DepthCode(depth) / 255d);
        double lit = random.NextDouble() < 0.5 ? 1 : Math.Round(random.NextDouble() * 255) / 255;
        var w1 = RandomNormal(random, 0.3); var w2 = RandomNormal(random, 0.3); var w3 = RandomNormal(random, 0.3);
        var display = new DisplayStep(frame);
        var refracted = WaterFog.ShadeLinear(bedLinear, depth, frame);
        var shaded = surface.Shade(refracted, w1, w2, w3, WaterSurface.Combine(w1, w2, w3), lit);
        var drape = Bytes(display.Apply(new SKColor(WaterSurface.Encode(shaded.X), WaterSurface.Encode(shaded.Y), WaterSurface.Encode(shaded.Z))));
        var shownBed = Bytes(display.Apply(WaterFog.Encode(bedLinear, 255)));
        var page = WaterView.Shade(new WaterView.Inputs(Down, 256, depth, lit, shownBed, w1, w2, w3), look, water, look, sky).Target;
        return (drape, page);
    }

    [Test]
    public void StraightDownThePageReproducesTheDrapeWater() {
        var report = new StringBuilder();
        var worst = new List<(string, string, double, double)>();
        foreach (var (name, frame) in AerialLookTests.Frames()) {
            var sky = AerialSky.Table(frame, TestSalt.Value);
            foreach (var (kind, look, water) in new[] { ("exact", AerialLook.Exact(frame), WaterLook.Exact(frame)), ("shipped", AerialLook.Derive(frame, TestSalt.Value).Decode(), WaterLook.Derive(frame, TestSalt.Value).Decode()) }) {
                var random = new Random(11);
                var errors = new List<double>();
                for (int i = 0; i < 400; ++i) {
                    var (drape, page) = Pair(frame, look, water, sky, random);
                    errors.Add(AerialLookTests.DeltaE76(drape, page));
                }
                errors.Sort();
                double mean = errors.Average(), p95 = errors[(int)(errors.Count * 0.95)], max = errors[^1];
                report.AppendLine($"{name,-9} {kind,-8} mean {mean:0.00} p95 {p95:0.00} max {max:0.00}");
                worst.Add((name, kind, mean, p95));
            }
        }
        TestContext.Out.WriteLine(report.ToString());
        foreach (var (name, kind, mean, p95) in worst) {
            Assert.That(mean, Is.LessThan(2.0), $"{name} {kind}");
            Assert.That(p95, Is.LessThan(5.0), $"{name} {kind}");
        }
    }

    [Test]
    public void TheBlendIsExactAtTheBedAndFollowsItsSlope() {
        var frame = EnvironmentFrame.Default;
        var look = AerialLook.Derive(frame, TestSalt.Value).Decode();
        var water = WaterLook.Derive(frame, TestSalt.Value).Decode();
        var sky = AerialSky.Table(frame, TestSalt.Value);
        var random = new Random(5);
        int clampedCount = 0;
        for (int i = 0; i < 200; ++i) {
            var bed = new Vec3(random.NextDouble(), random.NextDouble(), random.NextDouble());
            var view = new Vec3(random.NextDouble() - 0.5, random.NextDouble() - 0.5, -0.05 - random.NextDouble()).Normalized();
            var input = new WaterView.Inputs(view, 10 + random.NextDouble() * 2000, random.NextDouble() * 20, 1, bed, RandomNormal(random, 0.3), RandomNormal(random, 0.3), RandomNormal(random, 0.3));
            var result = WaterView.Shade(input, look, water, look, sky);
            Assert.That(result.Alpha, Is.InRange(0, 1));
            var blended = result.Color * result.Alpha + bed * (1 - result.Alpha);
            // Exact at the bed unless the colour had to be clamped (a target the blend cannot reach from this bed with this slope).
            var c = result.Color;
            bool clamped = new[] { c.X, c.Y, c.Z }.Any(v => v <= 1e-9 || v >= 1 - 1e-9);
            if (clamped) ++clampedCount;
            else if (result.Alpha > WaterView.MinAlpha) Assert.That(AerialLookTests.DeltaE76(blended, result.Target), Is.LessThan(0.01), $"case {i}");
        }
        Assert.That(clampedCount, Is.LessThan(40), "most targets are reachable exactly");
        // Deep water is opaque; a thin film over the bed is nearly clear.
        var deep = WaterView.Shade(new WaterView.Inputs(Down, 100, 60, 1, new Vec3(0.5, 0.5, 0.5), WaterSurface.Up, WaterSurface.Up, WaterSurface.Up), look, water, look, sky);
        var thin = WaterView.Shade(new WaterView.Inputs(Down, 100, 0.1, 1, new Vec3(0.5, 0.5, 0.5), WaterSurface.Up, WaterSurface.Up, WaterSurface.Up), look, water, look, sky);
        Assert.That(deep.Alpha, Is.GreaterThan(thin.Alpha));
        // Grazing views see more of the water and of the sky than straight down.
        var grazing = WaterView.Shade(new WaterView.Inputs(new Vec3(0, 0.995, -0.0998).Normalized(), 300, 2, 1, new Vec3(0.5, 0.5, 0.5), WaterSurface.Up, WaterSurface.Up, WaterSurface.Up), look, water, look, sky);
        var down = WaterView.Shade(new WaterView.Inputs(Down, 300, 2, 1, new Vec3(0.5, 0.5, 0.5), WaterSurface.Up, WaterSurface.Up, WaterSurface.Up), look, water, look, sky);
        Assert.That(grazing.Alpha, Is.GreaterThan(down.Alpha));
    }

    /// <summary>ADR 0070: the ocean is bottomless (no bed shows), keeps the open sea's faint ripple and gains the whole of it at a coast.</summary>
    [Test]
    public void TheOceanIsBottomlessAndItsRippleFadesWithDistanceFromTheCoast() {
        var frame = EnvironmentFrame.Default;
        var look = AerialLook.Derive(frame, TestSalt.Value).Decode();
        var water = WaterLook.Derive(frame, TestSalt.Value).Decode();
        var sky = AerialSky.Table(frame, TestSalt.Value);
        var random = new Random(3);
        var w1 = RandomNormal(random, 0.3); var w2 = RandomNormal(random, 0.3); var w3 = RandomNormal(random, 0.3);
        var view = new Vec3(0, 0.9, -0.3).Normalized();
        Vec3 Ocean(double ripple, Vec3 bed, double depth) =>
            WaterView.ShadeOcean(new WaterView.Inputs(view, 500, depth, 1, bed, w1, w2, w3), ripple, look, water, look, sky);
        var black = new Vec3(0, 0, 0);
        // Whatever the picture or depth the inputs name, the ocean shows the same.
        Assert.That(Ocean(0.5, new Vec3(1, 1, 1), 0.1), Is.EqualTo(Ocean(0.5, black, 60)));
        // The ripple strength changes the colour (a coast is not the open sea), and is clamped to 0..1.
        Assert.That(Ocean(0, black, 0), Is.Not.EqualTo(Ocean(1, black, 0)));
        Assert.That(Ocean(-4, black, 0), Is.EqualTo(Ocean(0, black, 0)));
        Assert.That(Ocean(9, black, 0), Is.EqualTo(Ocean(1, black, 0)));
        // The waves keep FarRipple of their slope at 0 and all of it at 1.
        double Slope(Vec3 n) => Math.Sqrt(n.X * n.X + n.Y * n.Y) / n.Z;
        Assert.That(Slope(WaterView.Flatten(w1, 1)), Is.EqualTo(Slope(w1)).Within(1e-12));
        Assert.That(Slope(WaterView.Flatten(w1, 0)), Is.EqualTo(Slope(w1) * WaterView.FarRipple).Within(1e-12));
    }

    /// <summary>Owner reports 2026-12-16 (regions 1021,1001 and 1010,1000): the bed picture under the surface point must not light or darken the
    /// surface where the view ray reaches something else behind it.</summary>
    [Test]
    public void TheBedPictureIsTrustedOnlyWhereItIsWhatIsSeen() {
        var down = new Vec3(0, 0, -1);
        var oblique = new Vec3(0, 0.7071, -0.7071);
        // Straight down onto the bed the flat path gives: whole trust. A path to something much nearer (a submerged cube's top) or farther (a pit's far wall): none.
        Assert.That(WaterView.BedTrust(5, 5, down), Is.EqualTo(1));
        Assert.That(WaterView.BedTrust(5.1, 5, down), Is.EqualTo(1).Within(0.05));
        Assert.That(WaterView.BedTrust(0.5, 14, down), Is.EqualTo(0));
        Assert.That(WaterView.BedTrust(30, 14, down), Is.EqualTo(0));
        // A path that runs sideways by more than a bed texel's neighbourhood: none, however well its length matches.
        Assert.That(WaterView.BedTrust(14 * Math.Sqrt(2), 14 * Math.Sqrt(2), oblique), Is.EqualTo(0));
        Assert.That(WaterView.BedTrust(0.2, 0.2, oblique), Is.EqualTo(1).Within(1e-9));

        // The shadow footprint in a bed picture (a dark square under a cube) over water whose view ray hits the cube's lighter top: with the footprint
        // trusted the surface would be much lighter than the same water over a plain bed, because the blend was made for the dark footprint.
        var frame = EnvironmentFrame.Default;
        var look = AerialLook.Derive(frame, TestSalt.Value).Decode();
        var water = WaterLook.Derive(frame, TestSalt.Value).Decode();
        var sky = AerialSky.Table(frame, TestSalt.Value);
        var up = WaterSurface.Up;
        var cubeTop = new Vec3(0.8, 0.3, 0.2);
        // What the page shows is alpha C + (1 - alpha) B over the drawn colour B behind it.
        Vec3 Shown(Vec3 bedPicture, Vec3 drawn, double path) {
            var r = WaterView.Shade(new WaterView.Inputs(down, 60, 13.5, 1, bedPicture, up, up, up, path), look, water, look, sky);
            return r.Color * r.Alpha + drawn * (1 - r.Alpha);
        }
        var plain = new Vec3(0.4, 0.34, 0.24);
        var footprint = new Vec3(0.2, 0.17, 0.12);
        double lightened = Shown(footprint, cubeTop, 0.5).X - Shown(plain, cubeTop, 0.5).X;
        Assert.That(Math.Abs(lightened), Is.LessThan(1e-9), "the cube's top shows the same whatever the bed picture under it holds");
        // With the flat path (the bed is what is seen) a dark footprint stays dark.
        Assert.That(Shown(footprint, footprint, 13.5).X, Is.LessThan(Shown(plain, plain, 13.5).X));
        // And the blend stays exact at the bed where it is trusted.
        var trusted = WaterView.Shade(new WaterView.Inputs(down, 60, 13.5, 1, footprint, up, up, up, 13.5), look, water, look, sky);
        Assert.That(AerialLookTests.DeltaE76(trusted.Color * trusted.Alpha + footprint * (1 - trusted.Alpha), trusted.Target), Is.LessThan(0.01));
    }

    /// <summary>ADR 0076: over the scene the opaque pass drew, with the path to it and its colour, the water is <see cref="WaterView.Shade"/>'s
    /// target wherever that path is the flat bed's and the colour behind is the bed's (so straight down it is the 2D water), with no blend. Its
    /// glitter matches where the Cesium-era flattening does nothing (30 degrees down or steeper) and is compared in shadow elsewhere.</summary>
    [Test]
    public void OverTheSceneTheWaterIsTheBlendsTargetWhereThePathIsTheFlatBeds() {
        var random = new Random(17);
        foreach (var (name, frame) in AerialLookTests.Frames()) {
            var look = AerialLook.Derive(frame, TestSalt.Value).Decode();
            var water = WaterLook.Derive(frame, TestSalt.Value).Decode();
            var sky = AerialSky.Table(frame, TestSalt.Value);
            for (int i = 0; i < 50; ++i) {
                var view = i % 5 == 0 ? Down : new Vec3(random.NextDouble() - 0.5, random.NextDouble() - 0.5, -0.05 - random.NextDouble()).Normalized();
                double depth = random.NextDouble() * 30, distance = 10 + random.NextDouble() * 2000, lit = random.NextDouble();
                // The scene's glitter no longer flattens the wave normal toward up at distance, which the Cesium-era Shade still does
                // below 30 degrees down; there the comparison is made in shadow (no glitter).
                if (-view.Z < 0.5) lit = 0;
                var bed = new Vec3(random.NextDouble(), random.NextDouble(), random.NextDouble());
                var w1 = RandomNormal(random, 0.3); var w2 = RandomNormal(random, 0.3); var w3 = RandomNormal(random, 0.3);
                double flat = Math.Clamp(Math.Max(depth, WaterView.MinThickness) / Math.Max(-view.Z, WaterView.MinDown), WaterView.MinThickness, WaterView.MaxPath);
                var target = WaterView.Shade(new WaterView.Inputs(view, distance, depth, lit, bed, w1, w2, w3), look, water, look, sky).Target;
                var over = WaterView.ShadeOverScene(new WaterView.SceneInputs(view, distance, flat, lit, bed, w1, w2, w3), look, water, look, sky);
                Assert.That((over - target).Length, Is.LessThan(1e-12), $"{name} case {i}");
            }
        }
    }

    /// <summary>ADR 0076 (the owner's pane contract of 2026-12-16): nothing behind is infinitely deep water, never a band or black; a pane is an
    /// open face of the water with a flat interface and no waves, nearly clear over a sliver and the water's own deep colour over a long path.</summary>
    [Test]
    public void NothingBehindIsInfinitelyDeepAndAPaneShowsOnlyTheViewPathsFog() {
        var random = new Random(23);
        foreach (var (name, frame) in AerialLookTests.Frames()) {
            var codes = AerialLook.Derive(frame, TestSalt.Value);
            var look = codes.Decode();
            var water = codes.Water.Decode();
            var sky = AerialSky.Table(frame, TestSalt.Value);
            var side = new Vec3(1, 0.2, -0.1).Normalized();
            var w1 = RandomNormal(random, 0.3); var w2 = RandomNormal(random, 0.3); var w3 = RandomNormal(random, 0.3);
            var behind = new Vec3(0.55, 0.45, 0.3);
            Vec3 Pane(double path, Vec3 seen, double lit = 1, Vec3? w = null) =>
                WaterView.ShadeOverScene(new WaterView.SceneInputs(side, 80, path, lit, seen, w ?? w1, w ?? w2, w ?? w3, Pane: true), look, water, look, sky);
            // Infinitely deep: whatever is behind, the deep colour, which is the baked ramp's colour at the surface (the bottomless water colour) under the
            // pane's own reflection of the sky (a flat interface reflects 2 % straight on), and not black.
            var deep = Pane(double.PositiveInfinity, behind);
            Assert.That((deep - Pane(double.NaN, new Vec3(1, 1, 1))).Length, Is.LessThan(1e-12), name);
            var ramp = Anaximander.Tiles3D.PaneRamp.Displayed(codes, 0);
            Assert.That((Pane(double.PositiveInfinity, behind, 0) - ramp).Length, Is.LessThan(0.2), $"{name}: the ramp's colour under a faint reflection");
            Assert.That((Pane(WaterView.MaxPath, new Vec3(0, 0, 0)) - deep).Length, Is.LessThan(1e-6), name);
            var fog = water.Fog;
            if (fog.X + fog.Y + fog.Z > 0.05) Assert.That(deep.X + deep.Y + deep.Z, Is.GreaterThan(0.01), $"{name}: the deep colour is the water's, not black");
            // A pane has no waves: the wave normals change nothing.
            Assert.That((Pane(3, behind) - Pane(3, behind, 1, WaterSurface.Up)).Length, Is.LessThan(1e-12), name);
            // A sliver is nearly clear and a long path (150 thicknesses: 0.98^150 of what is behind comes through) nearly the deep colour.
            Assert.That((Pane(0.1, behind, 0) - behind).Length, Is.LessThan(Math.Max(0.05, 0.25 * (deep - behind).Length)),
                $"{name}: a sliver of water is nearly clear (the face reflects 2 % of the sky; the sun left out)");
            double far = Math.Min(WaterView.MaxPath, 150 / Math.Max(water.Thick, 1e-3));
            Assert.That((Pane(far, behind) - deep).Length, Is.LessThan((behind - deep).Length * 0.2 + 1e-6), $"{name}: a long path is the deep colour");
            // A surface over nothing is the same deep water under its reflection and glitter: what is behind does not show.
            var surface = WaterView.ShadeOverScene(new WaterView.SceneInputs(Down, 120, double.PositiveInfinity, 1, behind, w1, w2, w3), look, water, look, sky);
            var surfaceBlack = WaterView.ShadeOverScene(new WaterView.SceneInputs(Down, 120, double.PositiveInfinity, 1, new Vec3(0, 0, 0), w1, w2, w3), look, water, look, sky);
            Assert.That((surface - surfaceBlack).Length, Is.LessThan(1e-9), name);
            // Seen from below the surface (owner 2026-12-16): a 2 m layer climbing at 5 degrees is about 23 m of water to the top plane, where the ray
            // leaves into the air: tinted, not the deep colour; steeper, nearly clear.
            double slope = 5 * Math.PI / 180;
            var climb = new Vec3(Math.Cos(slope), 0, Math.Sin(slope));
            double layer = WaterView.PathToTop(18, 20, climb);
            Assert.That(layer, Is.EqualTo(2 / Math.Sin(slope)).Within(1e-9));
            Assert.That(WaterView.PathToTop(18, 20, side), Is.EqualTo(double.PositiveInfinity), "a ray that does not climb never reaches the top");
            var sky1 = new Vec3(0.55, 0.7, 0.9);
            var tinted = Pane(layer, sky1);
            if (water.Thick < 3) Assert.That((tinted - deep).Length, Is.GreaterThan(0.02), $"{name}: 23 m of water is not the deep colour");
            var steep = Pane(WaterView.PathToTop(19.5, 20, new Vec3(0, 0.5, Math.Sqrt(0.75))), sky1);
            Assert.That((steep - sky1).Length, Is.LessThan((tinted - sky1).Length + 1e-12), $"{name}: steeper, clearer");
        }
    }

    [Test]
    public void DepthCodesRoundTripWithinHalfACode() {
        for (double d = 0; d <= 64; d += 0.37) {
            double back = WaterView.DepthOf(WaterView.DepthCode(d) / 255d);
            double step = 64 * (2 * Math.Sqrt(d / 64) + 1d / 255) / 255; // the code's width at d
            Assert.That(back, Is.EqualTo(d).Within(step), $"{d}");
        }
        Assert.That(WaterView.DepthCode(1000), Is.EqualTo(255));
        Assert.That(WaterView.DepthCode(-3), Is.EqualTo(0));
    }

    // Owner 2026-12-16: Snell's law at the surface and the panes, the followed ray and the pane's surface ----------------------------

    /// <summary>A rectangle of the analytic scene the followed ray is found in, in eye-relative grid metres: the points <c>x</c> with
    /// <c>normal . x = offset</c> inside the box <c>[min, max]</c>. A camera ray from the eye meets the nearest; its view depth is along the camera's axis.</summary>
    internal readonly record struct Rect(Vec3 Normal, double Offset, Vec3 Min, Vec3 Max) {
        internal double Hit(Vec3 dir) {
            double dn = dir.Dot(Normal);
            if (dn == 0) return double.PositiveInfinity;
            double t = Offset / dn;
            if (!(t > 0)) return double.PositiveInfinity;
            var x = dir * t;
            const double e = 1e-9;
            return x.X >= Min.X - e && x.X <= Max.X + e && x.Y >= Min.Y - e && x.Y <= Max.Y + e && x.Z >= Min.Z - e && x.Z <= Max.Z + e ? t : double.PositiveInfinity;
        }
    }

    internal static Func<Vec3, double> SceneOf(IReadOnlyList<Rect> rects, Vec3 forward) => dir => {
        double t = double.PositiveInfinity;
        foreach (var rect in rects) t = Math.Min(t, rect.Hit(dir));
        return double.IsFinite(t) ? t * dir.Dot(forward) : double.PositiveInfinity;
    };

    private static readonly Vec3 Far = new(1e6, 1e6, 1e6);

    /// <summary>Snell's law: the bent ray keeps <c>sin i = n sin t</c> in the plane of incidence, a ray along the normal goes straight on, and seen through
    /// a pane the inside is compressed: a wall parallel to the pane is met nearer the perpendicular than the unbent ray would meet it (1 / n for small
    /// angles), so what is inside looks closer, and lines kink at the face.</summary>
    [Test]
    public void SnellBendsTheViewRayTowardTheNormalAtTheSurfaceAndThePanes() {
        var random = new Random(41);
        for (int i = 0; i < 200; ++i) {
            var normal = RandomNormal(random, 0.6);
            var v = new Vec3(random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1, -0.05 - random.NextDouble()).Normalized();
            if (v.Dot(normal) >= -1e-3) continue;
            var t = WaterView.Refract(v, normal);
            Assert.That(t.Length, Is.EqualTo(1).Within(1e-12));
            double sinI = Cross(v, normal).Length, sinT = Cross(t, normal).Length;
            Assert.That(sinI, Is.EqualTo(WaterView.Ior * sinT).Within(1e-12), "Snell");
            Assert.That(Cross(v, normal).Dot(t), Is.EqualTo(0).Within(1e-12), "in the plane of incidence");
            Assert.That(-t.Dot(normal), Is.GreaterThanOrEqualTo(-v.Dot(normal) - 1e-12), "toward the normal");
        }
        Assert.That((WaterView.Refract(Down, WaterSurface.Up) - Down).Length, Is.LessThan(1e-15));
        // Through a pane facing west (normal -x), at incidence a, a wall 50 m behind it is met at a lateral offset of 50 tan(t) instead of 50 tan(a).
        foreach (double degrees in new[] { 2.0, 20, 45, 70 }) {
            double a = degrees * Math.PI / 180;
            var t = WaterView.Refract(new Vec3(Math.Cos(a), Math.Sin(a), 0), new Vec3(-1, 0, 0));
            double ratio = (t.Y / t.X) / Math.Tan(a);
            Assert.That(ratio, Is.LessThan(1), $"{degrees} degrees: compressed");
            if (degrees < 5) Assert.That(ratio, Is.EqualTo(1 / WaterView.Ior).Within(2e-3), "1 / n for small angles");
        }
    }

    private static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    /// <summary>The followed ray (<see cref="WaterView.RefractedRay"/>): the bent ray marched to its first true hit. Over a flat or sloped bed
    /// the hit is the bent ray's own point within the last bisection; a shelf standing in front of the bent ray (a pit's rim) is passed behind, never taken
    /// for the hit; a hit above the water's plane, a march that leaves the screen, refraction off and a normal that faces away follow the page's rules.</summary>
    [Test]
    public void TheFollowedRayIsTheBentRayMarchedToItsFirstTrueHit() {
        var forward = new Vec3(0, Math.Cos(0.5), -Math.Sin(0.5));
        var v = new Vec3(0.1, Math.Cos(0.55), -Math.Sin(0.55)).Normalized();
        double h = 30, d = 12, distance = h / -v.Z;
        var bed = new Rect(WaterSurface.Up, -(h + d), Far * -1, Far);
        var followed = WaterView.RefractedRay(v, distance, forward, WaterSurface.Up, false, SceneOf(new[] { bed }, forward));
        var t = WaterView.Refract(v, WaterSurface.Up);
        Assert.That((followed.Refracted, followed.Reason), Is.EqualTo((true, "hit")));
        Assert.That((followed.Dir - t).Length, Is.LessThan(1e-12));
        double exact = d / -t.Z;
        var hit = v * distance + t * exact;
        // The last bisection brackets the crossing to MarchReach / (MarchSteps 2^RefineSteps) of the first guess (about 2 %).
        double bracket = WaterView.MarchReach / (WaterView.MarchSteps * Math.Pow(2, WaterView.RefineSteps));
        Assert.That((followed.Sample * bed.Hit(followed.Sample) - hit).Length, Is.LessThan(bracket * exact), "the sample is the bent ray's point on the bed");
        Assert.That(followed.Scene, Is.EqualTo(exact).Within(bracket * exact), "the bent ray's path to the bed");
        Assert.That(followed.Scene, Is.LessThan(d / -v.Z), "steeper in the water than in the air: a shorter path than the unbent ray's");
        // A bed sloping 25 degrees.
        double slope = 25 * Math.PI / 180;
        var tilted = new Vec3(0, -Math.Sin(slope), Math.Cos(slope));
        var point = v * distance + new Vec3(0, 0, -d);
        var sloped = new Rect(tilted, tilted.Dot(point), Far * -1, Far);
        double onSlope = (tilted.Dot(point) - tilted.Dot(v * distance)) / tilted.Dot(t);
        var slopeRay = WaterView.RefractedRay(v, distance, forward, WaterSurface.Up, false, SceneOf(new[] { sloped }, forward));
        Assert.That(slopeRay.Reason, Is.EqualTo("hit"));
        Assert.That((slopeRay.Sample * sloped.Hit(slopeRay.Sample) - (v * distance + t * onSlope)).Length, Is.LessThan(2 * bracket * onSlope), "over a sloped bed");
        // A pit: a shelf 1 m under the water up to 3 m short of the fragment, the pit's floor 25 m down beyond it. The bent ray runs down into the pit, behind
        // the shelf as the eye sees it: the shelf is never its hit (the owner's islands of rim pavement inside the pit's image).
        var p0 = v * distance;
        var shelf = new Rect(WaterSurface.Up, -(h + 1), new Vec3(-1e6, -1e6, -1e6), new Vec3(1e6, p0.Y - 3, 1e6));
        var floor = new Rect(WaterSurface.Up, -(h + 25), new Vec3(-1e6, p0.Y - 3, -1e6), Far);
        var wall = new Rect(new Vec3(0, -1, 0), -(p0.Y - 3), new Vec3(-1e6, -1e6, -(h + 25)), new Vec3(1e6, 1e6, -(h + 1)));
        var pit = WaterView.RefractedRay(v, distance, forward, WaterSurface.Up, false, SceneOf(new[] { shelf, floor, wall }, forward));
        if (pit.Refracted && double.IsFinite(pit.Scene)) {
            var seen = pit.Sample * new[] { shelf, floor, wall }.Min(r => r.Hit(pit.Sample));
            Assert.That(seen.Z, Is.LessThan(-(h + 1) - 0.5), $"the pit's image shows the pit, not the shelf's rim: {pit}");
        }
        Assert.That(pit.Reason, Is.Not.EqualTo("above"));
        // Off, or with a normal that faces away, the rules of the page: unbent, or bent at the flat water.
        var off = WaterView.RefractedRay(v, distance, forward, WaterSurface.Up, false, SceneOf(new[] { bed }, forward), on: false);
        Assert.That((off.Refracted, off.Reason), Is.EqualTo((false, "off")));
        Assert.That((off.Dir - v).Length, Is.EqualTo(0));
        Assert.That(off.Scene, Is.EqualTo(d / -v.Z).Within(1e-9));
        var away = WaterView.RefractedRay(v, distance, forward, new Vec3(0, 0.99, 0.141).Normalized(), false, SceneOf(new[] { bed }, forward));
        Assert.That((away.Dir - t).Length, Is.LessThan(1e-12), "a wave normal facing away bends at the flat water");
        // The bend's share (the page's eased plane share and screen-edge fade): none is the unbent ray, half lies between.
        var none = WaterView.RefractedRay(v, distance, forward, WaterSurface.Up, false, SceneOf(new[] { bed }, forward), share: 0);
        Assert.That((none.Dir - v).Length + (none.Sample - v).Length, Is.LessThan(1e-12));
        Assert.That(none.Scene, Is.EqualTo(d / -v.Z).Within(1e-9));
        var half = WaterView.RefractedRay(v, distance, forward, WaterSurface.Up, false, SceneOf(new[] { bed }, forward), fade: _ => 0.5);
        Assert.That(half.Scene, Is.GreaterThan(followed.Scene).And.LessThan(none.Scene));
        Assert.That((half.Dir - (v + t).Normalized()).Length, Is.LessThan(1e-12));
        // A march that leaves the screen: the unbent ray.
        var narrow = WaterView.RefractedRay(v, distance, forward, WaterSurface.Up, false, Screen(SceneOf(new[] { bed }, forward), v, Math.Cos(1e-3)));
        Assert.That((narrow.Refracted, narrow.Reason), Is.EqualTo((false, "offscreen")));
        // A pane facing west seen from 20 m: the back wall 60 m behind it is met nearer the perpendicular (the inside looks closer, compressed).
        var east = new Vec3(Math.Cos(0.4), Math.Sin(0.4), 0);
        var pane = WaterView.RefractedRay(east, 20 / east.X, new Vec3(1, 0, 0), new Vec3(-1, 0, 0), true,
            SceneOf(new[] { new Rect(new Vec3(1, 0, 0), 80, Far * -1, Far) }, new Vec3(1, 0, 0)));
        var back = pane.Sample * (80 / pane.Sample.X);
        Assert.That(pane.Refracted, Is.True);
        Assert.That(back.Y - 20 * Math.Tan(0.4), Is.LessThan(60 * Math.Tan(0.4) * 0.8), "the inside is compressed toward the perpendicular");
        Assert.That(pane.Scene, Is.EqualTo(60 / pane.Dir.X).Within(60 * bracket / pane.Dir.X));
        // Nothing drawn along the bent ray: the bent ray with nothing behind.
        var empty = WaterView.RefractedRay(east, 20 / east.X, new Vec3(1, 0, 0), new Vec3(-1, 0, 0), true, _ => double.PositiveInfinity);
        Assert.That((empty.Refracted, empty.Reason, double.IsPositiveInfinity(empty.Scene)), Is.EqualTo((true, "nothing", true)));
        foreach (var c in AboveCases()) {
            var f = WaterView.RefractedRay(c.View, c.Distance, c.Forward, c.Normal, false, SceneOf(c.Rects, c.Forward));
            Assert.That((f.Refracted, f.Reason), Is.EqualTo((false, "above")), "a hit above the water's plane: the unbent ray");
            Assert.That((f.Dir - c.View).Length, Is.EqualTo(0));
        }
    }

    /// <summary>The second bend (<see cref="WaterView.LeaveWater"/>, owner 2026-12-16): Snell's law from the water into the air, the reverse of the first
    /// (a ray bent in and bent out again is the ray it was), and total internal reflection beyond the critical angle, mirrored about the normal.</summary>
    [Test]
    public void ARayLeavingThroughTheTopIsBentAgainOrTotallyReflected() {
        var random = new Random(43);
        double critical = Math.Asin(1 / WaterView.Ior);
        for (int i = 0; i < 200; ++i) {
            var n = RandomNormal(random, 0.3);
            var air = new Vec3(random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1, -0.1 - random.NextDouble()).Normalized();
            if (air.Dot(n) >= -1e-3) continue;
            // Into the water through the surface (pointing down), then out again upward: reverse the bent ray and leave.
            var inWater = WaterView.Refract(air, n);
            var (back, reflected) = WaterView.LeaveWater(inWater * -1, n);
            Assert.That(reflected, Is.False, "a ray that came in goes out");
            Assert.That((back + air).Length, Is.LessThan(1e-9), "the second bend undoes the first");
        }
        foreach (double degrees in new[] { 10.0, 30, 45, 48, 49, 60, 80 }) {
            double fromNormal = degrees * Math.PI / 180;
            var t = new Vec3(Math.Sin(fromNormal), 0, Math.Cos(fromNormal));
            var (dir, reflected) = WaterView.LeaveWater(t, WaterSurface.Up);
            Assert.That(reflected, Is.EqualTo(fromNormal > critical), $"{degrees} degrees from the normal (critical {critical * 180 / Math.PI:F2})");
            Assert.That(dir.Length, Is.EqualTo(1).Within(1e-12));
            if (reflected) Assert.That((dir - new Vec3(t.X, t.Y, -t.Z)).Length, Is.LessThan(1e-12), "mirrored in the plane");
            else Assert.That(Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y), Is.EqualTo(WaterView.Ior * Math.Sin(fromNormal)).Within(1e-12), "sin t = n sin i");
        }
    }

    private static Vec3 Round9(Vec3 x) => new(Math.Round(x.X, 9), Math.Round(x.Y, 9), Math.Round(x.Z, 9));

    internal readonly record struct RayCase(Vec3 View, double Distance, Vec3 Forward, Vec3 Normal, bool Pane, Rect[] Rects, double Cone = -1);

    /// <summary>A screen: the view depth is read only for camera rays within the cone of cosine <paramref name="cone"/> about the camera's axis (NaN off it).</summary>
    internal static Func<Vec3, double> Screen(Func<Vec3, double> scene, Vec3 forward, double cone) => dir => dir.Dot(forward) < cone ? double.NaN : scene(dir);

    /// <summary>Low views onto water 200 m below the eye whose wave normal leans toward the eye so steeply that the bent ray runs flatter than the view
    /// (its march climbs the screen to farther pixels), with a plank floating just more than the plane's tolerance above the water beyond the fragment
    /// (it does not cover the fragment's own pixel): far off, the march's thickness lets the bent ray, still under the water, take the plank for its hit;
    /// the hit lies above the water's plane, so the unbent ray is followed. (A plank nearer than the fragment is never a hit: the ray only gains depth.)
    /// The plank's place is searched for each view.</summary>
    internal static IEnumerable<RayCase> AboveCases() {
        double h = 200;
        foreach (var (pitch, heading, lean) in new[] { (0.28, 0.0, 9.0), (0.3, 0.4, 8.0), (0.33, 1.2, 7.0), (0.3, -0.3, 9.0) }) {
            var forward = Round9(new Vec3(Math.Sin(heading) * Math.Cos(pitch), Math.Cos(heading) * Math.Cos(pitch), -Math.Sin(pitch)));
            var v = forward;
            double distance = Math.Round(h / -v.Z, 9), fragZ = distance * v.Dot(forward);
            var across = Round9(new Vec3(Math.Sin(heading), Math.Cos(heading), 0));
            var normal = Round9(new Vec3(-across.X * lean, -across.Y * lean, 1).Normalized());
            var p0 = v * distance;
            var bed = new Rect(WaterSurface.Up, -h - 6, Far * -1, Far);
            double lift = Math.Round(WaterView.PlaneToleranceAt(fragZ) + 0.05, 9);
            RayCase? found = null;
            for (int k = 0; k <= 200 && found is null; ++k) {
                double near = Math.Round(across.Dot(p0) + 0.5 + k * 0.05, 9);
                // The plank: `lift` above the water, from `near` to 3 m beyond it along the heading, 4 m wide.
                var side = new Vec3(across.Y, -across.X, 0);
                var plank = new PlankRect(across, side, near, near + 3, side.Dot(p0) - 2, side.Dot(p0) + 2, -h + lift);
                var rects = new[] { bed, plank.Rect };
                var scene = SceneOf(rects, forward);
                if (!(scene(v) > fragZ + 0.01)) continue;
                var c = new RayCase(v, distance, forward, normal, false, rects);
                if (WaterView.RefractedRay(v, distance, forward, normal, false, scene).Reason == "above") found = c;
            }
            if (found is not RayCase above) throw new InvalidOperationException($"no plank place gives an above-plane hit at pitch {pitch}");
            yield return above;
        }
    }

    /// <summary>A horizontal plank as an axis-aligned rectangle: only headings of 0 (along y) are boxes, so the plank is built in the heading's own
    /// frame and given as the box that holds it, which for these cases is the plank itself (its long side is along y or x).</summary>
    private readonly record struct PlankRect(Vec3 Along, Vec3 Side, double From, double To, double Left, double Right, double Height) {
        internal Rect Rect {
            get {
                var corners = new[] { Along * From + Side * Left, Along * From + Side * Right, Along * To + Side * Left, Along * To + Side * Right };
                return new Rect(WaterSurface.Up, Height, new Vec3(Math.Round(corners.Min(c => c.X), 9), Math.Round(corners.Min(c => c.Y), 9), -1e6),
                    new Vec3(Math.Round(corners.Max(c => c.X), 9), Math.Round(corners.Max(c => c.Y), 9), 1e6));
            }
        }
    }

    /// <summary>The pane's surface: the air-water Fresnel reflectance (2 % straight on, all of it at grazing), the sky it reflects stronger toward grazing,
    /// no waves, a faint sun specular, and the meniscus along the top edge; still clear water straight on.</summary>
    [Test]
    public void APaneIsAFlatInterfaceWithFresnelReflectionAndAMeniscus() {
        double r0 = (WaterView.Ior - 1) / (WaterView.Ior + 1);
        Assert.That(WaterView.Fresnel(1), Is.EqualTo(r0 * r0).Within(1e-12));
        Assert.That(WaterView.Fresnel(0), Is.EqualTo(1).Within(1e-12));
        for (double c = 0.05; c <= 1; c += 0.05) Assert.That(WaterView.Fresnel(c), Is.LessThan(WaterView.Fresnel(c - 0.05)));
        Assert.That(WaterView.MeniscusWeight(0, 0.001), Is.EqualTo(WaterView.MeniscusStrength));
        Assert.That(WaterView.MeniscusWeight(WaterView.MeniscusWidth, 0.001), Is.EqualTo(0));
        Assert.That(WaterView.MeniscusWeight(0.2, 1), Is.GreaterThan(0), "at least a pixel and a half wide");
        var frame = EnvironmentFrame.Default;
        var codes = AerialLook.Derive(frame, TestSalt.Value);
        var look = codes.Decode(); var water = codes.Water.Decode(); var sky = AerialSky.Table(frame, TestSalt.Value);
        var behind = new Vec3(0.55, 0.45, 0.3);
        var face = new Vec3(-1, 0, 0);
        Vec3 Pane(Vec3 view, double path, double meniscus = 0, double lit = 1) =>
            WaterView.ShadeOverScene(new WaterView.SceneInputs(view, 30, path, lit, behind, WaterSurface.Up, WaterSurface.Up, WaterSurface.Up, true, face, meniscus), look, water, look, sky);
        var straight = new Vec3(1, 0, 0);
        Assert.That((Pane(straight, 0.1) - behind).Length, Is.LessThan(0.05), "straight on, a sliver of water is nearly clear (2 % of the sky reflected)");
        double Toward(Vec3 c) => (c - behind).Length;
        var grazing = new Vec3(Math.Cos(1.45), Math.Sin(1.45), 0);
        Assert.That(Toward(Pane(grazing, 0.1)), Is.GreaterThan(Toward(Pane(straight, 0.1)) + 0.05), "at grazing the sky's reflection shows");
        Assert.That(Pane(straight, 3, 0.6), Is.Not.EqualTo(Pane(straight, 3, 0)), "the meniscus");
        // No waves: the wave inputs change nothing on a pane.
        var tilted = WaterView.ShadeOverScene(new WaterView.SceneInputs(straight, 30, 3, 1, behind, RandomNormal(new Random(5), 0.4), WaterSurface.Up, WaterSurface.Up, true, face), look, water, look, sky);
        Assert.That((tilted - Pane(straight, 3)).Length, Is.LessThan(1e-12));
    }

    // Golden vectors for the page's JavaScript mirror ------------------------------------------------------------------------------------

    private static string GoldenPath() {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Anaximander.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("repository root"), "eng", "map-demo", "testdata", "water-golden.json");
    }

    /// <summary>The golden vectors: shipped looks (aerial and water codes), the default's sky table and page evaluations by this reference.</summary>
    internal static byte[] Golden() {
        var frames = AerialLookTests.Frames().ToList();
        var looks = frames.Select(f => AerialLook.Derive(f.Frame, TestSalt.Value)).ToList();
        var sky = AerialSky.Table(EnvironmentFrame.Default, TestSalt.Value);
        var voidLook = AerialLook.Derive(EnvironmentFrame.Default, TestSalt.Value).Decode();
        var random = new Random(7);
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true })) {
            w.WriteStartObject();
            w.WriteString("note", "Generated by UnitTests.Eep.WaterViewTests; checked by it and by eng/map-demo/view3d-water.test.js. Regenerate with ANAX_WRITE_GOLDEN=1.");
            void Ints(string n, IEnumerable<int> v) { w.WriteStartArray(n); foreach (int x in v) w.WriteNumberValue(x); w.WriteEndArray(); }
            void Vec(string n, Vec3 v) { w.WriteStartArray(n); w.WriteNumberValue(Math.Round(v.X, 12)); w.WriteNumberValue(Math.Round(v.Y, 12)); w.WriteNumberValue(Math.Round(v.Z, 12)); w.WriteEndArray(); }
            w.WriteStartArray("looks");
            foreach (var (l, i) in looks.Select((l, i) => (l, i))) {
                w.WriteStartObject();
                w.WriteString("name", frames[i].Name);
                Ints("ext", l.Ext); Ints("scatter", l.Scatter); w.WriteNumber("reach", l.Reach); Ints("light", l.Light); Ints("tone", l.Tone); w.WriteNumber("hdr", l.Hdr);
                w.WriteStartObject("water");
                Ints("fog", l.Water.Fog); w.WriteNumber("thick", l.Water.Thick); Ints("reflect", l.Water.Reflect); Ints("lean", l.Water.Lean); Ints("sun", l.Water.Sun); Ints("glint", l.Water.Glint);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("void", 0);
            w.WriteStartArray("sky"); foreach (byte b in sky) w.WriteNumberValue(b); w.WriteEndArray();
            w.WriteStartArray("cases");
            for (int c = 0; c < 64; ++c) {
                int index = c % looks.Count;
                double pitch = c % 8 == 0 ? Math.PI / 2 : 0.02 + random.NextDouble() * (Math.PI / 2 - 0.02), heading = random.NextDouble() * 2 * Math.PI;
                var view = new Vec3(Math.Round(Math.Sin(heading) * Math.Cos(pitch), 9), Math.Round(Math.Cos(heading) * Math.Cos(pitch), 9), Math.Round(-Math.Sin(pitch), 9));
                double distance = Math.Round(Math.Pow(10, 1 + random.NextDouble() * 3), 6), depth = Math.Round(random.NextDouble() * 30, 6), lit = Math.Round(random.NextDouble(), 6);
                var bed = new Vec3(random.Next(256) / 255d, random.Next(256) / 255d, random.Next(256) / 255d);
                Vec3 Normal() { var n = RandomNormal(random, 0.3); return new Vec3(Math.Round(n.X, 9), Math.Round(n.Y, 9), Math.Round(n.Z, 9)); }
                var w1 = Normal(); var w2 = Normal(); var w3 = Normal();
                var result = WaterView.Shade(new WaterView.Inputs(view, distance, depth, lit, bed, w1, w2, w3), looks[index].Decode(), looks[index].Water.Decode(), voidLook, sky);
                w.WriteStartObject();
                w.WriteNumber("look", index);
                Vec("view", view); w.WriteNumber("distance", distance); w.WriteNumber("depth", depth); w.WriteNumber("lit", lit); Vec("bed", bed);
                Vec("w1", w1); Vec("w2", w2); Vec("w3", w3);
                Vec("target", result.Target); w.WriteNumber("alpha", Math.Round(result.Alpha, 12)); Vec("color", result.Color);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // The path along the view ray to the scene behind (read from the scene depth), with the bed picture trusted by BedTrust.
            w.WriteStartArray("paths");
            for (int c = 0; c < 48; ++c) {
                int index = c % looks.Count;
                double pitch = c % 6 == 0 ? Math.PI / 2 : 0.1 + random.NextDouble() * (Math.PI / 2 - 0.1), heading = random.NextDouble() * 2 * Math.PI;
                var view = new Vec3(Math.Round(Math.Sin(heading) * Math.Cos(pitch), 9), Math.Round(Math.Cos(heading) * Math.Cos(pitch), 9), Math.Round(-Math.Sin(pitch), 9));
                double distance = Math.Round(Math.Pow(10, 1 + random.NextDouble() * 3), 6), depth = Math.Round(random.NextDouble() * 30, 6), lit = Math.Round(random.NextDouble(), 6);
                // Every third case sees what the flat bed gives (trusted), the others something nearer or farther.
                double flat = Math.Clamp(Math.Max(depth, WaterView.MinThickness) / Math.Max(-view.Z, WaterView.MinDown), WaterView.MinThickness, WaterView.MaxPath);
                double path = Math.Round(c % 3 == 0 ? flat : flat * (0.05 + random.NextDouble() * 2), 6);
                var bed = new Vec3(random.Next(256) / 255d, random.Next(256) / 255d, random.Next(256) / 255d);
                Vec3 Normal() { var n = RandomNormal(random, 0.3); return new Vec3(Math.Round(n.X, 9), Math.Round(n.Y, 9), Math.Round(n.Z, 9)); }
                var w1 = Normal(); var w2 = Normal(); var w3 = Normal();
                var result = WaterView.Shade(new WaterView.Inputs(view, distance, depth, lit, bed, w1, w2, w3, path), looks[index].Decode(), looks[index].Water.Decode(), voidLook, sky);
                w.WriteStartObject();
                w.WriteNumber("look", index);
                Vec("view", view); w.WriteNumber("distance", distance); w.WriteNumber("depth", depth); w.WriteNumber("lit", lit); w.WriteNumber("path", path); Vec("bed", bed);
                Vec("w1", w1); Vec("w2", w2); Vec("w3", w3);
                Vec("target", result.Target); w.WriteNumber("alpha", Math.Round(result.Alpha, 12)); Vec("color", result.Color);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // ADR 0070: the ocean, bottomless, with the waves flattened by the ripple strength.
            w.WriteNumber("oceanDepth", WaterView.OceanDepth); w.WriteNumber("farRipple", WaterView.FarRipple);
            w.WriteStartArray("ocean");
            for (int c = 0; c < 24; ++c) {
                double pitch = 0.02 + random.NextDouble() * (Math.PI / 2 - 0.02), heading = random.NextDouble() * 2 * Math.PI;
                var view = new Vec3(Math.Round(Math.Sin(heading) * Math.Cos(pitch), 9), Math.Round(Math.Cos(heading) * Math.Cos(pitch), 9), Math.Round(-Math.Sin(pitch), 9));
                double distance = Math.Round(Math.Pow(10, 1 + random.NextDouble() * 4), 6), lit = Math.Round(random.NextDouble(), 6);
                double ripple = c % 6 == 0 ? 0 : c % 6 == 1 ? 1 : Math.Round(random.NextDouble(), 6);
                Vec3 Normal() { var n = RandomNormal(random, 0.3); return new Vec3(Math.Round(n.X, 9), Math.Round(n.Y, 9), Math.Round(n.Z, 9)); }
                var w1 = Normal(); var w2 = Normal(); var w3 = Normal();
                // The ocean is seen under the grid default's look, which is the void's (look 0 of the golden file).
                var target = WaterView.ShadeOcean(new WaterView.Inputs(view, distance, 0, lit, new Vec3(0, 0, 0), w1, w2, w3), ripple, voidLook, looks[0].Water.Decode(), voidLook, sky);
                w.WriteStartObject();
                Vec("view", view); w.WriteNumber("distance", distance); w.WriteNumber("lit", lit); w.WriteNumber("ripple", ripple);
                Vec("w1", w1); Vec("w2", w2); Vec("w3", w3);
                Vec("target", target);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // ADR 0076: the three.js page's water over the scene it reads (ShadeOverScene): the path to what is drawn behind, or null for nothing
            // behind (infinitely deep), the colour behind, and side panes (every fourth case).
            w.WriteStartArray("scene");
            for (int c = 0; c < 64; ++c) {
                int index = c % looks.Count;
                bool pane = c % 4 == 3;
                double pitch = pane ? -0.6 + random.NextDouble() * 1.2 : c % 8 == 0 ? Math.PI / 2 : 0.02 + random.NextDouble() * (Math.PI / 2 - 0.02);
                double heading = random.NextDouble() * 2 * Math.PI;
                var view = new Vec3(Math.Round(Math.Sin(heading) * Math.Cos(pitch), 9), Math.Round(Math.Cos(heading) * Math.Cos(pitch), 9), Math.Round(-Math.Sin(pitch), 9));
                double distance = Math.Round(Math.Pow(10, 1 + random.NextDouble() * 3), 6), lit = Math.Round(random.NextDouble(), 6);
                double? path = c % 5 == 2 ? null : Math.Round(Math.Pow(10, -1.2 + random.NextDouble() * 4), 6);
                var behind = new Vec3(random.Next(256) / 255d, random.Next(256) / 255d, random.Next(256) / 255d);
                Vec3 Normal() { var n = RandomNormal(random, 0.3); return new Vec3(Math.Round(n.X, 9), Math.Round(n.Y, 9), Math.Round(n.Z, 9)); }
                var w1 = Normal(); var w2 = Normal(); var w3 = Normal();
                var target = WaterView.ShadeOverScene(new WaterView.SceneInputs(view, distance, path ?? double.PositiveInfinity, lit, behind, w1, w2, w3, pane),
                    looks[index].Decode(), looks[index].Water.Decode(), voidLook, sky);
                w.WriteStartObject();
                w.WriteNumber("look", index);
                Vec("view", view); w.WriteNumber("distance", distance); w.WriteNumber("lit", lit);
                if (path is double p) w.WriteNumber("path", p); else w.WriteNull("path");
                Vec("behind", behind); w.WriteBoolean("pane", pane);
                Vec("w1", w1); Vec("w2", w2); Vec("w3", w3);
                Vec("target", target);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // Owner 2026-12-16: a pane seen from below the surface. The ray climbs from where it enters the pane (`height`) to the water's top
            // plane (`top`) and leaves into the air there: the path is PathToTop and what shows is what lies beyond (here a colour, as the sky would be).
            w.WriteStartArray("climbing");
            for (int c = 0; c < 16; ++c) {
                int index = c % looks.Count;
                double pitch = (1 + random.NextDouble() * 59) * Math.PI / 180, heading = random.NextDouble() * 2 * Math.PI;
                var view = new Vec3(Math.Round(Math.Sin(heading) * Math.Cos(pitch), 9), Math.Round(Math.Cos(heading) * Math.Cos(pitch), 9), Math.Round(Math.Sin(pitch), 9));
                double top = Math.Round(20 + random.NextDouble() * 40, 6), height = Math.Round(top - Math.Pow(10, -1 + random.NextDouble() * 2), 6);
                double distance = Math.Round(Math.Pow(10, 1 + random.NextDouble() * 2), 6);
                var behind = new Vec3(random.Next(256) / 255d, random.Next(256) / 255d, random.Next(256) / 255d);
                double path = WaterView.PathToTop(height, top, view);
                var target = WaterView.ShadeOverScene(new WaterView.SceneInputs(view, distance, path, 0, behind, WaterSurface.Up, WaterSurface.Up, WaterSurface.Up, true),
                    looks[index].Decode(), looks[index].Water.Decode(), voidLook, sky);
                w.WriteStartObject();
                w.WriteNumber("look", index);
                Vec("view", view); w.WriteNumber("distance", distance); w.WriteNumber("height", height); w.WriteNumber("top", top); w.WriteNumber("path", path);
                Vec("behind", behind);
                Vec("target", target);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // Owner 2026-12-16: the followed ray (RefractedRay) in analytic scenes of rectangles (eye-relative grid metres): `surface` views
            // through a wave normal onto a bed (some sloped, some with a wall), `pane` views through a pane's face onto a back wall and a bed (some onto
            // nothing), and `fallback` views whose refracted sample lies in front of the water.
            w.WriteStartArray("refraction");
            double R(double x, int digits = 9) => Math.Round(x, digits);
            Vec3 RV(Vec3 x) => new(R(x.X), R(x.Y), R(x.Z));
            void Rects(IEnumerable<Rect> rects) {
                w.WriteStartArray("rects");
                foreach (var r in rects) { w.WriteStartObject(); Vec("normal", r.Normal); w.WriteNumber("offset", r.Offset); Vec("min", r.Min); Vec("max", r.Max); w.WriteEndObject(); }
                w.WriteEndArray();
            }
            void Ray(string kind, RayCase c) {
                var scene = SceneOf(c.Rects, c.Forward);
                var followed = WaterView.RefractedRay(c.View, c.Distance, c.Forward, c.Normal, c.Pane, c.Cone > -1 ? Screen(scene, c.View, c.Cone) : scene);
                w.WriteStartObject();
                w.WriteString("kind", kind);
                Vec("view", c.View); w.WriteNumber("distance", c.Distance); Vec("forward", c.Forward); Vec("normal", c.Normal); w.WriteBoolean("pane", c.Pane);
                Rects(c.Rects);
                if (c.Cone > -1) w.WriteNumber("cone", c.Cone); else w.WriteNull("cone");
                Vec("dir", followed.Dir);
                if (double.IsFinite(followed.Scene)) w.WriteNumber("scene", Math.Round(followed.Scene, 9)); else w.WriteNull("scene");
                Vec("sample", followed.Sample); w.WriteBoolean("refracted", followed.Refracted); w.WriteString("reason", followed.Reason);
                w.WriteEndObject();
            }
            for (int c = 0; c < 16; ++c) {
                double pitch = (5 + random.NextDouble() * 75) * Math.PI / 180, heading = random.NextDouble() * 2 * Math.PI;
                var forward = RV(new Vec3(Math.Sin(heading) * Math.Cos(pitch), Math.Cos(heading) * Math.Cos(pitch), -Math.Sin(pitch)));
                var view = RV(new Vec3(forward.X + (random.NextDouble() - 0.5) * 0.4, forward.Y + (random.NextDouble() - 0.5) * 0.4, forward.Z + (random.NextDouble() - 0.5) * 0.2).Normalized());
                if (view.Z > -0.03) view = RV(new Vec3(view.X, view.Y, -0.03).Normalized());
                double h = R(2 + random.NextDouble() * 98, 6), depth = R(0.5 + random.NextDouble() * 30, 6), distance = R(h / -view.Z, 9);
                var normal = RV(WaterView.SurfaceNormal(RandomNormal(random, 0.3), RandomNormal(random, 0.3), RandomNormal(random, 0.3), looks[c % looks.Count].Water.Decode()));
                double slope = c % 3 == 0 ? 0 : (random.NextDouble() - 0.5) * 0.8, turn = random.NextDouble() * 2 * Math.PI;
                var bedNormal = RV(new Vec3(Math.Sin(slope) * Math.Cos(turn), Math.Sin(slope) * Math.Sin(turn), Math.Cos(slope)));
                var rects = new List<Rect> { new(bedNormal, R(bedNormal.Dot(view * distance + new Vec3(0, 0, -depth))), Far * -1, Far) };
                if (c % 4 == 1) {
                    // A wall across the view a little beyond the fragment, from the bed up to the water.
                    var across = RV(new Vec3(view.X, view.Y, 0).Normalized());
                    double at = R(across.Dot(view * distance) + 2 + random.NextDouble() * 20);
                    rects.Add(new Rect(across, at, new Vec3(-1e6, -1e6, R(-h - depth - 5)), new Vec3(1e6, 1e6, R(-h))));
                }
                Ray("surface", new RayCase(view, distance, forward, normal, false, rects.ToArray()));
            }
            for (int c = 0; c < 10; ++c) {
                // A pane facing west (its face at x = along), seen from the eye at the origin; a back wall `width` metres behind it and the bed `bed` metres down.
                double yaw = (random.NextDouble() - 0.5) * 2.4, pitch = (random.NextDouble() - 0.5) * 0.6;
                var forward = RV(new Vec3(Math.Cos(yaw) * Math.Cos(pitch), Math.Sin(yaw) * Math.Cos(pitch), Math.Sin(pitch)));
                var view = RV(new Vec3(forward.X + (random.NextDouble() - 0.5) * 0.3, forward.Y + (random.NextDouble() - 0.5) * 0.3, forward.Z + (random.NextDouble() - 0.5) * 0.3).Normalized());
                if (view.X < 0.2) view = RV(new Vec3(0.2, view.Y, view.Z).Normalized());
                double along = R(5 + random.NextDouble() * 60, 6), width = R(10 + random.NextDouble() * 250, 6), bed = R(-1 - random.NextDouble() * 15, 6);
                double distance = R(along / view.X, 9);
                var rects = c % 5 == 4 ? new Rect[0] : new[] { new Rect(new Vec3(1, 0, 0), along + width, Far * -1, Far), new Rect(WaterSurface.Up, bed, new Vec3(along, -1e6, -1e6), Far) };
                Ray("pane", new RayCase(view, distance, forward, new Vec3(-1, 0, 0), true, rects));
            }
            // Owner 2026-12-16: hits above the water's plane (the unbent ray), marches that leave the screen (a screen of one direction:
            // the unbent ray), and pits whose rim stands in front of the bent ray (passed behind, never taken for the hit).
            foreach (var c in AboveCases()) Ray("above", c);
            foreach (var c in OffscreenCases()) Ray("offscreen", c);
            foreach (var c in PitCases()) Ray("pit", c);
            w.WriteEndArray();
            // The pane's surface: the Fresnel reflection of the sky, the faint sun specular and the meniscus, at face normals turned to the eye.
            w.WriteStartArray("paneSurface");
            for (int c = 0; c < 24; ++c) {
                int index = c % looks.Count;
                double pitch = (random.NextDouble() - 0.5) * 1.2, heading = random.NextDouble() * 2 * Math.PI;
                var view = RV(new Vec3(Math.Sin(heading) * Math.Cos(pitch), Math.Cos(heading) * Math.Cos(pitch), Math.Sin(pitch)));
                var axes = new[] { new Vec3(1, 0, 0), new Vec3(-1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, -1, 0) };
                var normal = axes.OrderBy(a => a.Dot(view)).First();
                double distance = R(Math.Pow(10, 0.5 + random.NextDouble() * 2.5), 6), lit = R(random.NextDouble(), 6);
                double? path = c % 6 == 5 ? null : R(Math.Pow(10, -1 + random.NextDouble() * 3), 6);
                double meniscus = c % 3 == 0 ? 0 : c % 3 == 1 ? WaterView.MeniscusStrength : R(random.NextDouble() * WaterView.MeniscusStrength, 6);
                var behind = new Vec3(random.Next(256) / 255d, random.Next(256) / 255d, random.Next(256) / 255d);
                var target = WaterView.ShadeOverScene(new WaterView.SceneInputs(view, distance, path ?? double.PositiveInfinity, lit, behind, WaterSurface.Up, WaterSurface.Up,
                    WaterSurface.Up, true, normal, meniscus), looks[index].Decode(), looks[index].Water.Decode(), voidLook, sky);
                w.WriteStartObject();
                w.WriteNumber("look", index);
                Vec("view", view); Vec("normal", normal); w.WriteNumber("distance", distance); w.WriteNumber("lit", lit);
                if (path is double p) w.WriteNumber("path", p); else w.WriteNull("path");
                w.WriteNumber("meniscus", meniscus); Vec("behind", behind);
                Vec("target", target);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // Owner 2026-12-16: the second bend (LeaveWater) at climbing rays and upward normals, some beyond the critical angle.
            var leaveRandom = new Random(11);
            w.WriteStartArray("leave");
            for (int c = 0; c < 24; ++c) {
                double fromNormal = (c % 2 == 0 ? 5 + leaveRandom.NextDouble() * 40 : 50 + leaveRandom.NextDouble() * 38) * Math.PI / 180, turn = leaveRandom.NextDouble() * 2 * Math.PI;
                var n = RV(c % 3 == 0 ? WaterSurface.Up : RandomNormal(leaveRandom, 0.25));
                var t = RV(new Vec3(Math.Sin(fromNormal) * Math.Cos(turn), Math.Sin(fromNormal) * Math.Sin(turn), Math.Cos(fromNormal)).Normalized());
                var (dir, reflected) = WaterView.LeaveWater(t, n);
                w.WriteStartObject();
                Vec("t", t); Vec("normal", n); Vec("dir", dir); w.WriteBoolean("reflected", reflected);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // The whole followed path (FollowWater): a march hit through the surface, the second bend into the air from below a pane (to what stands above,
            // or the sky), total internal reflection from below a pane (on to the bed), and a ray leaving a raised water's open face over the void onto the ocean.
            w.WriteStartArray("followed");
            foreach (var (kind, c) in FollowCases()) {
                var scene = SceneOf(c.Rects, c.Forward);
                var traced = WaterView.FollowWater(c.View, c.Distance, c.Forward, c.Normal, c.Pane, c.Eye, c.Top, c.Ocean, scene, c.WaterIn, _ => c.ExitNormal, c.VoidAt);
                w.WriteStartObject();
                w.WriteString("kind", kind);
                Vec("view", c.View); w.WriteNumber("distance", c.Distance); Vec("forward", c.Forward); Vec("normal", c.Normal); w.WriteBoolean("pane", c.Pane);
                Vec("eye", c.Eye); w.WriteNumber("top", c.Top);
                if (double.IsFinite(c.Ocean)) w.WriteNumber("ocean", c.Ocean); else w.WriteNull("ocean");
                Rects(c.Rects);
                w.WriteStartArray("columns");
                foreach (var (x, y, water) in c.Columns) { w.WriteStartObject(); w.WriteNumber("x", x); w.WriteNumber("y", y); w.WriteNumber("water", water); w.WriteEndObject(); }
                w.WriteEndArray();
                Vec("exitNormal", c.ExitNormal);
                if (double.IsFinite(traced.Length)) w.WriteNumber("path", Math.Round(traced.Length, 9)); else w.WriteNull("path");
                w.WriteBoolean("seen", traced.Seen); w.WriteString("behind", traced.Behind);
                Vec("sample", traced.Sample); Vec("dir", traced.Dir); w.WriteNumber("oceanDistance", Math.Round(traced.OceanDistance, 9));
                w.WriteString("reason", traced.Ray.Reason); w.WriteBoolean("bent", traced.Bent); w.WriteBoolean("reflected", traced.Reflected);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // The bed trace (BedRay, and FollowWater with the bed) over a tile's analytic bed (a base height with raised boxes, grid metres):
            // a bed hit, a structure nearer than the bed, a structure hidden behind an occluder above the water (the bed's hit stands), the edge fade
            // where the trace leaves the tile, and total internal reflection onto the bed.
            w.WriteStartArray("bed");
            foreach (var (kind, c) in BedCases()) {
                var f = c.Follow;
                var scene = SceneOf(f.Rects, f.Forward);
                var bed = c.Bed();
                var ray = WaterView.BedRay(f.View, f.Distance, f.Forward, f.Normal, f.Pane, f.Eye, f.Top, scene, bed, out var bedPoint, out string tracedKind);
                var traced = WaterView.FollowWater(f.View, f.Distance, f.Forward, f.Normal, f.Pane, f.Eye, f.Top, f.Ocean, scene, f.WaterIn, _ => f.ExitNormal, f.VoidAt,
                    bed: bed);
                w.WriteStartObject();
                w.WriteString("kind", kind);
                Vec("view", f.View); w.WriteNumber("distance", f.Distance); Vec("forward", f.Forward); Vec("normal", f.Normal); w.WriteBoolean("pane", f.Pane);
                Vec("eye", f.Eye); w.WriteNumber("top", f.Top);
                Rects(f.Rects);
                w.WriteStartObject("bed");
                w.WriteNumber("x0", c.X0); w.WriteNumber("y0", c.Y0); w.WriteNumber("size", c.Size); w.WriteNumber("base", c.Base);
                w.WriteStartArray("boxes");
                foreach (var (bx0, by0, bx1, by1, height) in c.Boxes) {
                    w.WriteStartObject(); w.WriteNumber("x0", bx0); w.WriteNumber("y0", by0); w.WriteNumber("x1", bx1); w.WriteNumber("y1", by1); w.WriteNumber("height", height);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteStartArray("columns");
                foreach (var (x, y, water) in f.Columns) { w.WriteStartObject(); w.WriteNumber("x", x); w.WriteNumber("y", y); w.WriteNumber("water", water); w.WriteEndObject(); }
                w.WriteEndArray();
                Vec("exitNormal", f.ExitNormal);
                w.WriteString("reason", ray.Reason); w.WriteString("traced", tracedKind); Vec("dir", ray.Dir);
                if (double.IsFinite(ray.Scene)) w.WriteNumber("scene", Math.Round(ray.Scene, 9)); else w.WriteNull("scene");
                Vec("sample", ray.Sample); w.WriteBoolean("refracted", ray.Refracted); w.WriteNumber("share", Math.Round(ray.Share, 12));
                if (bedPoint is Vec3 bp) Vec("bedPoint", bp); else w.WriteNull("bedPoint");
                w.WriteStartObject("followed");
                if (double.IsFinite(traced.Length)) w.WriteNumber("path", Math.Round(traced.Length, 9)); else w.WriteNull("path");
                w.WriteBoolean("seen", traced.Seen); w.WriteString("behind", traced.Behind); w.WriteBoolean("reflected", traced.Reflected);
                Vec("sample", traced.Sample); Vec("dir", traced.Dir); Vec("bedPoint", traced.BedPoint); w.WriteNumber("share", Math.Round(traced.Share, 12));
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // The glitter. The slope variance a normal map's mip levels lose (a small seeded map, with its bytes, and the renderer's own map),
            // the mip level a layer is read at, and the water over the scene with the glitter's lobe widened by a lost variance.
            w.WriteStartObject("glint");
            const int smallSize = 8;
            var smallRgb = new byte[smallSize * smallSize * 3];
            for (int i = 0; i < smallSize * smallSize; ++i) { smallRgb[3 * i] = (byte)random.Next(80, 177); smallRgb[3 * i + 1] = (byte)random.Next(80, 177); smallRgb[3 * i + 2] = 250; }
            void Table(string n, double[] t) { w.WriteStartArray(n); foreach (double x in t) w.WriteNumberValue(Math.Round(x, 15)); w.WriteEndArray(); }
            w.WriteStartObject("small");
            w.WriteNumber("size", smallSize); Ints("rgb", smallRgb.Select(b => (int)b)); Table("table", WaterView.LostVariance(smallRgb, smallSize));
            w.WriteEndObject();
            var mapTable = WaterView.LostVariance(Anaximander.Tiles3D.WaterNormalTexture.Rgb(), Anaximander.Tiles3D.WaterNormalTexture.Size);
            w.WriteStartObject("map");
            w.WriteNumber("size", Anaximander.Tiles3D.WaterNormalTexture.Size); Table("table", mapTable);
            w.WriteEndObject();
            w.WriteStartArray("lods");
            var layers = new[] { (WaterSurface.BigScale, WaterSurface.BigScale), (WaterSurface.SmallScaleX, WaterSurface.SmallScaleY), (WaterSurface.MediumScaleX, WaterSurface.MediumScaleY) };
            for (int c = 0; c < 24; ++c) {
                var (sx, sy) = layers[c % 3];
                double x = R(random.NextDouble() * 256), y = R(random.NextDouble() * 256), px = R(random.NextDouble() * 2 * Math.PI), py = R(random.NextDouble() * 2 * Math.PI);
                double scale = Math.Pow(10, -3 + random.NextDouble() * 4);
                (double, double) G() => (R((random.NextDouble() * 2 - 1) * scale), R((random.NextDouble() * 2 - 1) * scale));
                var gx = G(); var gy = G();
                double lod = WaterView.LayerLod(x, y, px, py, sx, sy, gx, gy, Anaximander.Tiles3D.WaterNormalTexture.Size);
                w.WriteStartObject();
                w.WriteNumber("layer", c % 3);
                w.WriteStartArray("local"); w.WriteNumberValue(x); w.WriteNumberValue(y); w.WriteEndArray();
                w.WriteStartArray("phase"); w.WriteNumberValue(px); w.WriteNumberValue(py); w.WriteEndArray();
                w.WriteStartArray("gx"); w.WriteNumberValue(gx.Item1); w.WriteNumberValue(gx.Item2); w.WriteEndArray();
                w.WriteStartArray("gy"); w.WriteNumberValue(gy.Item1); w.WriteNumberValue(gy.Item2); w.WriteEndArray();
                w.WriteNumber("lod", Math.Round(lod, 12)); w.WriteNumber("lost", Math.Round(WaterView.LostAt(mapTable, lod), 15));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("shading");
            for (int c = 0; c < 32; ++c) {
                int index = c % looks.Count;
                // Shallow views toward the sun's side and far away, where the Cesium-era rule flattened the glitter away.
                double pitch = 0.02 + random.NextDouble() * 0.6, heading = random.NextDouble() * 2 * Math.PI;
                var view = new Vec3(Math.Round(Math.Sin(heading) * Math.Cos(pitch), 9), Math.Round(Math.Cos(heading) * Math.Cos(pitch), 9), Math.Round(-Math.Sin(pitch), 9));
                double distance = Math.Round(Math.Pow(10, 1 + random.NextDouble() * 3), 6), lit = c % 4 == 0 ? 0 : Math.Round(random.NextDouble(), 6);
                double variance = c % 8 == 1 ? 0 : Math.Round(WaterView.GlintVariance(mapTable[^1], mapTable[^1], mapTable[^1], random.NextDouble()) * random.NextDouble(), 12);
                var behind = new Vec3(random.Next(256) / 255d, random.Next(256) / 255d, random.Next(256) / 255d);
                Vec3 Normal() { var n = RandomNormal(random, 0.15); return new Vec3(Math.Round(n.X, 9), Math.Round(n.Y, 9), Math.Round(n.Z, 9)); }
                var w1 = Normal(); var w2 = Normal(); var w3 = Normal();
                var water = looks[index].Water.Decode();
                var target = WaterView.ShadeOverScene(new WaterView.SceneInputs(view, distance, double.PositiveInfinity, lit, behind, w1, w2, w3, GlintVariance: variance),
                    looks[index].Decode(), water, voidLook, sky);
                w.WriteStartObject();
                w.WriteNumber("look", index);
                Vec("view", view); w.WriteNumber("distance", distance); w.WriteNumber("lit", lit); w.WriteNumber("variance", variance); Vec("behind", behind);
                Vec("w1", w1); Vec("w2", w2); Vec("w3", w3);
                w.WriteNumber("alpha", Math.Round(WaterView.GlintAlpha(water.Alpha, variance), 15));
                Vec("target", target);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return stream.ToArray();
    }

    /// <summary>A case of the whole followed path: the view, the eye and the water's top plane in grid metres, the ocean's height (NaN for none), the
    /// analytic scene (eye-relative rectangles), the columns that hold a region (with their water's height; the others are the void, with the ocean's
    /// water where there is one) and the surface's normal where a ray leaves through the top plane.</summary>
    internal readonly record struct FollowCase(Vec3 View, double Distance, Vec3 Forward, Vec3 Normal, bool Pane, Vec3 Eye, double Top, double Ocean, Rect[] Rects,
        (int X, int Y, double Water)[] Columns, Vec3 ExitNormal) {
        internal double? WaterIn(int cx, int cy) {
            foreach (var (x, y, water) in Columns) if (x == cx && y == cy) return water;
            return double.IsFinite(Ocean) ? Ocean : null;
        }
        internal bool VoidAt(int cx, int cy) => !Columns.Any(c => c.X == cx && c.Y == cy);
    }

    internal static IEnumerable<(string Kind, FollowCase Case)> FollowCases() {
        double x0 = 1000 * 256, y0 = 1000 * 256;
        var region = new[] { (1000, 1000, 20.0) };
        // The region's bed (a rectangle over the region, eye-relative).
        Rect Bed(Vec3 eye, double height) => new(WaterSurface.Up, height - eye.Z, new Vec3(x0 - eye.X, y0 - eye.Y, -1e6), new Vec3(x0 + 256 - eye.X, y0 + 256 - eye.Y, 1e6));
        // A march hit: from 50 m over region 1000, looking north 40 degrees down through a tilted wave onto the bed at 10 m.
        foreach (var (dx, tilt) in new[] { (0.0, 0.2), (0.15, -0.1), (-0.1, 0.05) }) {
            var eye = new Vec3(x0 + 100, y0 + 20, 50);
            var forward = Round9(new Vec3(0, Math.Cos(0.7), -Math.Sin(0.7)));
            var v = Round9(new Vec3(dx, Math.Cos(0.7), -Math.Sin(0.7)).Normalized());
            yield return ("hit", new FollowCase(v, Math.Round((20 - eye.Z) / v.Z, 9), forward, Round9(new Vec3(tilt, 0.1, 1).Normalized()), false, eye, 20, double.NaN,
                new[] { Bed(eye, 10) }, region, WaterSurface.Up));
        }
        // The second bend into the air: 1 m west of region 1000's pane at 15 m, looking east and steeply up through it; above the water a ceiling at 40 m
        // (what stands above) or nothing (the sky).
        foreach (var (climb, ceiling, exitTilt) in new[] { (70.0, true, 0.0), (74.0, false, 0.0), (72.0, true, 0.1) }) {
            var eye = new Vec3(x0 - 1, y0 + 128, 15);
            double a = climb * Math.PI / 180;
            var v = Round9(new Vec3(Math.Cos(a), 0.05, Math.Sin(a)).Normalized());
            var rects = new List<Rect> { Bed(eye, 10) };
            if (ceiling) rects.Add(new Rect(new Vec3(0, 0, -1), -(40 - eye.Z), new Vec3(x0 - eye.X, y0 - eye.Y, -1e6), new Vec3(x0 + 256 - eye.X, y0 + 256 - eye.Y, 1e6)));
            yield return ("exit", new FollowCase(v, Math.Round((x0 - eye.X) / v.X, 9), v, new Vec3(-1, 0, 0), true, eye, 20, double.NaN, rects.ToArray(), region,
                Round9(new Vec3(exitTilt, 0, 1).Normalized())));
        }
        // Total internal reflection: 20 m west of the pane at 15 m, looking east and a little up: the ray climbs in the water past the critical angle at the
        // top plane and is reflected down onto the bed.
        foreach (var (climb, side, exitTilt) in new[] { (8.0, 0.0, 0.0), (6.0, 0.1, 0.05), (10.0, -0.05, 0.0) }) {
            var eye = new Vec3(x0 - 20, y0 + 128, 15);
            double a = climb * Math.PI / 180;
            var v = Round9(new Vec3(Math.Cos(a), side, Math.Sin(a)).Normalized());
            var forward = Round9(new Vec3(1, 0, -0.05).Normalized());
            yield return ("tir", new FollowCase(v, Math.Round((x0 - eye.X) / v.X, 9), forward, new Vec3(-1, 0, 0), true, eye, 20, double.NaN, new[] { Bed(eye, 10) },
                region, Round9(new Vec3(exitTilt, 0, 1).Normalized())));
        }
        // Over the void with the ocean at 20 m: region 1000's water stands at 40 m on a bed at 36 m; from above it, looking west at the water a metre or
        // three inside its west edge, the bent ray leaves through the open face into the air and descends onto the ocean.
        foreach (var (inside, height) in new[] { (2.0, 60.0), (1.0, 55.0), (3.0, 70.0) }) {
            var eye = new Vec3(x0 + 30, y0 + 128, height);
            var v = Round9((new Vec3(x0 + inside, y0 + 128.5, 40) - eye).Normalized());
            yield return ("ocean", new FollowCase(v, Math.Round((40 - eye.Z) / v.Z, 9), v, WaterSurface.Up, false, eye, 40, 20, new[] { Bed(eye, 36) },
                new[] { (1000, 1000, 40.0) }, WaterSurface.Up));
        }
    }

    /// <summary>A case of the bed trace: a followed-path case and its tile's analytic bed: the square's south-west corner and side, the base
    /// height and raised boxes (grid metres; the highest box holding a point wins).</summary>
    internal readonly record struct BedCase(FollowCase Follow, double X0, double Y0, double Size, double Base, (double X0, double Y0, double X1, double Y1, double Height)[] Boxes) {
        internal WaterView.Bed Bed() {
            var (bottom, boxes) = (Base, Boxes);
            return new WaterView.Bed(X0, Y0, Size, (x, y) => {
                double h = bottom;
                foreach (var b in boxes) if (x >= b.X0 && x <= b.X1 && y >= b.Y0 && y <= b.Y1) h = Math.Max(h, b.Height);
                return h;
            });
        }
    }

    internal static IEnumerable<(string Kind, BedCase Case)> BedCases() {
        double x0 = 1000 * 256, y0 = 1000 * 256;
        var region = new[] { (1000, 1000, 20.0) };
        var none = Array.Empty<(double, double, double, double, double)>();
        Rect Plane(Vec3 eye, double height) => new(WaterSurface.Up, height - eye.Z, new Vec3(x0 - eye.X, y0 - eye.Y, -1e6), new Vec3(x0 + 256 - eye.X, y0 + 256 - eye.Y, 1e6));
        // From 50 m over region 1000 (water at 20 m), looking north 40 degrees down through a tilted wave.
        IEnumerable<(Vec3 Eye, Vec3 View, Vec3 Forward, double Distance, Vec3 Normal)> Views() {
            foreach (var (dx, tilt) in new[] { (0.0, 0.2), (0.12, -0.1), (-0.08, 0.05) }) {
                var eye = new Vec3(x0 + 100, y0 + 20, 50);
                var forward = Round9(new Vec3(0, Math.Cos(0.7), -Math.Sin(0.7)));
                var v = Round9(new Vec3(dx, Math.Cos(0.7), -Math.Sin(0.7)).Normalized());
                yield return (eye, v, forward, Math.Round((20 - eye.Z) / v.Z, 9), Round9(new Vec3(tilt, 0.1, 1).Normalized()));
            }
        }
        // A bed hit: the bed at 10 m with a ledge at 13 m across the bent ray's way (the scene draws the plain bed; the march meets nothing standing on it).
        foreach (var (eye, v, forward, distance, normal) in Views())
            yield return ("bed", new BedCase(new FollowCase(v, distance, forward, normal, false, eye, 20, double.NaN, new[] { Plane(eye, 10) }, region, WaterSurface.Up),
                x0, y0, 256, 10, new[] { (x0, y0 + 58, x0 + 256, y0 + 64, 13.0) }));
        // A structure nearer than the bed: a wall across the view 2 to 6 m beyond the fragment, from the bed up to 18 m (under the water's top).
        int n = 0;
        foreach (var (eye, v, forward, distance, normal) in Views()) {
            var p = v * distance;
            double at = Math.Round(p.Y + 2 + 2 * n++, 6);
            var wall = new Rect(new Vec3(0, 1, 0), at, new Vec3(-1e6, -1e6, 10 - eye.Z), new Vec3(1e6, 1e6, 18 - eye.Z));
            yield return ("structure", new BedCase(new FollowCase(v, distance, forward, normal, false, eye, 20, double.NaN, new[] { Plane(eye, 10), wall }, region,
                WaterSurface.Up), x0, y0, 256, 10, none));
        }
        // The same walls hidden: a plank 2 m above the water covers every camera ray steeper than the fragment's, so the march is lost behind it and the
        // bed's hit stands.
        n = 0;
        foreach (var (eye, v, forward, distance, normal) in Views()) {
            var p = v * distance;
            double at = Math.Round(p.Y + 2 + 2 * n++, 6);
            var wall = new Rect(new Vec3(0, 1, 0), at, new Vec3(-1e6, -1e6, 10 - eye.Z), new Vec3(1e6, 1e6, 18 - eye.Z));
            double edge = Math.Round(p.Y * (22 - eye.Z) / p.Z - 0.05, 6);
            var plank = new Rect(WaterSurface.Up, 22 - eye.Z, new Vec3(-1e6, -1e6, -1e6), new Vec3(1e6, edge, 1e6));
            yield return ("hidden", new BedCase(new FollowCase(v, distance, forward, normal, false, eye, 20, double.NaN, new[] { Plane(eye, 10), wall, plank }, region,
                WaterSurface.Up), x0, y0, 256, 10, none));
        }
        // The edge fade: 6 m inside the tile's north edge, looking north 45 degrees down onto beds 10.5, 12 and 20 m under the water: the bent ray leaves
        // the tile and meets the bed read on past the edge about 0.6, 1.5 and 6.5 m beyond it (shares near 1, between, and 0).
        foreach (var depth in new[] { 10.5, 12.0, 20.0 }) {
            var eye = new Vec3(x0 + 128, y0 + 230, 40);
            var v = Round9(new Vec3(0, 1, -1).Normalized());
            double distance = Math.Round((20 - eye.Z) / v.Z, 9);
            yield return ("exit", new BedCase(new FollowCase(v, distance, v, WaterSurface.Up, false, eye, 20, double.NaN, new[] { Plane(eye, 20 - depth) }, region,
                WaterSurface.Up), x0, y0, 256, 20 - depth, none));
        }
        // Total internal reflection from below the pane at the region's west face (as FollowCases' "tir"), the reflected ray traced onto the bed.
        foreach (var (climb, side) in new[] { (8.0, 0.0), (6.0, 0.1) }) {
            var eye = new Vec3(x0 - 20, y0 + 128, 15);
            double a = climb * Math.PI / 180;
            var v = Round9(new Vec3(Math.Cos(a), side, Math.Sin(a)).Normalized());
            var forward = Round9(new Vec3(1, 0, -0.05).Normalized());
            yield return ("tir", new BedCase(new FollowCase(v, Math.Round((x0 - eye.X) / v.X, 9), forward, new Vec3(-1, 0, 0), true, eye, 20, double.NaN,
                new[] { Plane(eye, 10) }, region, WaterSurface.Up), x0, y0, 256, 10, none));
        }
    }

    /// <summary>The bed trace: a bed hit, a structure standing nearer, a structure lost behind an occluder above the water (the bed stands where
    /// the march alone would fall back to the unbent ray), the edge fade where the trace leaves the tile, and total internal reflection onto the bed.</summary>
    [Test]
    public void TheBedTraceTakesTheNearerOfTheBedAndAStructureAndFadesAtTheTileEdge() {
        var cases = BedCases().ToList();
        var shares = new List<double>();
        foreach (var (kind, c) in cases) {
            var f = c.Follow;
            var scene = SceneOf(f.Rects, f.Forward);
            var bed = c.Bed();
            var ray = WaterView.BedRay(f.View, f.Distance, f.Forward, f.Normal, f.Pane, f.Eye, f.Top, scene, bed, out var bedPoint, out string traced);
            switch (kind) {
                case "bed":
                    Assert.That((ray.Reason, traced), Is.EqualTo(("bed", "hit")));
                    Assert.That(bedPoint.Value.Z, Is.EqualTo(bed.HeightAt(bedPoint.Value.X, bedPoint.Value.Y)).Within(0.05), "on the bed (the ledge or the floor)");
                    Assert.That(ray.Scene, Is.EqualTo((bedPoint.Value - (f.Eye + f.View * f.Distance)).Length).Within(1e-6));
                    break;
                case "structure":
                    Assert.That((ray.Reason, traced), Is.EqualTo(("structure", "hit")));
                    break;
                case "hidden":
                    Assert.That((ray.Reason, traced), Is.EqualTo(("bed", "hit")), "the hidden wall's march is lost: the bed stands");
                    Assert.That(WaterView.RefractedRay(f.View, f.Distance, f.Forward, f.Normal, f.Pane, scene, top: f.Top - f.Eye.Z).Reason, Is.EqualTo("lost"),
                        "the march alone falls back to the unbent ray");
                    break;
                case "exit":
                    Assert.That((ray.Reason, traced), Is.EqualTo(("edge", "exit")));
                    Assert.That(ray.Sample, Is.EqualTo(f.View), "the unbent pixel");
                    if (ray.Share > 0) Assert.That(bedPoint.Value.Y, Is.EqualTo(c.Y0 + c.Size), "the bed is read at the edge");
                    else Assert.That((ray.Refracted, ray.Dir, bedPoint.HasValue), Is.EqualTo((false, f.View, false)));
                    shares.Add(ray.Share);
                    break;
                case "tir":
                    var t = WaterView.FollowWater(f.View, f.Distance, f.Forward, f.Normal, f.Pane, f.Eye, f.Top, f.Ocean, scene, f.WaterIn, _ => f.ExitNormal, f.VoidAt, bed: bed);
                    Assert.That((t.Reflected, t.Behind), Is.EqualTo((true, "bed")));
                    Assert.That(t.BedPoint.Z, Is.EqualTo(10).Within(1e-6));
                    break;
            }
        }
        Assert.That(shares, Has.Count.EqualTo(3));
        Assert.That(shares[0], Is.GreaterThan(0.9));
        Assert.That(shares[1], Is.GreaterThan(0.2).And.LessThan(0.9));
        Assert.That(shares[2], Is.EqualTo(0));
        // The fade is continuous at the edge: a hit on the edge has the whole bend.
        var square = new WaterView.Bed(0, 0, 10, (_, _) => 0);
        Assert.That(WaterView.ExitShare(new Vec3(10, 5, 0), square), Is.EqualTo(1));
        Assert.That(WaterView.ExitShare(new Vec3(5, -WaterView.ExitFade, 0), square), Is.EqualTo(0));
    }

    /// <summary>Views whose march leaves the screen at once: the screen is the fragment's own direction only.</summary>
    internal static IEnumerable<RayCase> OffscreenCases() {
        foreach (var (pitch, dx) in new[] { (0.55, 0.1), (0.8, -0.05), (0.3, 0.2) }) {
            var forward = new Vec3(0, Math.Round(Math.Cos(pitch - 0.05), 9), Math.Round(-Math.Sin(pitch - 0.05), 9));
            var v = Round9(new Vec3(dx, Math.Cos(pitch), -Math.Sin(pitch)).Normalized());
            double h = 30, distance = Math.Round(h / -v.Z, 9);
            yield return new RayCase(v, distance, forward, WaterSurface.Up, false, new[] { new Rect(WaterSurface.Up, -(h + 12), Far * -1, Far) }, Math.Round(Math.Cos(1e-3), 12));
        }
    }

    /// <summary>Views over a pit: a shelf 1 m under the water up to `rim` metres short of the fragment, the pit's floor 25 m down beyond it.</summary>
    internal static IEnumerable<RayCase> PitCases() {
        foreach (var (pitch, rim, nx) in new[] { (0.35, 3.0, 0.0), (0.5, 2.0, 0.1), (0.25, 5.0, -0.1), (0.45, 1.0, 0.2) }) {
            var forward = Round9(new Vec3(0, Math.Cos(pitch), -Math.Sin(pitch)));
            var v = forward;
            double h = 6, distance = Math.Round(h / -v.Z, 9);
            var p0 = v * distance;
            double edge = Math.Round(p0.Y - rim, 9);
            var rects = new[] {
                new Rect(WaterSurface.Up, -(h + 1), new Vec3(-1e6, -1e6, -1e6), new Vec3(1e6, edge, 1e6)),
                new Rect(WaterSurface.Up, -(h + 25), new Vec3(-1e6, edge, -1e6), Far),
                new Rect(new Vec3(0, -1, 0), -edge, new Vec3(-1e6, -1e6, -(h + 25)), new Vec3(1e6, 1e6, -(h + 1))),
            };
            yield return new RayCase(v, distance, forward, Round9(new Vec3(nx, 0.15, 1).Normalized()), false, rects);
        }
    }

    [Test]
    public void TheGlitterKeepsTheSlopeItsMipLevelAveragesAwayAsABroaderLobeAndAShadowStaysAGap() {
        // The renderer's normal map loses nothing at level 0 and more at every coarser level, up to the whole slope variance of the map.
        var table = WaterView.LostVariance(Anaximander.Tiles3D.WaterNormalTexture.Rgb(), Anaximander.Tiles3D.WaterNormalTexture.Size);
        Assert.That(table, Has.Length.EqualTo(9));
        Assert.That(table[0], Is.EqualTo(0));
        for (int k = 1; k < table.Length; ++k) Assert.That(table[k], Is.GreaterThanOrEqualTo(table[k - 1]));
        // About the map's RMS slope squared (0.15^2 = 0.0225): the normals' (x, y) are the slopes over the normal's length.
        Assert.That(table[^1], Is.InRange(0.015, 0.025));
        Assert.That(WaterView.LostAt(table, -3), Is.EqualTo(0));
        Assert.That(WaterView.LostAt(table, 2.5), Is.EqualTo((table[2] + table[3]) / 2).Within(1e-15));
        Assert.That(WaterView.LostAt(table, 99), Is.EqualTo(table[^1]));
        Assert.That(WaterView.LostVariance(new byte[3 * 9], 3), Is.Empty);

        // A low sun ahead and the water 600 m away seen 3 degrees down, the waves averaged to flat by the mip level (every layer at the map's last level):
        // across a fan of headings the Cesium-era rule (the normal flattened toward up with distance, no widening) finds the sun only a few degrees
        // either side of the mirror direction, while the widened lobe makes a path of glitter many degrees wide. A shadow (lit 0) is a gap in it either way.
        var look = AerialLook.Derive(EnvironmentFrame.Default, TestSalt.Value);
        var water = look.Water.Decode() with { Light = new Vec3(0, Math.Cos(10 * Math.PI / 180), Math.Sin(10 * Math.PI / 180)) };
        var sky = AerialSky.Table(EnvironmentFrame.Default, TestSalt.Value);
        var voidLook = look.Decode();
        double full = WaterView.GlintVariance(table[^1], table[^1], table[^1]);
        Vec3 Glint(Vec3 view, double variance, double lit, bool old) {
            var up = WaterSurface.Up;
            var black = new Vec3(0, 0, 0);
            if (old) return WaterView.Shade(new WaterView.Inputs(view, 600, WaterView.OceanDepth, lit, black, up, up, up), voidLook, water, voidLook, sky).Target
                - WaterView.Shade(new WaterView.Inputs(view, 600, WaterView.OceanDepth, 0, black, up, up, up), voidLook, water, voidLook, sky).Target;
            return WaterView.ShadeOverScene(new WaterView.SceneInputs(view, 600, double.PositiveInfinity, lit, black, up, up, up, GlintVariance: variance), voidLook, water, voidLook, sky)
                - WaterView.ShadeOverScene(new WaterView.SceneInputs(view, 600, double.PositiveInfinity, 0, black, up, up, up, GlintVariance: variance), voidLook, water, voidLook, sky);
        }
        int oldLit = 0, newLit = 0;
        for (int degrees = -30; degrees <= 30; ++degrees) {
            double h = degrees * Math.PI / 180, p = 3 * Math.PI / 180;
            var view = new Vec3(Math.Sin(h) * Math.Cos(p), Math.Cos(h) * Math.Cos(p), -Math.Sin(p));
            if (Glint(view, 0, 1, true).X > 0.05) oldLit++;
            var widened = Glint(view, full, 1, false);
            if (widened.X > 0.05) newLit++;
            Assert.That(Glint(view, full, 0, false).Length, Is.EqualTo(0), "a shadow is a gap in the glitter");
        }
        TestContext.Out.WriteLine($"glitter headings: flattened {oldLit}, widened {newLit}");
        Assert.That(oldLit, Is.LessThanOrEqualTo(5), "the flattened normal shows the sun as a narrow point");
        Assert.That(newLit, Is.GreaterThanOrEqualTo(3 * oldLit), "the widened lobe shows a path of glitter several times wider");
        // With nothing lost (a near view, one texel or less per pixel) the lobe is the shipped one.
        Assert.That(WaterView.GlintAlpha(water.Alpha, 0), Is.EqualTo(water.Alpha));
        Assert.That(WaterView.GlintAlpha(0.01, 0.0003), Is.EqualTo(0.02).Within(1e-15));
        // The mip level: a pixel of one texel of the small layer is level 0; twice the step along x is one level coarser, whichever axis is longer.
        double texel = 1 / (WaterSurface.SmallScaleY * 256);
        Assert.That(WaterView.LayerLod(0, 0, 0, Math.PI / 2, WaterSurface.SmallScaleX, WaterSurface.SmallScaleY, (0, 0), (0, texel), 256), Is.EqualTo(0).Within(1e-12));
        Assert.That(WaterView.LayerLod(0, 0, 0, Math.PI / 2, WaterSurface.SmallScaleX, WaterSurface.SmallScaleY, (0, 0), (0, 2 * texel), 256), Is.EqualTo(1).Within(1e-12));
    }

    [Test]
    public void GoldenVectorsForThePageMirrorAreCurrent() {
        string path = GoldenPath();
        byte[] golden = Golden();
        if (Environment.GetEnvironmentVariable("ANAX_WRITE_GOLDEN") == "1") {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, golden);
        }
        Assert.That(File.Exists(path), Is.True, "eng/map-demo/testdata/water-golden.json is missing: run this test with ANAX_WRITE_GOLDEN=1");
        Assert.That(Encoding.UTF8.GetString(File.ReadAllBytes(path)).ReplaceLineEndings("\n"), Is.EqualTo(Encoding.UTF8.GetString(golden).ReplaceLineEndings("\n")),
            "the reference changed: review it, then regenerate with ANAX_WRITE_GOLDEN=1");
    }
}
