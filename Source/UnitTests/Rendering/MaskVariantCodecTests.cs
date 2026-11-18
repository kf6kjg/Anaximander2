using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Anaximander;
using NUnit.Framework;

namespace UnitTests.Rendering;

/// <summary>Grouped, versioned mask-variant payload: round trips, bounds and forged-payload rejection.</summary>
[TestFixture, Category("Rendering")]
public class MaskVariantCodecTests {
    private static MaskVariant Variant(int width, int height, byte threshold, int seed = 1) {
        var random = new Random(seed);
        var rgba = new byte[width * height * 4];
        random.NextBytes(rgba);
        return MaskVariantBuilder.Build(width, height, rgba, threshold);
    }

    private static void AssertForged(byte[] bytes, string why) =>
        Assert.Throws<InvalidDataException>(() => MaskVariantCodec.Decode(bytes), why);

    [Test]
    public void AGroupOfSeveralThresholdsRoundTripsEveryLevelByteForByte() {
        var group = new[] { Variant(64, 48, 1, 1), Variant(64, 48, 128, 2), Variant(64, 48, 255, 3) };
        var bytes = MaskVariantCodec.Encode(group);
        Assert.That(bytes[..4], Is.EqualTo("AXMK"u8.ToArray()));
        Assert.That(bytes[4], Is.EqualTo(MaskVariantCodec.Version)); Assert.That(bytes[5], Is.EqualTo(3));
        var decoded = MaskVariantCodec.Decode(bytes);
        Assert.That(decoded.Select(v => v.Threshold), Is.EqualTo(new byte[] { 1, 128, 255 }));
        for (int v = 0; v < 3; ++v) {
            Assert.That(decoded[v].Levels.Length, Is.EqualTo(group[v].Levels.Length));
            for (int i = 0; i < decoded[v].Levels.Length; ++i) {
                Assert.That((decoded[v].Levels[i].Width, decoded[v].Levels[i].Height), Is.EqualTo((group[v].Levels[i].Width, group[v].Levels[i].Height)));
                Assert.That(decoded[v].Levels[i].Pixels.ToArray(), Is.EqualTo(group[v].Levels[i].Pixels.ToArray()));
            }
        }
        Assert.That(MaskVariantCodec.Encode(decoded), Is.EqualTo(bytes), "re-encoding is stable");
    }

    [Test]
    public void ASingleVariantAndRealFixtureCoverageRoundTrip() {
        var variant = MaskVariantBuilder.Build(4, 4, MaskVariantTests.Decode("textures/alpha-mask.jp2").Rgba, 128);
        var decoded = MaskVariantCodec.Decode(MaskVariantCodec.Encode([variant]));
        Assert.That(decoded, Has.Length.EqualTo(1));
        Assert.That(decoded[0].Coverage, Is.EqualTo(variant.Coverage));
        Assert.That(decoded[0].ToTexture().Levels.Select(l => l.Pixels.ToArray()), Is.EqualTo(variant.Levels.Select(l => l.Pixels.ToArray())));
    }

    [Test]
    public void ASixteenVariantGroupOfMaximumSizeStaysWithinTheDeclaredBoundAndUnderTheStoreValueCap() {
        var group = Enumerable.Range(1, 16).Select(i => Variant(32, 32, (byte)(i * 15), i)).ToArray();
        Assert.That(group[0].Levels.Length, Is.EqualTo(6));
        var bytes = MaskVariantCodec.Encode(group);
        Assert.That(bytes.Length, Is.EqualTo(MaskVariantCodec.MaximumBytes), "16 variants of the largest chain are exactly the maximum");
        Assert.That(bytes.Length, Is.LessThan(1024 * 1024));
        Assert.That(MaskVariantCodec.Decode(bytes), Has.Length.EqualTo(16));
        // A seventeenth variant cannot be encoded, nor can an oversize blob be decoded.
        Assert.Throws<ArgumentException>(() => MaskVariantCodec.Encode(group.Append(Variant(32, 32, 255)).ToArray()));
        AssertForged([.. bytes, 0], "one byte over the maximum");
    }

    [Test]
    public void EncodeRejectsEmptyUnsortedDuplicateZeroAndNullVariants() {
        var a = Variant(8, 8, 10); var b = Variant(8, 8, 20);
        Assert.Throws<ArgumentException>(() => MaskVariantCodec.Encode([]));
        Assert.Throws<ArgumentException>(() => MaskVariantCodec.Encode([b, a]), "descending");
        Assert.Throws<ArgumentException>(() => MaskVariantCodec.Encode([a, a]), "duplicate threshold");
        Assert.Throws<ArgumentException>(() => MaskVariantCodec.Encode([a with { Threshold = 0 }]), "threshold zero");
        Assert.Throws<ArgumentException>(() => MaskVariantCodec.Encode([a, null]), "null");
        Assert.Throws<ArgumentNullException>(() => MaskVariantCodec.Encode(null));
        // An invalid chain (not a complete area-reduction chain) is not encoded either.
        Assert.Throws<InvalidDataException>(() => MaskVariantCodec.Encode([a with { Levels = a.Levels.RemoveAt(0) }]));
    }

    [Test]
    public void EveryProperPrefixAndEveryAppendedByteOfAValidPayloadIsRejected() {
        var bytes = MaskVariantCodec.Encode([Variant(8, 8, 50), Variant(8, 8, 60)]);
        for (int length = 0; length < bytes.Length; ++length) AssertForged(bytes[..length], $"prefix {length}");
        AssertForged([.. bytes, 0], "trailing byte");
        Assert.DoesNotThrow(() => MaskVariantCodec.Decode(bytes));
    }

    [Test]
    public void ForgedHeadersCountsAndThresholdsAreRejected() {
        var good = MaskVariantCodec.Encode([Variant(8, 8, 50), Variant(8, 8, 60)]);
        byte[] With(int index, byte value) { var copy = (byte[])good.Clone(); copy[index] = value; return copy; }
        AssertForged(With(0, (byte)'X'), "magic");
        AssertForged(With(4, 0), "version 0"); AssertForged(With(4, 2), "future version"); AssertForged(With(4, 255), "version 255");
        AssertForged(With(5, 0), "no variants"); AssertForged(With(5, 17), "17 variants"); AssertForged(With(5, 255), "255 variants");
        AssertForged(With(5, 1), "count smaller than the payload: trailing bytes"); AssertForged(With(5, 3), "count larger than the payload: truncated");
        AssertForged(With(6, 0), "first threshold zero");
        // Second variant threshold equal / below the first.
        int offset = 6;
        int levels = good[offset + 1]; offset += 2; // skip the first variant: threshold, level count, then each level
        for (int level = 0; level < levels; ++level) offset += 2 + good[offset] * good[offset + 1] * 4;
        Assert.That(good[offset], Is.EqualTo(60), "located the second threshold");
        AssertForged(With(offset, 50), "equal thresholds"); AssertForged(With(offset, 40), "descending thresholds"); AssertForged(With(offset, 0), "zero threshold");
        Assert.DoesNotThrow(() => MaskVariantCodec.Decode(With(offset, 255)), "a higher threshold alone is still structurally valid");
    }

    [Test]
    public void ForgedLevelStructureIsRejected() {
        var good = MaskVariantCodec.Encode([Variant(8, 8, 50)]);
        // Layout: 6 header, threshold, levelCount, then level 0 (1x1): width, height, 4 bytes ...
        byte[] With(int index, byte value) { var copy = (byte[])good.Clone(); copy[index] = value; return copy; }
        Assert.That(good[7], Is.EqualTo(4), "8x8 source: 8,4,2,1 levels");
        AssertForged(With(7, 0), "no levels"); AssertForged(With(7, 7), "seven levels"); AssertForged(With(7, 3), "chain does not reach the source level order");
        AssertForged(With(8, 0), "zero width"); AssertForged(With(9, 0), "zero height");
        AssertForged(With(8, 2), "first level is not 1x1"); AssertForged(With(8, 33), "width 33"); AssertForged(With(8, 255), "width 255");
        AssertForged(With(8, 3), "non power of two width");
        // Duplicate 1x1 level.
        var duplicate = new byte[] { (byte)'A', (byte)'X', (byte)'M', (byte)'K', 1, 1, 50, 2, 1, 1, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0 };
        AssertForged(duplicate, "two 1x1 levels");
        // A level claiming 32x32 pixels that the payload does not hold, with only the header present: rejected before allocation.
        var truncated = new byte[] { (byte)'A', (byte)'X', (byte)'M', (byte)'K', 1, 1, 50, 6, 1, 1, 0, 0, 0, 0, 2, 2 };
        long before = GC.GetAllocatedBytesForCurrentThread();
        AssertForged(truncated, "chain claims more than present");
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(64 * 1024));
    }

    [Test]
    public void ACoverageThatDisagreesWithItsOwnFinerLevelsIsRejected() {
        var variant = MaskVariantBuilder.Build(4, 4, MaskVariantTests.Decode("textures/alpha-mask.jp2").Rgba, 128);
        var good = MaskVariantCodec.Encode([variant]);
        Assert.DoesNotThrow(() => MaskVariantCodec.Decode(good));
        // Level 0 (1x1) alpha is byte 11 (6 header + threshold + count + width + height + R, G, B). Forge it to full coverage.
        var forged = (byte[])good.Clone(); forged[6 + 2 + 2 + 3] = 255;
        Assert.That(good[6 + 2 + 2 + 3], Is.EqualTo(128));
        AssertForged(forged, "1x1 coverage 100% over finer levels averaging 50%");
        // The 2x2 level's four cells are 0, 255, 0, 255 (sum 510). The 1x1 mean may differ by byte rounding only.
        var slack = (byte[])good.Clone(); slack[6 + 2 + 2 + 3] = 127;
        Assert.DoesNotThrow(() => MaskVariantCodec.Decode(slack));
        foreach (byte far in new byte[] { 0, 64, 126, 129, 130 }) {
            var tooFar = (byte[])good.Clone(); tooFar[6 + 2 + 2 + 3] = far;
            AssertForged(tooFar, "coverage " + far);
        }
    }

    [Test]
    public void AllZeroAndAllOpaquePayloadsAreValidCoverages() {
        var rgba = new byte[16 * 16 * 4];
        var none = MaskVariantBuilder.Build(16, 16, rgba, 1);
        Assert.That(MaskVariantCodec.Decode(MaskVariantCodec.Encode([none]))[0].Coverage, Is.Zero);
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        var all = MaskVariantBuilder.Build(16, 16, rgba, 255);
        Assert.That(MaskVariantCodec.Decode(MaskVariantCodec.Encode([all]))[0].Coverage, Is.EqualTo(1));
    }

    [Test]
    public void SeededByteFlipsOfAValidPayloadNeverThrowAnythingButInvalidData() {
        var good = MaskVariantCodec.Encode([Variant(16, 8, 30, 7), Variant(16, 8, 90, 8)]);
        var random = new Random(99);
        int accepted = 0, rejected = 0;
        for (int round = 0; round < 2000; ++round) {
            var bytes = (byte[])good.Clone();
            for (int edits = random.Next(1, 4); edits > 0; --edits) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            try { MaskVariantCodec.Decode(bytes); ++accepted; }
            catch (InvalidDataException) { ++rejected; }
        }
        Assert.That(rejected, Is.GreaterThan(0)); Assert.That(accepted, Is.GreaterThan(0), "pixel-only edits that keep the coverage consistent are structurally valid");
    }

    [Test]
    public void RgbUnderAlphaZeroIsForgeryAndDoesNotOccurInRealBuilds() {
        var rgba = new byte[4 * 4]; // 2x2, all alpha 0
        var empty = MaskVariantBuilder.Build(2, 2, rgba, 1);
        var good = MaskVariantCodec.Encode([empty]);
        Assert.DoesNotThrow(() => MaskVariantCodec.Decode(good));
        // Layout: 6 header, threshold, level count, level 0 (w, h, RGBA).
        for (int channel = 0; channel < 3; ++channel) {
            var forged = (byte[])good.Clone(); forged[6 + 2 + 2 + channel] = 7;
            AssertForged(forged, "RGB channel " + channel + " under alpha 0");
        }
        // A real build with passing and failing texels never produces it, whatever the threshold.
        var random = new Random(5); var noise = new byte[40 * 24 * 4]; random.NextBytes(noise);
        foreach (byte threshold in new byte[] { 1, 100, 200, 255 })
            Assert.DoesNotThrow(() => MaskVariantCodec.Decode(MaskVariantCodec.Encode([MaskVariantBuilder.Build(40, 24, noise, threshold)])));
    }

    [Test]
    public void VariantsOfOneGroupMustShareOneLevelChain() {
        var small = Variant(8, 8, 50); var wide = Variant(16, 8, 60);
        Assert.Throws<ArgumentException>(() => MaskVariantCodec.Encode([small, wide]), "encode");
        // Decode: splice the single-variant sections of two valid payloads into one count-2 group.
        byte[] Section(MaskVariant v) => MaskVariantCodec.Encode([v])[6..];
        byte[] Group(params byte[][] sections) => [.. "AXMK"u8.ToArray(), MaskVariantCodec.Version, (byte)sections.Length, .. sections.SelectMany(x => x)];
        Assert.DoesNotThrow(() => MaskVariantCodec.Decode(Group(Section(Variant(8, 8, 50)), Section(Variant(8, 8, 60)))), "same chain");
        AssertForged(Group(Section(small), Section(wide)), "different level dimensions");
        AssertForged(Group(Section(Variant(8, 8, 50)), Section(Variant(8, 16, 60))), "different shape, same level count");
    }

    [Test]
    public void AParentCannotDifferFromItsAllZeroOrAllOpaqueChildren() {
        // 2x2 sources give levels 1x1 and 2x2; layout: 6 header, threshold, count, 1x1 level (w, h, RGBA), 2x2 level.
        int parentAlpha = 6 + 2 + 2 + 3;
        var none = MaskVariantCodec.Encode([MaskVariantBuilder.Build(2, 2, new byte[16], 1)]);
        var allOpaque = new byte[16]; for (int i = 3; i < 16; i += 4) allOpaque[i] = 255;
        var full = MaskVariantCodec.Encode([MaskVariantBuilder.Build(2, 2, allOpaque, 255)]);
        Assert.That(none[parentAlpha], Is.Zero); Assert.That(full[parentAlpha], Is.EqualTo(255));
        var oneOverZero = (byte[])none.Clone(); oneOverZero[parentAlpha] = 1;
        AssertForged(oneOverZero, "coverage 1/255 over four cells of coverage 0 (previously inside the rounding slack)");
        var oneUnderFull = (byte[])full.Clone(); oneUnderFull[parentAlpha] = 254;
        AssertForged(oneUnderFull, "coverage 254 over four fully covered cells");
        // Rounding slack between unequal children is still allowed: cells (0, 255, 0, 255) average 127.5 and either byte is a real rounding.
        var half = MaskVariantCodec.Encode([MaskVariantBuilder.Build(4, 4, MaskVariantTests.Decode("textures/alpha-mask.jp2").Rgba, 128)]);
        foreach (byte ok in new byte[] { 127, 128 }) { var copy = (byte[])half.Clone(); copy[parentAlpha] = ok; Assert.DoesNotThrow(() => MaskVariantCodec.Decode(copy)); }
    }
}
