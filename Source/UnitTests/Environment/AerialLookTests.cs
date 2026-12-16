using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anaximander.Eep;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

/// <summary>
/// The derived look values, the page's haze reference against the 2D haze, the display step baked into the 3D content, the
/// look file's schema and the artist-data rule, and the golden vectors the page's JavaScript mirror is checked against.
/// </summary>
[TestFixture]
public class AerialLookTests {
    private static readonly Vec3 Down = new(0, 0, -1);

    /// <summary>The frames the checks run over: Halcyon's default, dense fog, a sunset, a moonlit night, gamma 1.6, classic mode, a low
    /// <c>max_y</c> and the HDR path.</summary>
    internal static IEnumerable<(string Name, EnvironmentFrame Frame)> Frames() {
        yield return ("default", EnvironmentFrame.Default);
        yield return ("fog", TestFrames.DenseFog());
        yield return ("sunset", TestFrames.Fixed(_ => HalcyonDefaultEnvironment.Sunset));
        yield return ("moonlit", TestFrames.Moonlit());
        yield return ("gamma", TestFrames.Edited(s => s with { Gamma = 1.6 }));
        yield return ("classic", TestFrames.Fixed(s => s with { ProbePresent = false, ProbeAmbiance = 0 }));
        yield return ("lowreach", TestFrames.Edited(s => s with { MaxY = 120, HazeDensity = 1.2 }));
        yield return ("hdr", TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 }));
    }

    private static Vec3 Bytes(SKColor c) => new(c.Red / 255d, c.Green / 255d, c.Blue / 255d);

    /// <summary>What the page shows for a surface byte colour straight down through 256 m: the baked (displayed) value, undone, hazed, displayed.</summary>
    private static SKColor PageDown(EnvironmentFrame frame, AerialValues look, SKColor lit) {
        var drawn = Bytes(new DisplayStep(frame).Apply(lit));
        // The identity case: the camera 256 m above ground that lies at the water height, straight down, inside a uniform region. The box
        // runs from the ground to the water plus the look's reach, so the sightline spends min(256, reach) metres in it (the whole 256 m when
        // the box top is at or above the camera), in one piece.
        double inside = Math.Min(256, look.Reach);
        var shown = AerialHaze.Apply(drawn, look, AerialHaze.Uniform(look, inside), Down, Down);
        var split = AerialHaze.Apply(drawn, look, AerialHaze.Uniform(look, inside, AerialHaze.Steps), Down, Down);
        Assert.That((shown - split).Length, Is.LessThan(1e-12), "pieces of one look telescope");
        return new SKColor(DisplayTransform.ToByte(shown.X), DisplayTransform.ToByte(shown.Y), DisplayTransform.ToByte(shown.Z));
    }

    private static IEnumerable<SKColor> Surfaces() {
        for (int v = 0; v < 256; v += 5) yield return new SKColor((byte)v, (byte)v, (byte)v);
        var random = new Random(7);
        for (int i = 0; i < 200; ++i) yield return new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
    }

    [Test]
    public void ExactValuesStraightDownAt256MetresAreThe2DHazeByteForByte() {
        // With exact values (no quantization) the page's pieces telescope to Haze.Terms: a gamma-1 legacy sky gives the 2D bytes exactly, a
        // low reach included (the box top at the water plus min(256, max_y) is E3's vertical distance).
        foreach (var (name, frame) in Frames().Where(f => f.Frame.Path != LightingPath.Hdr && f.Frame.Gamma == 1)) {
            var exact = AerialLook.Exact(frame);
            var haze = new Haze(frame);
            foreach (var lit in Surfaces()) Assert.That(PageDown(frame, exact, lit), Is.EqualTo(haze.Apply(lit)), $"{name} {lit}");
        }
    }

    /// <remarks>With the shipped codes, ground at the water height. The reach is rounded to 10 m and jittered by one step, so a
    /// <c>max_y</c> of 256 m or more ships 256 or 246: at 246 the box top sits 10 m below the camera and the sightline spends 246 m in the box,
    /// not 256. The identity is asserted within one level where the shipped reach is the exact one; where the jitter lowered it, the difference
    /// is printed and bounded at 2 levels, and reported, not hidden.</remarks>
    [Test]
    public void PageHazeStraightDownAt256MetresMatchesThe2DTileWithinOneLevel() {
        foreach (var (name, frame) in Frames()) {
            var look = AerialLook.Derive(frame, TestSalt.Value).Decode();
            var haze = new Haze(frame);
            // The HDR path's display is not separable per channel; the page's grey tone table is exact for grey only.
            var surfaces = frame.Path == LightingPath.Hdr ? Surfaces().Where(c => c.Red == c.Green && c.Green == c.Blue) : Surfaces();
            int worst = 0;
            foreach (var lit in surfaces) {
                SKColor page = PageDown(frame, look, lit), tile = haze.Apply(lit);
                worst = Math.Max(worst, Math.Max(Math.Abs(page.Red - tile.Red), Math.Max(Math.Abs(page.Green - tile.Green), Math.Abs(page.Blue - tile.Blue))));
            }
            double exactReach = Math.Min(frame.MaxY, 256);
            bool lowered = look.Reach < Math.Round(exactReach / 10, MidpointRounding.AwayFromZero) * 10 && look.Reach < exactReach;
            TestContext.Out.WriteLine($"{name}: shipped reach {look.Reach} m (exact {exactReach:0.#} m), largest difference {worst} level(s)");
            Assert.That(worst, Is.LessThanOrEqualTo(lowered ? 2 : 1), name);
        }
    }

    [Test]
    public void BoxesStackByBeerLambertWithNoCap() {
        var fog = AerialLook.Exact(TestFrames.DenseFog());
        var clear = AerialLook.Exact(EnvironmentFrame.Default);
        var side = new Vec3(0, 1, 0);
        // No cap and no eye-space clamp: a kilometre in one box is a kilometre of extinction, in any direction.
        var (t, _) = AerialHaze.Along(AerialHaze.Uniform(clear, 1000), side, side);
        Assert.That(t.X, Is.EqualTo(Math.Exp(-clear.Ext.X * 1000)).Within(1e-12));
        // Two boxes multiply; the far box's in-scatter is dimmed by the near one, so order matters.
        var (t2, a2) = AerialHaze.Along(new[] { (fog, 50d), (clear, 300d) }, side, side);
        var (t3, a3) = AerialHaze.Along(new[] { (clear, 300d), (fog, 50d) }, side, side);
        Assert.That(t2.X, Is.EqualTo(Math.Exp(-fog.Ext.X * 50 - clear.Ext.X * 300)).Within(1e-12));
        Assert.That(t3.X, Is.EqualTo(t2.X).Within(1e-12));
        Assert.That(a2.X, Is.Not.EqualTo(a3.X).Within(1e-6));
    }

    /// <summary>The V2 bound: the shipped (quantized, jittered) codes against exact doubles, over distances, directions and surfaces, CIE76.</summary>
    internal const double DeltaEBound = 1.0;

    [Test]
    public void ShippedCodesStayWithinTheStatedDeltaEOfTheExactValues() {
        var random = new Random(11);
        foreach (var (name, frame) in Frames()) {
            var exact = AerialLook.Exact(frame);
            var shipped = AerialLook.Derive(frame, TestSalt.Value).Decode();
            double worst = 0;
            for (int i = 0; i < 2000; ++i) {
                double pitch = random.NextDouble() * Math.PI / 2, heading = random.NextDouble() * 2 * Math.PI;
                var dir = new Vec3(Math.Sin(heading) * Math.Cos(pitch), Math.Cos(heading) * Math.Cos(pitch), -Math.Sin(pitch));
                var eye = new Vec3((random.NextDouble() - 0.5) * 0.8, (random.NextDouble() - 0.5) * 0.8, -1).Normalized();
                double length = Math.Pow(10, random.NextDouble() * 4);
                var drawn = new Vec3(random.NextDouble(), random.NextDouble(), random.NextDouble());
                if (frame.Path == LightingPath.Hdr) drawn = new Vec3(drawn.X, drawn.X, drawn.X);
                // One piece of up to a kilometre in the look's box.
                var a = AerialHaze.Apply(drawn, exact, AerialHaze.Uniform(exact, Math.Min(length, 1000)), dir, eye);
                var b = AerialHaze.Apply(drawn, shipped, AerialHaze.Uniform(shipped, Math.Min(length, 1000)), dir, eye);
                worst = Math.Max(worst, DeltaE76(a, b));
            }
            TestContext.Out.WriteLine($"{name}: largest CIE76 Delta E {worst:0.000}");
            Assert.That(worst, Is.LessThanOrEqualTo(DeltaEBound), name);
        }
    }

    [Test]
    public void DerivationIsRepeatableAndRoughsUpEveryTable() {
        foreach (var (name, frame) in Frames()) {
            var a = AerialLook.Derive(frame, TestSalt.Value);
            Assert.That(AerialLook.Derive(frame, TestSalt.Value).Key, Is.EqualTo(a.Key), name);
            // The same frame resolved again (another instance with the same values) gives the same codes.
            Assert.That(AerialLook.Derive(frame.With(isDefault: !frame.IsDefault), TestSalt.Value).Key, Is.EqualTo(a.Key), name);
        }
        // The jitter moves codes off their plain rounding: across the frames some code of every kind moved, none by more than one step.
        int moved = 0, codes = 0;
        foreach (var (_, frame) in Frames()) {
            var exact = AerialLook.Exact(frame);
            var look = AerialLook.Derive(frame, TestSalt.Value);
            for (int k = 0; k < AerialLook.GlowKnots.Length; ++k) {
                double[] e = { exact.Scatter[k].X, exact.Scatter[k].Y, exact.Scatter[k].Z };
                for (int c = 0; c < 3; ++c) {
                    int plain = Math.Clamp((int)Math.Round(e[c] * 1024, MidpointRounding.AwayFromZero), 0, AerialLook.ScatterMax);
                    Assert.That(Math.Abs(look.Scatter[3 * k + c] - plain), Is.LessThanOrEqualTo(1));
                    codes++;
                    if (look.Scatter[3 * k + c] != plain) moved++;
                }
            }
        }
        Assert.That(moved, Is.GreaterThan(codes / 4), "about two thirds of the codes move");
    }

    [Test]
    public void DisplayStepIsTheIdentityForGammaOneLegacyAndClassicSkiesOnly() {
        Assert.That(new DisplayStep(EnvironmentFrame.Default).IsIdentity, Is.True, "Halcyon's default: gamma 1, legacy");
        Assert.That(new DisplayStep(TestFrames.Fixed(s => s with { ProbePresent = false, ProbeAmbiance = 0 })).IsIdentity, Is.True, "classic, gamma 1");
        var gamma = TestFrames.Edited(s => s with { Gamma = 1.6 });
        var step = new DisplayStep(gamma);
        Assert.That(step.IsIdentity, Is.False);
        // On a stored byte the step is the viewer's legacy gamma, and the 2D haze with no haze at all would give the same.
        for (int v = 0; v < 256; ++v)
            Assert.That(step.Apply(new SKColor((byte)v, 0, 0)).Red, Is.EqualTo(DisplayTransform.ToByte(DisplayTransform.LegacyGamma(v / 255d, 1.6))));
        var hdr = new DisplayStep(TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 }));
        Assert.That(hdr.IsIdentity, Is.False);
        var shown = DisplayTransform.DisplayHdr(new Vec3(1, 1, 1) * WaterFog.SrgbToLinear(128 / 255d));
        Assert.That(hdr.Apply(new SKColor(128, 128, 128)).Red, Is.EqualTo(DisplayTransform.ToByte(shown.X)));
    }

    [Test]
    public void ToneTableRoundTripsAndInvertsTheBakedStep() {
        foreach (var (name, frame) in Frames()) {
            var look = AerialLook.Derive(frame, TestSalt.Value).Decode();
            for (int v = 0; v <= 255; ++v) {
                double d = v / 255d;
                if (d < look.Tone[0] || d > look.Tone[16]) continue;
                Assert.That(look.ToneForward(look.ToneInverse(d)), Is.EqualTo(d).Within(1e-9), name);
            }
        }
    }

    // The look file ---------------------------------------------------------------------------------------------------------------------

    private static EnvironmentField Split(EnvironmentFrame region, EnvironmentFrame parcel) {
        var bitmap = new byte[ParcelBitmap.Bytes];
        // The west half of the south quarter (cells x 0..31, y 0..15).
        for (int y = 0; y < 16; ++y) for (int x = 0; x < 32; ++x) { int cell = y * 64 + x; bitmap[cell / 8] |= (byte)(1 << (cell % 8)); }
        return EnvironmentField.Build(region, new[] { new ParcelClaim(Guid.Parse("00000000-0000-0000-0000-000000000001"), bitmap, () => parcel) }, _ => { });
    }

    internal static List<AerialRegion> SampleRegions() => new() {
        AerialRegion.From(1000, 1000, EnvironmentField.Uniform(EnvironmentFrame.Default), 18, 20, TestSalt.Value),
        AerialRegion.From(1001, 1000, Split(EnvironmentFrame.Default, TestFrames.DenseFog()), 12.25, 21.5, TestSalt.Value),
        AerialRegion.From(1000, 1001, EnvironmentField.Uniform(TestFrames.Fixed(_ => HalcyonDefaultEnvironment.Sunset)), 0, 19.25, TestSalt.Value),
    };

    private static readonly Regex UuidShaped = new("[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);

    [Test]
    public void LookFileHasExactlyTheSchemaAllIntegersNoUuidAndDeterministicBytes() {
        var regions = SampleRegions();
        byte[] bytes = AerialLookFile.Write(regions, EnvironmentFrame.Default, TestSalt.Value);
        // Deterministic: the same content in another order, and derived again, gives the same bytes.
        var again = SampleRegions();
        again.Reverse();
        Assert.That(AerialLookFile.Write(again, EnvironmentFrame.Default, TestSalt.Value), Is.EqualTo(bytes));
        string text = Encoding.UTF8.GetString(bytes);
        Assert.That(UuidShaped.IsMatch(text), Is.False, "no UUID-shaped text");
        Assert.That(text, Does.Not.Contain(" ").And.Not.Contain("\n"));
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Assert.That(root.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "format", "version", "void", "sky", "looks", "regions" }));
        Assert.That(root.GetProperty("format").GetString(), Is.EqualTo("anaximander-aerial"), "the only string in the file");
        // Every other value is an integer, in its range.
        void Integers(JsonElement e, int min, int max, int? count = null) {
            Assert.That(e.ValueKind, Is.EqualTo(JsonValueKind.Array));
            if (count != null) Assert.That(e.GetArrayLength(), Is.EqualTo(count));
            foreach (var v in e.EnumerateArray()) { Assert.That(v.TryGetInt32(out int i), Is.True); Assert.That(i, Is.InRange(min, max)); }
        }
        foreach (string key in new[] { "version", "void" }) Assert.That(root.GetProperty(key).TryGetInt32(out _), Is.True, key);
        Integers(root.GetProperty("sky"), 0, 255, 17 * 8 * 3);
        var looks = root.GetProperty("looks").EnumerateArray().ToList();
        Assert.That(looks.Count, Is.EqualTo(3), "default, fog, sunset: the default once though two regions use it");
        foreach (var look in looks) {
            Assert.That(look.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "ext", "scatter", "reach", "light", "tone", "hdr", "water" }));
            Integers(look.GetProperty("ext"), 0, 4096, 3);
            Integers(look.GetProperty("scatter"), 0, 65535, 27);
            Assert.That(look.GetProperty("reach").GetInt32(), Is.InRange(10, 256));
            Integers(look.GetProperty("light"), -90, 359, 2);
            Integers(look.GetProperty("tone"), 0, 4096, 17);
            Assert.That(look.GetProperty("hdr").GetInt32(), Is.InRange(0, 4096));
            var water = look.GetProperty("water");
            Assert.That(water.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "fog", "thick", "reflect", "lean", "sun", "glint" }));
            Integers(water.GetProperty("fog"), 0, 1024, 3);
            Assert.That(water.GetProperty("thick").GetInt32(), Is.InRange(0, 4096));
            Integers(water.GetProperty("reflect"), 0, 4095, 9);
            Integers(water.GetProperty("lean"), -65535, 65535, 2);
            Integers(water.GetProperty("glint"), 0, 768, 7);
            Integers(water.GetProperty("sun"), -360, 1439, 2);
        }
        var listed = root.GetProperty("regions").EnumerateArray().ToList();
        Assert.That(listed.Select(r => (r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32())), Is.EqualTo(new[] { (1000, 1000), (1001, 1000), (1000, 1001) }));
        foreach (var region in listed) {
            Assert.That(region.EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "x", "y", "floor", "water", "cells" }));
            Integers(region.GetProperty("cells"), 0, 4096);
            var runs = region.GetProperty("cells").EnumerateArray().Select(v => v.GetInt32()).ToArray();
            Assert.That(Enumerable.Range(0, runs.Length / 2).Sum(i => runs[2 * i + 1]), Is.EqualTo(4096));
        }
        Assert.That(listed[1].GetProperty("water").GetInt32(), Is.EqualTo(5504), "21.5 m in 1/256 m");
        Assert.That(listed[1].GetProperty("floor").GetInt32(), Is.EqualTo(3136), "the lowest terrain, 12.25 m in 1/256 m");
        Assert.That(listed[1].GetProperty("cells").EnumerateArray().Select(v => v.GetInt32()).Take(4), Is.EqualTo(new[] { 1, 32, 0, 32 }), "the fog parcel's first row");
        // Read back, the regions write the same bytes.
        Assert.That(AerialLookFile.Write(AerialLookFile.Read(bytes), EnvironmentFrame.Default, TestSalt.Value), Is.EqualTo(bytes));
    }

    [Test]
    public void LookFileReaderRefusesAnythingElse() {
        byte[] bytes = AerialLookFile.Write(SampleRegions(), EnvironmentFrame.Default, TestSalt.Value);
        string text = Encoding.UTF8.GetString(bytes);
        foreach (string bad in new[] { text.Replace("\"version\":4", "\"version\":3"), text.Replace("\"version\":4", "\"version\":2"), text.Replace("\"thick\":", "\"density\":"), text.Replace("\"void\":0,", "\"void\":0,\"extra\":1,"),
                text.Replace("\"hdr\":0", "\"hdr\":0.5"), text.Replace("\"void\":0,", "\"cap\":256,\"void\":0,"), text.Replace("\"floor\":", "\"ground\":"), "{}", "[]", "not json" })
            Assert.Throws<InvalidDataException>(() => AerialLookFile.Read(Encoding.UTF8.GetBytes(bad)), bad.Length > 40 ? bad[..40] : bad);
    }

    // Golden vectors for the page's JavaScript mirror ------------------------------------------------------------------------------------

    private static string GoldenPath() {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Anaximander.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("repository root"), "eng", "map-demo", "testdata", "aerial-golden.json");
    }

    /// <summary>The golden vectors: a look file and page evaluations (single looks and mixed paths) by this reference.</summary>
    internal static byte[] Golden() {
        var frames = Frames().ToList();
        var looks = frames.Select(f => AerialLook.Derive(f.Frame, TestSalt.Value)).ToList();
        var decoded = looks.Select(l => l.Decode()).ToList();
        var random = new Random(3);
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true })) {
            w.WriteStartObject();
            w.WriteString("note", "Generated by UnitTests.Eep.AerialLookTests; checked by it and by eng/map-demo/view3d-aerial.test.js. Regenerate with ANAX_WRITE_GOLDEN=1.");
            w.WriteStartArray("looks");
            for (int i = 0; i < looks.Count; ++i) {
                var l = looks[i];
                w.WriteStartObject();
                w.WriteString("name", frames[i].Name);
                void Ints(string n, IEnumerable<int> v) { w.WriteStartArray(n); foreach (int x in v) w.WriteNumberValue(x); w.WriteEndArray(); }
                Ints("ext", l.Ext); Ints("scatter", l.Scatter); w.WriteNumber("reach", l.Reach); Ints("light", l.Light); Ints("tone", l.Tone); w.WriteNumber("hdr", l.Hdr);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("sky"); foreach (byte b in AerialSky.Table(EnvironmentFrame.Default, TestSalt.Value)) w.WriteNumberValue(b); w.WriteEndArray();
            w.WriteStartArray("cases");
            // 0-63: twelve equal pieces (one look for the first 32); 64-95: one to six pieces of random lengths, as the page's column walk gives.
            for (int c = 0; c < 96; ++c) {
                int surface = c % looks.Count;
                double pitch = c % 8 == 0 ? Math.PI / 2 : random.NextDouble() * Math.PI / 2, heading = random.NextDouble() * 2 * Math.PI;
                var dir = new Vec3(Math.Sin(heading) * Math.Cos(pitch), Math.Cos(heading) * Math.Cos(pitch), -Math.Sin(pitch));
                var eye = c % 8 == 0 ? Down : new Vec3((random.NextDouble() - 0.5) * 0.8, (random.NextDouble() - 0.5) * 0.8, -1).Normalized();
                double length = Math.Round(c % 8 == 0 ? 256 : Math.Pow(10, random.NextDouble() * 3.4), 6);
                var drawn = new Vec3(random.Next(256) / 255d, random.Next(256) / 255d, random.Next(256) / 255d);
                List<(int Look, double Length)> pieces;
                if (c < 64) pieces = Enumerable.Range(0, AerialHaze.Steps).Select(_ => (c < 32 ? surface : random.Next(looks.Count), length / AerialHaze.Steps)).ToList();
                else {
                    int n = 1 + random.Next(6);
                    var cuts = Enumerable.Range(0, n - 1).Select(_ => random.NextDouble()).Append(0).Append(1).OrderBy(v => v).ToArray();
                    pieces = Enumerable.Range(0, n).Select(i => (random.Next(looks.Count), (cuts[i + 1] - cuts[i]) * length)).ToList();
                }
                pieces = pieces.Select(p => (p.Look, Math.Round(p.Length, 6))).ToList();
                w.WriteStartObject();
                w.WriteNumber("surface", surface);
                w.WriteStartArray("pieces");
                foreach (var (look, pieceLength) in pieces) { w.WriteStartArray(); w.WriteNumberValue(look); w.WriteNumberValue(pieceLength); w.WriteEndArray(); }
                w.WriteEndArray();
                void Vec(string n, Vec3 v) { w.WriteStartArray(n); w.WriteNumberValue(Math.Round(v.X, 12)); w.WriteNumberValue(Math.Round(v.Y, 12)); w.WriteNumberValue(Math.Round(v.Z, 12)); w.WriteEndArray(); }
                Vec("dir", dir); Vec("eye", eye); Vec("drawn", drawn);
                // Computed from the rounded inputs written above, so the mirror sees exactly these.
                var shown = AerialHaze.Apply(Round(drawn), decoded[surface], pieces.Select(p => (decoded[p.Look], p.Length)).ToList(), Round(dir), Round(eye));
                Vec("shown", shown);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return stream.ToArray();
        static Vec3 Round(Vec3 v) => new(Math.Round(v.X, 12), Math.Round(v.Y, 12), Math.Round(v.Z, 12));
    }

    [Test]
    public void GoldenVectorsForThePageMirrorAreCurrent() {
        string path = GoldenPath();
        byte[] golden = Golden();
        if (Environment.GetEnvironmentVariable("ANAX_WRITE_GOLDEN") == "1") {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, golden);
        }
        Assert.That(File.Exists(path), Is.True, "eng/map-demo/testdata/aerial-golden.json is missing: run this test with ANAX_WRITE_GOLDEN=1");
        Assert.That(Encoding.UTF8.GetString(File.ReadAllBytes(path)).ReplaceLineEndings("\n"), Is.EqualTo(Encoding.UTF8.GetString(golden).ReplaceLineEndings("\n")),
            "the reference changed: review it, then regenerate with ANAX_WRITE_GOLDEN=1");
    }

    [Test]
    public void SkyTableFollowsTheGridDefaultOnly() {
        var sky = AerialSky.Table(EnvironmentFrame.Default, TestSalt.Value);
        Assert.That(sky.Length, Is.EqualTo(17 * 8 * 3));
        Assert.That(AerialSky.Table(EnvironmentFrame.Default, TestSalt.Value), Is.EqualTo(sky), "repeatable");
        // Brighter toward the sun near the horizon than away from it, and the zenith bluer than red.
        int Row(int r, int c, int ch) => sky[(r * 8 + c) * 3 + ch];
        Assert.That(Row(9, 0, 0) + Row(9, 0, 1) + Row(9, 0, 2), Is.GreaterThan(Row(9, 7, 0) + Row(9, 7, 1) + Row(9, 7, 2)));
        Assert.That(Row(16, 4, 2), Is.GreaterThan(Row(16, 4, 0)));
        // The file's sky is the grid default's whatever the regions' looks are.
        using var document = JsonDocument.Parse(AerialLookFile.Write(new[] { AerialRegion.From(5, 5, EnvironmentField.Uniform(TestFrames.DenseFog()), 0, 0, TestSalt.Value) }, EnvironmentFrame.Default, TestSalt.Value));
        Assert.That(document.RootElement.GetProperty("sky").EnumerateArray().Select(v => (byte)v.GetInt32()), Is.EqualTo(sky));
    }

    // CIE76 between two displayed sRGB colours (0..1), D65.
    internal static double DeltaE76(Vec3 a, Vec3 b) {
        var la = Lab(a); var lb = Lab(b);
        return Math.Sqrt((la.X - lb.X) * (la.X - lb.X) + (la.Y - lb.Y) * (la.Y - lb.Y) + (la.Z - lb.Z) * (la.Z - lb.Z));
    }

    private static Vec3 Lab(Vec3 srgb) {
        var l = srgb.Map(c => WaterFog.SrgbToLinear(Math.Clamp(c, 0, 1)));
        double x = (0.4124 * l.X + 0.3576 * l.Y + 0.1805 * l.Z) / 0.95047, y = 0.2126 * l.X + 0.7152 * l.Y + 0.0722 * l.Z,
            z = (0.0193 * l.X + 0.1192 * l.Y + 0.9505 * l.Z) / 1.08883;
        static double F(double t) => t > 216d / 24389 ? Math.Cbrt(t) : (24389d / 27 * t + 16) / 116;
        return new Vec3(116 * F(y) - 16, 500 * (F(x) - F(y)), 200 * (F(y) - F(z)));
    }
}
