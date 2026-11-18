using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Anaximander;
using InWorldz.Data.Assets.Stratus;
using NUnit.Framework;
using static UnitTests.Rendering.Jpeg2000Streams;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0028: the preflight estimate is recalibrated to CoreJ2K's allocation pattern (the per-precinct
/// scaffold rebuilt for every tile, and a CBlkInfo with per-layer arrays for every block of a
/// precinct allocated before the inclusion test) and must reject the review 03a F1 bombs before
/// CoreJ2K allocates anything. These tests measure CoreJ2K itself on streams small enough to decode
/// in a unit test, check the estimate bounds every measurement, and check the same shapes at the
/// application bounds are rejected without decoding or allocating them.
/// </summary>
[TestFixture, Category("Rendering"), NonParallelizable]
public class CoreJ2kAllocationTests {
    private static StratusAsset Asset(byte[] bytes) => new() { Id = Guid.NewGuid(), Type = 0, Data = bytes };
    private static byte[] Uniform(int level, int levels) => Enumerable.Repeat((byte)level, levels + 1).ToArray();

    private static byte[] Visit(Spec spec) => Build(spec, _ => Visiting(PacketCount(spec, spec.TileW, spec.TileH) + 8));
    private static byte[] Empty(Spec spec) => Build(spec, _ => Array.Empty<byte>());

    private static (long, long) Scaffold(Jpeg2000Preflight.Estimate estimate) => (estimate.MetadataBytes, estimate.WorkBytes);

    private static long Allocated(Action action) {
        action(); // warm: JIT, pooled arrays and static tables are not the model's concern
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static readonly Jpeg2000Preflight.Budget Unlimited =
        new(long.MaxValue / 4, 65535, 32, 100000, long.MaxValue / 4, long.MaxValue / 4);

    // Streams chosen to stress each term of the model: tiny precincts, tiny code-blocks with many
    // layers, tile grids with and without reuse, odd image and tile origins, few components.
    private static TestCaseData[] Shapes() => new[] {
        new TestCaseData(new Spec(256, 256)).SetName("defaults"),
        new TestCaseData(new Spec(256, 256, Precincts: Uniform(0x44, 5))).SetName("16x16 precincts"),
        new TestCaseData(new Spec(80, 80, Levels: 0, Precincts: new byte[] { 0 })).SetName("one-sample precincts"),
        new TestCaseData(new Spec(64, 64, Levels: 2, Precincts: Uniform(0x11, 2))).SetName("two-sample precincts"),
        new TestCaseData(new Spec(256, 256, BlockWidthExponent: 2, BlockHeightExponent: 2, Layers: 32)).SetName("4x4 blocks, 32 layers"),
        new TestCaseData(new Spec(512, 256, BlockWidthExponent: 8, BlockHeightExponent: 2, Layers: 8)).SetName("256x4 blocks"),
        new TestCaseData(new Spec(512, 512, Levels: 8, BlockWidthExponent: 3, BlockHeightExponent: 3, Layers: 4)).SetName("8x8 blocks, 8 levels"),
        new TestCaseData(new Spec(640, 480, Components: 1, Precincts: Uniform(0x73, 5))).SetName("gray, 8x128 precincts"),
        new TestCaseData(new Spec(300, 200, Components: 3, Layers: 32)).SetName("rgb, 32 layers"),
        new TestCaseData(new Spec(1024, 512, TileWidth: 128, TileHeight: 128, Layers: 4)).SetName("128 tiles"),
        new TestCaseData(new Spec(700, 500, TileWidth: 300, TileHeight: 200, Layers: 4, OriginX: 37, OriginY: 101,
            TileOriginX: 10, TileOriginY: 50, BlockWidthExponent: 3, BlockHeightExponent: 4, Precincts: Uniform(0x45, 5)))
            .SetName("odd origins and tiles"),
        new TestCaseData(new Spec(513, 257, Levels: 3, Layers: 2, OriginX: 1, OriginY: 1,
            BlockWidthExponent: 2, BlockHeightExponent: 3)).SetName("origin one"),
    };

    // Measured against CoreJ2K itself (bypassing the application budget so every shape can be measured).
    // Two payloads: 0x80 bytes (every packet header non-empty, a CBlkInfo per block) and zero bytes
    // (every packet empty, fresh per-subband lists per packet): the estimate bounds both.
    private static long Measure(Spec spec, byte[] bytes) => Allocated(() =>
        CoreJ2kDecoder.Decode(bytes, spec.Width, spec.Height, spec.Components, default));

    private static byte[] Zeros(Spec spec) => Build(spec, _ => new byte[PacketCount(spec, spec.TileW, spec.TileH) + 8]);

    [TestCaseSource(nameof(Shapes))]
    public void EstimateBoundsWhatCoreJ2kAllocatesWhenEveryPacketIsVisited(Spec spec) {
        byte[] visit = Visit(spec), zeros = Zeros(spec), empty = Empty(spec);
        var estimate = Jpeg2000Preflight.Validate(visit, limits: Unlimited);
        foreach (var (label, bytes) in new[] { ("visited", visit), ("empty packets", zeros) }) {
            long measured = Measure(spec, bytes);
            Assert.That(measured, Is.LessThanOrEqualTo(estimate.WorkBytes + estimate.SampleBytes),
                $"{label}: measured {measured} vs work {estimate.WorkBytes} + samples {estimate.SampleBytes}");
            Assert.DoesNotThrow(() => BoundedTextureDecoder.Decode(Asset(bytes)), label);
        }
        Assert.That(Scaffold(Jpeg2000Preflight.Validate(empty, limits: Unlimited)), Is.EqualTo(Scaffold(estimate)),
            "absent tiles are charged with the main-header coding, exactly as present ones");
        Assert.That(Scaffold(Jpeg2000Preflight.Validate(zeros, limits: Unlimited)), Is.EqualTo(Scaffold(estimate)));
    }

    // Review 04a F2: layers over one-block precincts. The per-packet term makes WorkBytes a real upper
    // bound (the reviewer measured 1.16-1.25x over for these; empty packets cost 3x). These streams are
    // above the application budget, so the default preflight refuses them, and they are measured directly.
    [TestCase(120, 120, 32)]
    [TestCase(150, 150, 32)]
    [TestCase(96, 96, 8)]
    public void LayersOverOneSamplePrecinctsAreBoundedByTheEstimate(int width, int height, int layers) {
        var spec = new Spec(width, height, Components: 1, Levels: 0, Precincts: new byte[] { 0 }, Layers: layers);
        foreach (byte[] bytes in new[] { Visit(spec), Zeros(spec) }) {
            var estimate = Jpeg2000Preflight.Validate(bytes, limits: Unlimited);
            long measured = Measure(spec, bytes);
            Assert.That(measured, Is.LessThanOrEqualTo(estimate.WorkBytes + estimate.SampleBytes),
                $"measured {measured} vs {estimate.WorkBytes + estimate.SampleBytes}");
            if (width * height * layers > 120 * 120 * 31) Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(bytes), "over the default budget");
        }
    }

    [TestCase(2, 4, 8)]
    [TestCase(3, 3, 32)]
    public void EmptyPacketsOverManyPrecinctsAndLayersAreBounded(int levels, int precinctExponent, int layers) {
        var spec = new Spec(128, 128, Components: 2, Levels: levels, Layers: layers,
            Precincts: Uniform((precinctExponent | precinctExponent << 4), levels));
        byte[] bytes = Zeros(spec);
        var estimate = Jpeg2000Preflight.Validate(bytes, limits: Unlimited);
        Assert.That(Measure(spec, bytes), Is.LessThanOrEqualTo(estimate.WorkBytes + estimate.SampleBytes));
    }

    // Review 04a F3: the decoder keeps scratch sized by the largest code-block width x height in any
    // component or tile header; it appears only when the shapes differ and does not grow with the image.
    [TestCase(2, 13)]
    [TestCase(64, 64)]
    public void MixedCodeBlockShapesFromCocAndTileHeadersStayInsideTheEstimate(int width, int height) {
        var spec = new Spec(width, height, Components: 4, Levels: 1, BlockWidthExponent: 8, BlockHeightExponent: 2);
        byte[] packets = Visiting(PacketCount(spec, width, height) + 8);
        byte[] tall = Coc(3, spec with { BlockWidthExponent = 2, BlockHeightExponent = 10 });
        byte[] wide = Coc(2, spec with { BlockWidthExponent = 10, BlockHeightExponent = 2 });
        var uniform = Jpeg2000Preflight.Validate(Build(spec, _ => packets), limits: Unlimited);
        var cocs = MainHeaderWith(spec, wide, tall).Concat(TilePart(0, packets)).Concat(new byte[] { 255, 217 }).ToArray();
        // A tile header COD with another shape, over a uniform main header, is the same case.
        var tileCod = Cod(spec with { BlockWidthExponent = 4, BlockHeightExponent = 6 });
        var tiled = MainHeader(spec).Concat(TilePart(0, packets, tileCod)).Concat(new byte[] { 255, 217 }).ToArray();
        foreach (byte[] bytes in new[] { cocs, tiled }) {
            var estimate = Jpeg2000Preflight.Validate(bytes, limits: Unlimited);
            Assert.That(estimate.SampleBytes - uniform.SampleBytes, Is.GreaterThanOrEqualTo(Jpeg2000Preflight.Cost.MixedBlockScratch),
                "mixed block shapes are charged the decoder's fixed scratch");
            long measured = Allocated(() => CoreJ2kDecoder.Decode(bytes, width, height, 4, default));
            Assert.That(measured, Is.LessThanOrEqualTo(estimate.WorkBytes + estimate.SampleBytes), $"measured {measured}");
        }
        Assert.That(Jpeg2000Preflight.Validate(Build(spec, _ => packets), limits: Unlimited).SampleBytes, Is.EqualTo(uniform.SampleBytes));
    }

    [TestCase(256, 256, 1, 1)]
    [TestCase(1024, 1024, 4, 2)]
    public void EstimateIsNotLooseForSingleTileStreams(int width, int height, int exponent, int layers) {
        var spec = new Spec(width, height, BlockWidthExponent: exponent + 1, BlockHeightExponent: exponent + 1, Layers: layers);
        var baseline = new Spec(width, height);
        byte[] visit = Visit(spec);
        var estimate = Jpeg2000Preflight.Validate(visit, limits: Unlimited);
        long scaffold = Allocated(() => BoundedTextureDecoder.Decode(Asset(visit)))
            - Allocated(() => BoundedTextureDecoder.Decode(Asset(Empty(baseline))));
        Assert.That(estimate.WorkBytes, Is.LessThan(3 * Math.Max(scaffold, 1024 * 1024)),
            $"estimate {estimate.WorkBytes} vs measured scaffold {scaffold}");
    }

    // ---- review 03a F1: valid headers declaring huge counts ----

    private static void AssertRejectedBeforeCoreJ2kAllocates(byte[] bytes, string reason) {
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(bytes)));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.That(error.Message, Does.Contain(reason));
        Assert.That(allocated, Is.LessThan(2 * 1024 * 1024), "the preflight must not allocate the bomb");
        Assert.Throws<TextureDecodeException>(() => Texture.FromAsset(Asset(bytes)));
    }

    [Test]
    public void PrecinctBombsAreRejectedBeforeCoreJ2kAllocates() {
        // 4096x1024, one-sample precincts: roughly four million precincts per component from a ~100 byte stream.
        AssertRejectedBeforeCoreJ2kAllocates(Empty(new Spec(4096, 1024, Levels: 0, Precincts: new byte[] { 0 })), "Excessive");
        AssertRejectedBeforeCoreJ2kAllocates(Visit(new Spec(1024, 1024, Levels: 5, Precincts: Uniform(0x11, 5))), "Excessive");
        AssertRejectedBeforeCoreJ2kAllocates(Empty(new Spec(4096, 1024, Levels: 3, Precincts: Uniform(0x22, 3))), "Excessive");
        // Tiny precincts in a tile header, over main-header defaults that are harmless.
        var spec = new Spec(2048, 2048, TileWidth: 1024, TileHeight: 1024);
        var tileCod = Cod(spec with { Levels = 0, Precincts = new byte[] { 0 } });
        byte[] stream = MainHeader(spec).Concat(TilePart(0, Array.Empty<byte>(), tileCod)).Concat(new byte[] { 255, 217 }).ToArray();
        AssertRejectedBeforeCoreJ2kAllocates(stream, "Excessive");
    }

    [Test]
    public void LayersByBlocksBombsAreRejectedBeforeCoreJ2kAllocates() {
        // 4x4 code-blocks over 4096x1024x4 is a million blocks; 32 layers of CBlkInfo arrays per block.
        AssertRejectedBeforeCoreJ2kAllocates(Visit(new Spec(1024, 1024, BlockWidthExponent: 2, BlockHeightExponent: 2, Layers: 32)), "Excessive");
        AssertRejectedBeforeCoreJ2kAllocates(Empty(new Spec(4096, 1024, BlockWidthExponent: 2, BlockHeightExponent: 2, Layers: 32)), "Excessive");
        // More layers or decomposition levels than the application allows never reach the estimate.
        AssertRejectedBeforeCoreJ2kAllocates(Empty(new Spec(512, 512, Layers: 65535)), "layers");
        AssertRejectedBeforeCoreJ2kAllocates(Empty(new Spec(512, 512, Levels: 32)), "coding parameters");
    }

    [Test]
    public void EveryTileOfTheGridIsCountedSoAMissingTileCannotLowerTheEstimate() {
        // 8x8 tiles each of 512x512 with defaults that are harmless, but tile-header precinct overrides that are not
        // present in only the first tile; the other 63 tiles use main coding (harmless): bounded as the sum of all 64.
        var spec = new Spec(4096, 4096 / 4, TileWidth: 512, TileHeight: 256, Levels: 5);
        byte[] none = Build(spec, _ => null);
        byte[] all = Visit(spec);
        var absent = Scaffold(Jpeg2000Preflight.Validate(none));
        Assert.That(absent, Is.EqualTo(Scaffold(Jpeg2000Preflight.Validate(all))));
        // Heavy main-header coding with every tile absent is still over budget.
        var heavy = new Spec(2048, 1024, TileWidth: 256, TileHeight: 256, Levels: 5, Precincts: Uniform(0x22, 5));
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(Build(heavy, _ => null)));
        // The same grid as one tile-part per tile costs exactly the same, and so does a single-tile-part stream.
        Assert.That(Scaffold(Jpeg2000Preflight.Validate(Build(spec, t => t == 0 ? Array.Empty<byte>() : null))), Is.EqualTo(absent));
    }

    [Test]
    public void SmallInjectedBudgetsRejectBeforeDecodeWhatCoreJ2kReallyAllocates() {
        // Scaled-down bombs, small enough to decode here: prove CoreJ2K allocates far more than the
        // stream is long, then show a small budget rejects each before any decode and without allocating it.
        var precincts = new Spec(64, 64, Levels: 0, Precincts: new byte[] { 0 });
        var blocks = new Spec(256, 256, BlockWidthExponent: 2, BlockHeightExponent: 2, Layers: 32);
        foreach (var spec in new[] { precincts, blocks }) {
            byte[] bytes = Visit(spec);
            long measured = Allocated(() => BoundedTextureDecoder.Decode(Asset(bytes)));
            Assert.That(measured, Is.GreaterThan(20L * bytes.Length), "a short stream drives a large CoreJ2K allocation");
            Assert.That(measured, Is.GreaterThan(8 * 1024 * 1024));
            var small = new Jpeg2000Preflight.Budget(2 * 1024 * 1024);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(bytes, limits: small));
            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(256 * 1024));
        }
    }

    // ---- what the recalibrated preflight no longer requires ----

    [Test]
    public void IncompleteStreamsPassThePreflightThatTheOldCompletenessRulesRefused() {
        var spec = new Spec(64, 64, TileWidth: 32, TileHeight: 32);
        byte[] packets = Visiting(PacketCount(spec, 32, 32) + 8);
        byte[] full = Build(spec, _ => packets);
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(full));
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(Build(spec, _ => packets, eoc: false)), "no EOC");
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(Build(spec, t => t < 2 ? packets : null)), "missing tiles");
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(MainHeader(spec)), "main header only");
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(full[..^(packets.Length / 2)]), "cut inside the last tile-part");
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(full[..(MainHeader(spec).Length + 5)]), "cut inside the first SOT");
        // A tile-part whose Psot runs past the payload, and a Psot of zero (through the codestream end).
        byte[] beyond = (byte[])full.Clone();
        int sot = MainHeader(spec).Length;
        BinaryPrimitives.WriteUInt32BigEndian(beyond.AsSpan(sot + 6), 1_000_000);
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(beyond), "Psot beyond payload");
        BinaryPrimitives.WriteUInt32BigEndian(beyond.AsSpan(sot + 6), 0);
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(beyond), "Psot zero");
        // Cut inside a tile-part header marker (an oversized-looking COD that the cut hides).
        var tileCod = Cod(spec);
        byte[] cutHeader = MainHeader(spec).Concat(TilePart(0, packets, tileCod)).ToArray()[..(MainHeader(spec).Length + 12 + 6)];
        Assert.DoesNotThrow(() => Jpeg2000Preflight.Validate(cutHeader), "cut inside the tile-part header");
    }

    [Test]
    public void MalformedOrUnsupportedHeadersThatArePresentAreStillRefused() {
        var spec = new Spec(64, 64, TileWidth: 32, TileHeight: 32);
        byte[] packets = Visiting(8);
        byte[] header = MainHeader(spec);
        // Duplicate tile, out-of-range tile index, split tile-parts and unknown top-level markers.
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(header.Concat(TilePart(1, packets)).Concat(TilePart(1, packets)).ToArray()));
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(header.Concat(TilePart(4, packets)).ToArray()));
        byte[] split = header.Concat(TilePart(0, packets)).ToArray();
        split[header.Length + 11] = 2;
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(split));
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(header.Concat(new byte[] { 255, 80, 0, 4, 0, 0 }).ToArray()));
        // Unsupported header markers: PLT, TLM, PPM, PPT, POC, RGN.
        foreach (byte marker in new byte[] { 0x58, 0x55, 0x60, 0x61, 0x5f, 0x5e }) {
            byte[] extra = { 255, marker, 0, 4, 0, 0 };
            var mainWithMarker = header[..^0].Concat(extra).ToArray();
            Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(mainWithMarker), $"main marker {marker:x2}");
            Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(header.Concat(TilePart(0, packets, extra)).ToArray()), $"tile marker {marker:x2}");
        }
        // A marker length that runs outside a complete tile-part header is malformed, not truncated.
        byte[] overrun = { 255, 100, 0, 200, 1, 2 };
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(header.Concat(TilePart(0, packets, overrun)).Concat(TilePart(1, packets)).ToArray()));
        // The main header must be complete.
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(header[..^3]));
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(header[..60]));
    }

    // ---- full-bound decode (timing and memory are reported by the review harness; this keeps a
    // generous regression bound and checks the estimate against the measurement at the 4096x1024 bound) ----

    [Test]
    public void FullBoundDecodeStaysInsideItsEstimateAndAGenerousTimeBound() {
        var spec = new Spec(4096, 1024, Layers: 8);
        byte[] bytes = Visit(spec);
        var estimate = Jpeg2000Preflight.Validate(bytes);
        Assert.That(estimate.Total, Is.LessThanOrEqualTo(Jpeg2000Preflight.MaximumDecodeBytes));
        var clock = Stopwatch.StartNew();
        long measured = Allocated(() => Assert.That(BoundedTextureDecoder.Decode(Asset(bytes)).Rgba, Has.Length.EqualTo(4096 * 1024 * 4)));
        TestContext.Out.WriteLine($"4096x1024 RGBA 8 layers (synthetic packets): {clock.Elapsed.TotalMilliseconds / 2:F0} ms per decode, " +
            $"{measured / 1e6:F1} MB allocated per decode, estimate {estimate.Total / 1e6:F1} MB");
        Assert.That(measured, Is.LessThanOrEqualTo(estimate.WorkBytes + estimate.SampleBytes));
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)));
    }
}
