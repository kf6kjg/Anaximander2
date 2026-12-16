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
            w.WriteEndObject();
        }
        return stream.ToArray();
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
