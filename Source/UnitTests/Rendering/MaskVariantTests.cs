using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Anaximander;
using NUnit.Framework;

namespace UnitTests.Rendering;

/// <summary>
/// Source-texel mask reduction. Expected values come from the fixture generator's analytic table (expected.json /
/// README), from hand-computed small images, and from a brute-force area oracle written here; none calls the builder.
/// </summary>
[TestFixture, Category("Rendering")]
public class MaskVariantTests {
    internal static DecodedTexture Decode(string fixture) => BoundedTextureDecoder.Decode(TextureDecodeTests.Asset(fixture));
    private static MaskVariant Build(string fixture, byte threshold) {
        var decoded = Decode(fixture);
        return MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, threshold);
    }
    private static byte[] Pixel(MaskVariant variant, int level, int x, int y) {
        var mip = variant.Levels[level];
        return mip.Pixels.AsSpan((y * mip.Width + x) * 4, 4).ToArray();
    }

    // ---- The fixtures' recorded coverage ------------------------------------------------------------------------------------

    [Test]
    public void AlphaMaskCutoff128PassesExactlyHalfAndCutoff255ExactlyAQuarterWithEqualityPassing() {
        var decoded = Decode("textures/alpha-mask.jp2");
        // Source alpha per column is (0, 64, 128, 255): texel alpha 128 == cutoff 128 must pass.
        Assert.That(decoded.Rgba.Where((_, i) => i % 4 == 3).Distinct().OrderBy(a => a), Is.EqualTo(new byte[] { 0, 64, 128, 255 }));
        void Check(byte threshold, int expectedAlpha, double fraction) {
            var variant = MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, threshold);
            Assert.That(variant.Levels[0].Pixels.AsSpan().ToArray()[3], Is.EqualTo(expectedAlpha), $"threshold {threshold}");
            Assert.That(variant.Coverage, Is.EqualTo(fraction).Within(.5 / 255 + 1e-9), $"threshold {threshold}");
        }
        Check(128, 128, .5);   // 127.5 rounds half up
        Check(129, 64, .25);   // equality is the only difference between 128 and 129
        Check(255, 64, .25);
        Check(64, 191, .75);   // 64 == cutoff passes
        Check(65, 128, .5);
        Check(1, 191, .75);    // alpha 0 never passes
        // Mean alpha is 111.75/255 = 0.4382: neither cutoff coverage may equal it.
        Assert.That(Build("textures/alpha-mask.jp2", 128).Coverage, Is.Not.EqualTo(111.75 / 255).Within(.01));
        // Finest level: each source column is a texel. Passing columns carry the source RGB, failing ones nothing.
        var finest = Build("textures/alpha-mask.jp2", 128).Levels[^1];
        Assert.That((finest.Width, finest.Height), Is.EqualTo((4, 4)));
        for (int y = 0; y < 4; ++y)
            for (int x = 0; x < 4; ++x)
                Assert.That(finest.Pixels.AsSpan((y * 4 + x) * 4, 4).ToArray(), Is.EqualTo(x >= 2 ? new byte[] { 200, 100, 40, 255 } : new byte[] { 0, 0, 0, 0 }), $"({x},{y})");
    }

    [Test]
    public void FenceCutoutKeepsSevenSixteenthsAndNoHoleRgbAnywhere() {
        // 64x64, each 8x8 cell has bars of RGBA (32,180,80,255); holes hold the vivid RGB (250,1,240) at alpha 0.
        foreach (byte threshold in new byte[] { 1, 128, 255 }) {
            var variant = Build("textures/fence-cutout.jp2", threshold);
            Assert.That(variant.Coverage, Is.EqualTo(7d / 16).Within(.5 / 255 + 1e-9), "threshold " + threshold);
            foreach (var level in variant.Levels)
                for (int i = 0; i < level.Width * level.Height; ++i) {
                    var rgb = level.Pixels.AsSpan(i * 4, 3).ToArray();
                    Assert.That(rgb, Is.EqualTo(new byte[] { 32, 180, 80 }).Or.EqualTo(new byte[] { 0, 0, 0 }), $"{level.Width}x{level.Height} cell {i}: hole color leaked");
                }
        }
    }

    [Test]
    public void HiddenPictureStillReducesToGrayBecauseTheMaskIsBuiltFromTheFullResolutionTexels() {
        // Every aligned 4x4 block averages RGB128, alpha 255 everywhere. A reduced JPEG2000 reconstruction gave 130.5.
        var variant = Build("textures/hidden-picture.jp2", 1);
        foreach (var level in variant.Levels)
            for (int i = 0; i < level.Width * level.Height; ++i)
                Assert.That(level.Pixels.AsSpan(i * 4, 4).ToArray(), Is.EqualTo(new byte[] { 128, 128, 128, 255 }), $"{level.Width}x{level.Height}");
    }

    [Test]
    public void AnAlphaZeroTextureHasNoCoverageAndNoRgbAtAnyThresholdAboveZero() {
        var decoded = Decode("textures/alpha-zero-rgb.jp2");
        Assert.That(decoded.Rgba.Where((b, i) => i % 4 != 3 && b != 0).Any(), Is.True, "the source does hold vivid RGB under alpha 0");
        foreach (byte threshold in new byte[] { 1, 2, 128, 255 }) {
            var variant = MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, threshold);
            foreach (var level in variant.Levels) Assert.That(level.Pixels.AsSpan().ToArray(), Is.All.EqualTo((byte)0), "threshold " + threshold);
        }
    }

    [Test]
    public void AnOpaqueTextureIsFullyOpaqueAtEveryThresholdAndKeepsItsColor() {
        foreach (byte threshold in new byte[] { 1, 128, 255 }) {
            var variant = Build("textures/solid-gray84.jp2", threshold);
            foreach (var level in variant.Levels)
                for (int i = 0; i < level.Width * level.Height; ++i)
                    Assert.That(level.Pixels.AsSpan(i * 4, 4).ToArray(), Is.EqualTo(new byte[] { 84, 84, 84, 255 }));
        }
    }

    // ---- Hidden RGB, selected-area color, averaged alpha --------------------------------------------------------------------

    [Test]
    public void RgbUnderAlphaBelowTheThresholdNeverContributesEvenWhenVivid() {
        // 2x2: three failing texels with vivid RGB (alpha 0, 100, 127) and one passing texel.
        byte[] rgba = [255, 0, 240, 0,   0, 255, 0, 100,
                       0, 0, 255, 127,   10, 20, 30, 255];
        var variant = MaskVariantBuilder.Build(2, 2, rgba, 128);
        Assert.That(Pixel(variant, 0, 0, 0), Is.EqualTo(new byte[] { 10, 20, 30, 64 }), "quarter coverage, only the passing texel's RGB");
        var finest = variant.Levels[^1];
        for (int i = 0; i < 3; ++i) Assert.That(finest.Pixels.AsSpan(i * 4, 4).ToArray(), Is.EqualTo(new byte[] { 0, 0, 0, 0 }));
        // Lowering the threshold to include alpha 127 admits that texel's RGB, and only that one.
        var lower = MaskVariantBuilder.Build(2, 2, rgba, 101);
        Assert.That(Pixel(lower, 0, 0, 0), Is.EqualTo(new byte[] { 5, 10, 143, 128 }), "(0,0,255) and (10,20,30) averaged by equal area");
    }

    [Test]
    public void PassingTexelsContributeColorByAreaNotWeightedByTheirOwnAlpha() {
        // Both pass 128: alpha-weighted ordinary color would lean toward the opaque texel (about 33,0,133).
        byte[] rgba = [100, 0, 0, 128,   0, 0, 200, 255];
        var variant = MaskVariantBuilder.Build(2, 1, rgba, 128);
        Assert.That(Pixel(variant, 0, 0, 0), Is.EqualTo(new byte[] { 50, 0, 100, 255 }));
        var ordinary = Texture.FromRgba(2, 1, rgba).Levels[0].Pixels.AsSpan().ToArray();
        Assert.That(ordinary[0], Is.EqualTo(33).Within(1)); Assert.That(ordinary[2], Is.EqualTo(133).Within(1));
        Assert.That(ordinary, Is.Not.EqualTo(Pixel(variant, 0, 0, 0)));
    }

    [Test]
    public void CoverageIsTheSourceTexelFractionNotWhatTheMeanOrMipAlphaWouldSuggest() {
        // 12 texels at alpha 127 and 4 at alpha 255: mean alpha 159 would pass a cutoff of 128 everywhere.
        var rgba = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; ++i) { rgba[i * 4] = 90; rgba[i * 4 + 3] = (byte)(i % 4 == 0 ? 255 : 127); }
        var variant = MaskVariantBuilder.Build(4, 4, rgba, 128);
        Assert.That(variant.Levels[0].Pixels[3], Is.EqualTo(64), "exactly 4/16");
        Assert.That(Texture.FromRgba(4, 4, rgba).Levels[0].Pixels[3], Is.EqualTo(159), "the ordinary mean alpha that must not be used");
        // The opposite: half the texels opaque gives mean 127.5, below a cutoff of 128, yet half the area passes.
        var half = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; ++i) half[i * 4 + 3] = (byte)(i % 2 == 0 ? 255 : 0);
        Assert.That(MaskVariantBuilder.Build(4, 4, half, 128).Levels[0].Pixels[3], Is.EqualTo(128));
        Assert.That(Texture.FromRgba(4, 4, half).Levels[0].Pixels[3], Is.EqualTo(127));
    }

    // ---- Brute-force area oracle over non power-of-two sources ---------------------------------------------------------------

    /// <summary>Brute-force exact area oracle for one cell of an lw x lh level over a width x height source (independent of the builder).</summary>
    internal static (double Area, double PassArea, double[] Color) CellOracle(int width, int height, byte[] rgba, byte threshold, int lw, int lh, int cx, int cy) {
        // Cell covers source rectangle [cx*W/lw, (cx+1)*W/lw) x [cy*H/lh, (cy+1)*H/lh).
        double x0 = (double)cx * width / lw, x1 = (double)(cx + 1) * width / lw;
        double y0 = (double)cy * height / lh, y1 = (double)(cy + 1) * height / lh;
        double area = 0, passArea = 0; var color = new double[3];
        for (int y = (int)Math.Floor(y0); y < Math.Ceiling(y1); ++y)
            for (int x = (int)Math.Floor(x0); x < Math.Ceiling(x1); ++x) {
                double overlap = (Math.Min(x + 1, x1) - Math.Max(x, x0)) * (Math.Min(y + 1, y1) - Math.Max(y, y0));
                area += overlap;
                if (rgba[(y * width + x) * 4 + 3] < threshold) continue;
                passArea += overlap;
                for (int c = 0; c < 3; ++c) color[c] += rgba[(y * width + x) * 4 + c] * overlap;
            }
        return (area, passArea, color);
    }

    [TestCase(1, 1)] [TestCase(3, 5)] [TestCase(5, 3)] [TestCase(7, 7)] [TestCase(33, 17)] [TestCase(100, 37)]
    [TestCase(64, 64)] [TestCase(1, 32)] [TestCase(40, 1)] [TestCase(257, 3)] [TestCase(31, 33)]
    public void EveryLevelMatchesAnIndependentBruteForceAreaOracleAndTheColorChainsDimensions(int width, int height) {
        var random = new Random(width * 1000 + height);
        var rgba = new byte[width * height * 4];
        random.NextBytes(rgba);
        for (int i = 0; i < width * height; ++i) if (random.Next(4) == 0) rgba[i * 4 + 3] = (byte)(random.Next(2) * 255);
        foreach (byte threshold in new byte[] { 1, 100, 200, 255 }) {
            var variant = MaskVariantBuilder.Build(width, height, rgba, threshold);
            var chain = TextureMipBuilder.Build(width, height, rgba).Levels;
            Assert.That(variant.Levels.Select(l => (l.Width, l.Height)), Is.EqualTo(chain.Select(l => (l.Width, l.Height))), "same dimensions as the color chain");
            foreach (var level in variant.Levels) {
                for (int cy = 0; cy < level.Height; ++cy)
                    for (int cx = 0; cx < level.Width; ++cx) {
                        var (area, passArea, color) = CellOracle(width, height, rgba, threshold, level.Width, level.Height, cx, cy);
                        var actual = level.Pixels.AsSpan((cy * level.Width + cx) * 4, 4);
                        string where = $"{width}x{height} t{threshold} level {level.Width}x{level.Height} cell ({cx},{cy})";
                        Assert.That(actual[3], Is.EqualTo(255 * passArea / area).Within(.5 + 1e-6), where + " coverage");
                        for (int c = 0; c < 3; ++c)
                            Assert.That(actual[c], Is.EqualTo(passArea > 0 && actual[3] > 0 ? color[c] / passArea : 0).Within(.5 + 1e-6), where + " rgb" + c + " (a cell whose coverage rounds to alpha 0 carries no RGB)");
                    }
            }
        }
    }

    [Test]
    public void BuildingTwiceGivesByteIdenticalChains() {
        var decoded = Decode("textures/fence-cutout.jp2");
        var first = MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, 128);
        var second = MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, 128);
        Assert.That(second.Levels.Select(l => l.Pixels.ToArray()), Is.EqualTo(first.Levels.Select(l => l.Pixels.ToArray())));
    }

    [Test]
    public void ToTextureWrapsTheChainForTheSamplerWithTheSameLevels() {
        var variant = Build("textures/alpha-mask.jp2", 128);
        var texture = variant.ToTexture();
        Assert.That(texture.Levels, Is.EqualTo(variant.Levels));
        Assert.That(texture.OpaqueShare, Is.EqualTo(variant.Coverage));
        Assert.That(texture.AverageColor.A, Is.EqualTo(128));
    }

    // ---- Arguments and cancellation ---------------------------------------------------------------------------------------------

    [Test]
    public void ThresholdZeroAndMalformedSourcesAreRejectedBeforeAnyWork() {
        Assert.Throws<ArgumentOutOfRangeException>(() => MaskVariantBuilder.Build(1, 1, new byte[4], 0));
        Assert.Throws<InvalidDataException>(() => MaskVariantBuilder.Build(2, 2, new byte[4], 1));
        Assert.Throws<InvalidDataException>(() => MaskVariantBuilder.Build(0, 1, [], 1));
        Assert.Throws<InvalidDataException>(() => MaskVariantBuilder.Build(4097, 1, new byte[4097 * 4], 1));
        Assert.Throws<InvalidDataException>(() => MaskVariantBuilder.Build(4096, 4096 / 2 + 1, Array.Empty<byte>(), 1));
    }

    [Test]
    public void CancellationIsObservedInsideTheSourceAccumulationRowByRow() {
        var rgba = new byte[64 * 64 * 4];
        using var source = new CancellationTokenSource();
        int last = -1;
        Assert.Throws<OperationCanceledException>(() => MaskVariantBuilder.Build(64, 64, rgba, 1, source.Token, row => { last = row; if (row == 20) source.Cancel(); }));
        Assert.That(last, Is.EqualTo(20), "no row after the cancelling one was accumulated");
        using var already = new CancellationTokenSource(); already.Cancel();
        int calls = 0;
        Assert.Throws<OperationCanceledException>(() => MaskVariantBuilder.Build(64, 64, rgba, 1, already.Token, _ => ++calls));
        Assert.That(calls, Is.Zero, "a precancelled token does no accumulation");
    }

    [Test]
    public void ACellWhoseCoverageRoundsToAlphaZeroCarriesNoRgbSoAlphaZeroAlwaysMeansRgbZero() {
        // One passing vivid texel among 4096: coverage 1/4096 < 1/510, so alpha rounds to 0 at the coarse levels.
        var rgba = new byte[64 * 64 * 4];
        rgba[3] = 255; rgba[0] = 200; rgba[1] = 100; rgba[2] = 50;
        var variant = MaskVariantBuilder.Build(64, 64, rgba, 255);
        Assert.That(variant.Levels[0].Pixels.AsSpan().ToArray(), Is.EqualTo(new byte[] { 0, 0, 0, 0 }));
        foreach (var level in variant.Levels)
            for (int i = 0; i < level.Width * level.Height; ++i)
                if (level.Pixels[i * 4 + 3] == 0) Assert.That(level.Pixels.AsSpan(i * 4, 3).ToArray(), Is.EqualTo(new byte[] { 0, 0, 0 }));
        Assert.That(variant.Levels[^1].Pixels.AsSpan(0, 4).ToArray(), Is.EqualTo(new byte[] { 200, 100, 50, 64 }), "the passing texel's own 2x2 cell keeps its RGB at coverage 1/4");
    }
}
