using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// The render goldens (ADR 0083; re-recorded after the sun's specular became a cone average and data textures were drawn; panels F1 to F11 and the visibility pair): PBR faces drawn from their
/// material's base colour and factors in 2D and in sprites. The goldens were recorded after the before (PBR faces omitted) and after
/// pictures were compared side by side. Pixel checks pin what the pictures must show whatever the hashes.
/// This file renders through APIs that existed before PBR faces were drawn, so the same scenes render the before pictures on such a build.
/// </summary>
[TestFixture, Category("Rendering")]
public class PbrRenderTests {
    // SHA-256 of the bitmap bytes, recorded after review (re-recorded for the cone that shrinks with roughness for the normal map's green axis, and for the balls lit as round, ADR 0099).
    private static readonly Dictionary<string, string> Goldens = new() {
        ["day-default"] = "245731EFF299D05E9727C71717E1768D463F10F97E3EF743FD5C75C79EF5ED34",
        ["day-classic"] = "26344544F44076AE9B2D7375351E8511501A36E88ECB877AF9D127459E4D74FF",
        ["day-hdr"] = "F7D31DB9FD47CA3C6AD934F3774B5B3F18E1FC52E7CB2FC063962DBE31644B8C",
        ["day-low-sun"] = "4D2C386FD48BF5D892421FFB05A1582871E4779CB3DD0ABD631D81E9995672E4",
        ["day-moonlit"] = "3DA5282A0AFC6D7C598D902D2EA7CA0D3286A88A321FB960F3D55DB0B82DE2E1",
        ["day-disabled"] = "35BA0A496A5CD747D27F42F0B89360F1191BF8F1D0CC55DFBFA66087CA62E309",
        ["night-pitch-black"] = "E7A4DF511260516844CE3F9B4F5E776231FBC1582992EE10618CF02243DB8181",
        ["night-moonlit"] = "9ACAE53D2CEC491A0B0215942F5268EDDAF906FBB597127536CCFFDCCB9E9E46",
        ["sprite-hdr"] = "B481AD9686DA1046BD5FF996B3CF2D6FAAFF94F1E81B80C2C2C289D1B73372FA",
        ["sprite-disabled"] = "105AB3BF136FD0233F0C346B79A07027A710E46F1F0CA05890FF7F4F483B498B",
    };

    private static byte Factor(float value) => (byte)Math.Clamp((int)MathF.Floor(value * 255f + 0.5f), 0, 255);

    /// <summary>The unlit base colour of a white-texel face (the classic path): <c>linear_to_srgb(srgb_to_linear(texel) * factor)</c> per channel.</summary>
    private static SKColor Unlit(float r, float g, float b, byte texelR = 255, byte texelG = 255, byte texelB = 255) {
        static byte Channel(byte texel, float factor) =>
            DisplayTransform.ToByte(WaterFog.LinearToSrgb(Math.Clamp(WaterFog.SrgbToLinear(texel / 255d) * (Factor(factor) / 255d), 0, 1)));
        return new SKColor(Channel(texelR, r), Channel(texelG, g), Channel(texelB, b));
    }

    private static readonly double[] Columns = [-7.5, -2.5, 2.5, 7.5];

    /// <summary>The pixels of the inner square (2 x <paramref name="half"/> m) of a panel, row by row.</summary>
    private static SKColor[] Area(DirectBitmap image, (float X, float Y) at, int half = 7) {
        var list = new List<SKColor>();
        for (int dy = -half; dy < half; ++dy)
            for (int dx = -half; dx < half; ++dx) list.Add(PbrScene.At(image, at.X + dx + 0.5, at.Y + dy + 0.5));
        return list.ToArray();
    }

    private static SKColor[] Strip(DirectBitmap image, (float X, float Y) at) => Columns.Select(dx => PbrScene.At(image, at.X + dx, at.Y)).ToArray();

    [Test]
    public async Task TheDayRowDrawsEveryPanelFromItsMaterial() {
        var hashes = new Dictionary<string, string>();
        var rendered = new Dictionary<string, DirectBitmap>();
        var assets = new SculptRenderTests.Assets();
        var (prims, where) = PbrScene.DayRow(assets);
        try {
            using var empty = await PbrScene.RenderAsync(assets, null, []);
            foreach (var (name, frame) in PbrScene.DayFrames()) {
                var image = rendered[name] = await PbrScene.RenderAsync(assets, frame, prims);
                Fixtures.Review($"pbr-day-{name}.png", image.Bitmap);
                hashes[$"day-{name}"] = EnvironmentScene.Hash(image);
            }
            var unlit = rendered["disabled"];
            SKColor Ground(string name) => PbrScene.At(empty, where[name].X, where[name].Y);
            SKColor Centre(DirectBitmap image, string name) => PbrScene.At(image, where[name].X, where[name].Y);

            // The classic path: the unlit base colour, exactly.
            Assert.That(Centre(unlit, "F1"), Is.EqualTo(Unlit(0.3f, 0.6f, 0.25f)), "F1: white texel times the factor");
            Assert.That(Centre(unlit, "F9"), Is.EqualTo(new SKColor(255, 0, 0)), "F9: the override's red base colour replaces the document's");
            Assert.That(Centre(unlit, "F7"), Is.EqualTo(Unlit(0.05f, 0.05f, 0.05f)), "F7: the classic path draws no emissive");
            Assert.That(Centre(unlit, "F1-legacy"), Is.Not.EqualTo(Centre(unlit, "F1")), "a factor is linear, a legacy tint is not");
            // F10: BLEND with factor alpha 0 is absent; F10b ignores its fully transparent legacy entry.
            Assert.That(Centre(unlit, "F10a"), Is.EqualTo(Ground("F10a")), "F10a: blend with factor alpha 0 is not drawn");
            Assert.That(Centre(unlit, "F10b"), Is.EqualTo(Unlit(0.4f, 0.5f, 0.6f)), "F10b: drawn whatever its texture entry");
            // Data textures: those faces are drawn. Unlit, only the base colour shows: the normal, metallic-roughness and emissive
            // textures change nothing, so the bricks with and without a normal map and the two F7 panels are the same picture.
            Assert.That(Area(unlit, where["F8"]).Distinct().Count(), Is.GreaterThan(1), "F8: the bricks are drawn");
            Assert.That(Centre(unlit, "F8"), Is.Not.EqualTo(Ground("F8")));
            foreach (var other in new[] { "F8-flat", "F8-mirror", "F8-rotated" })
                Assert.That(Area(unlit, where[other]), Is.EqualTo(Area(unlit, where["F8"])), other + ": unlit, a normal map changes nothing");
            Assert.That(Area(unlit, where["F7-texture"]), Is.EqualTo(Area(unlit, where["F7"])), "an emissive texture is no light on the classic path");
            // The alpha modes on columns of alpha 0, 64, 128 and 255.
            var texel = new SKColor(200, 100, 40);
            var opaque = Strip(unlit, where["F5a"]);
            Assert.That(opaque.Distinct().Count(), Is.EqualTo(1), "F5a: OPAQUE ignores the texture's alpha"); Assert.That(opaque[0], Is.Not.EqualTo(Ground("F5a")));
            int Drawn(string name) => Strip(unlit, where[name]).Count(c => c != Ground(name));
            int Full(string name) => Strip(unlit, where[name]).Count(c => c == opaque[0]);
            Assert.That((Drawn("F5b"), Full("F5b")), Is.EqualTo((2, 2)), "F5b: MASK at 0.5 passes the 128 and 255 columns");
            Assert.That((Drawn("F5b-alpha"), Full("F5b-alpha")), Is.EqualTo((1, 1)), "MASK with factor alpha 0.6: only 255 passes (t >= 213)");
            Assert.That((Drawn("F5c"), Full("F5c")), Is.EqualTo((3, 1)), "F5c: BLEND blends 64 and 128, draws 255 fully, omits 0");
            Assert.That((Drawn("F5c-alpha"), Full("F5c-alpha")), Is.EqualTo((3, 0)), "BLEND with factor alpha 0.5: nothing is fully opaque");
            Assert.That(Drawn("fence-mask"), Is.LessThan(4)); Assert.That(Drawn("fence-opaque"), Is.EqualTo(4));
            // F8 lit: the normal map shades the bricks. Without it the bricks are flat; mirrored or rotated, the same map lights from other sides.
            foreach (var name in new[] { "hdr", "classic", "default", "low-sun" }) {
                var bricks = Area(rendered[name], where["F8"]);
                var flat = Area(rendered[name], where["F8-flat"]);
                Assert.That(bricks, Is.Not.EqualTo(flat), name + ": the normal map changes the shading");
                Assert.That(Area(rendered[name], where["F8-mirror"]), Is.Not.EqualTo(bricks), name + ": a mirrored normal map shades otherwise");
                Assert.That(Area(rendered[name], where["F8-rotated"]), Is.Not.EqualTo(bricks), name + ": a rotated normal map shades otherwise");
                double Mean(SKColor[] c) => c.Average(p => p.Red + p.Green + p.Blue);
                Assert.That(Mean(bricks), Is.EqualTo(Mean(flat)).Within(Mean(flat) * 0.35), name + ": bevels light and shade the bricks about as much as they are lit flat");
            }
            // F6: the transform moves the picture; the legacy repeats and rotation are not applied (the transform vectors pin the formula).
            Assert.That(Strip(unlit, where["F6"]), Is.Not.EqualTo(Strip(unlit, where["F6-plain"])));

            foreach (var (name, image) in rendered) {
                // Fullbright and glow on the texture entry change nothing.
                Assert.That(Centre(image, "F1-fullbright"), Is.EqualTo(Centre(image, "F1")), name + ": fullbright and glow are ignored");
            }
            // Lit, metal and rough differ from the unlit base colour; the HDR sky lights the mirror (F3) differently from the classic sky.
            Assert.That(Centre(rendered["hdr"], "F3"), Is.Not.EqualTo(Centre(rendered["classic"], "F3")));
            Assert.That(Centre(rendered["hdr"], "F2"), Is.Not.EqualTo(Centre(unlit, "F2")));
            // The submerged panel is fogged by the water above it.
            Assert.That(Centre(rendered["hdr"], "F2-submerged"), Is.Not.EqualTo(Centre(rendered["hdr"], "F2")));
            AssertGoldens(hashes);
        } finally { foreach (var image in rendered.Values) image.Dispose(); }
    }

    [Test]
    public async Task TheNightSetIsLitByTheEmissiveFactorAndTheLocalLights() {
        var hashes = new Dictionary<string, string>();
        var assets = new SculptRenderTests.Assets();
        var (prims, lights, where) = PbrScene.NightSet(assets);
        var frames = new (string Name, EnvironmentFrame Frame)[] { ("pitch-black", TestFrames.PitchBlack()), ("moonlit", TestFrames.Moonlit(0.6)) };
        foreach (var (name, frame) in frames) {
            using var image = await PbrScene.RenderAsync(assets, frame, prims, lights);
            using var unlitByLights = await PbrScene.RenderAsync(assets, frame, prims);
            Fixtures.Review($"pbr-night-{name}.png", image.Bitmap);
            hashes[$"night-{name}"] = EnvironmentScene.Hash(image);
            SKColor Centre(DirectBitmap bitmap, string at) => PbrScene.At(bitmap, where[at].X, where[at].Y);
            // F7: the emissive factor shows at full strength at night (linear 1, 0.5, 0 over a dark base).
            var glow = Centre(image, "F7");
            Assert.That(glow.Red, Is.GreaterThanOrEqualTo(250), name); Assert.That((int)glow.Green, Is.InRange(170, 205), name); Assert.That((int)glow.Blue, Is.LessThan(60), name);
            // The emissive texture's cells of white, mid grey (sRGB 128, linear 0.216) and black scale the factor: full glow, about a fifth of it
            // (display red about 128) and none (the dark base alone).
            var pattern = Area(image, where["F7-pattern"], 6);
            Assert.That(pattern.Count(c => c.Red >= 250), Is.GreaterThan(20), name + ": white cells glow at full strength");
            Assert.That(pattern.Count(c => c.Red is >= 110 and <= 150), Is.GreaterThan(20), name + ": mid grey cells glow at their linear share");
            Assert.That(pattern.Count(c => c.Red < 60), Is.GreaterThan(20), name + ": black cells are the dark base");
            // The point light and the projector light PBR faces as they light legacy ones.
            foreach (var lit in new[] { "panel-point", "sphere-point", "panel-projector", "sphere-projector", "F2-point", "blend-point" }) {
                var on = Centre(image, lit); var off = Centre(unlitByLights, lit);
                Assert.That(on.Red + on.Green + on.Blue, Is.GreaterThan(off.Red + off.Green + off.Blue), $"{name}: {lit} is lit by its light");
            }
        }
        AssertGoldens(hashes);
    }

    [Test]
    public async Task ASpriteDrawsItsPbrFacesYawAveraged() {
        var hashes = new Dictionary<string, string>();
        var assets = new SculptRenderTests.Assets();
        var metal = PbrScene.Material(assets, PbrScene.Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f));
        var prims = new[] { PbrScene.Panel(0, 0, metal, z: 0, scale: new Vector3(8, 8, 1)) };
        await using var cache = PbrScene.Cache(assets);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        foreach (var (name, frame) in new (string, EnvironmentFrame)[] { ("hdr", TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 })), ("disabled", null) }) {
            var sprite = await renderer.RenderSpriteAsync(prims, 256, frame, CancellationToken.None);
            using var bitmap = SKBitmap.Decode(sprite.Png);
            Fixtures.Review($"pbr-sprite-{name}.png", bitmap);
            hashes[$"sprite-{name}"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sprite.Png));
            var centre = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
            Assert.That(centre.Alpha, Is.EqualTo(255), name);
            if (frame == null) Assert.That(centre.WithAlpha(255), Is.EqualTo(Unlit(0.9f, 0.6f, 0.2f)), "unlit: the base colour");
        }
        Assert.That(hashes["sprite-hdr"], Is.Not.EqualTo(hashes["sprite-disabled"]));
        AssertGoldens(hashes);
    }

    /// <summary>
    /// The time stop line (1.5 x): a region covered with PBR panels against its legacy twin (the same panels as legacy faces of the
    /// same colour), both under an HDR sky with a low sun. Explicit: timing is measured on a quiet machine, not asserted in every run.
    /// </summary>
    [Test, Explicit("timing; run on a quiet machine")]
    public async Task APbrHeavyRegionRendersWithinOneAndAHalfTimesItsLegacyTwin() {
        var assets = new SculptRenderTests.Assets();
        var mask = assets.Add("textures/fence-cutout.jp2").Id;
        var materials = new[] {
            PbrScene.Material(assets, PbrScene.Json([0.3f, 0.6f, 0.25f, 1f], 0, 1)),
            PbrScene.Material(assets, PbrScene.Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f)),
            PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0, 0.6f, mode: "MASK", baseTexture: mask)),
            PbrScene.Material(assets, PbrScene.Json([0.4f, 0.5f, 0.6f, 0.7f], 0, 0.8f, mode: "BLEND")),
        };
        var pbr = new List<Prim>(); var legacy = new List<Prim>();
        for (int i = 0; i < 8; ++i)
            for (int j = 0; j < 8; ++j) {
                float x = 16 + 32 * i, y = 16 + 32 * j; int k = (i + j) % materials.Length;
                pbr.Add(PbrScene.Panel(x, y, materials[k], scale: new Vector3(30, 30, 1)));
                var twin = PbrScene.Plywood(face => face.RGBA = new Color4(0.6f, 0.8f, 0.55f, k == 3 ? 0.7f : 1f));
                if (k == 2) twin.DefaultTexture.TextureID = new UUID(mask);
                legacy.Add(ShapeRenderTests.Prim(PrimShape.Box, new Vector3(x, y, PbrScene.PanelTop), new Vector3(30, 30, 1), entry: twin));
            }
        var frame = TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5, SunRotation = TestFrames.Body(30, 200) });
        async Task<double> Median(List<Prim> prims) {
            var times = new List<double>();
            for (int run = 0; run < 7; ++run) {
                var watch = Stopwatch.StartNew();
                using (await PbrScene.RenderAsync(assets, frame, prims)) { }
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            times.Sort(); return times[times.Count / 2];
        }
        await Median(legacy); await Median(pbr);
        double legacyMs = await Median(legacy), pbrMs = await Median(pbr);
        TestContext.Progress.WriteLine($"legacy {legacyMs:F1} ms, PBR {pbrMs:F1} ms, ratio {pbrMs / legacyMs:F3}");
        Assert.That(pbrMs / legacyMs, Is.LessThanOrEqualTo(1.5));
    }

    private static void AssertGoldens(Dictionary<string, string> hashes) {
        string all = string.Join(' ', hashes.Select(h => h.Key + '=' + h.Value));
        foreach (var (name, hash) in hashes) {
            Assert.That(Goldens.ContainsKey(name), Is.True, $"{name} has no recorded golden; all hashes: {all}");
            Assert.That(hash, Is.EqualTo(Goldens[name]), $"{name}; all hashes: {all}");
        }
    }
}
