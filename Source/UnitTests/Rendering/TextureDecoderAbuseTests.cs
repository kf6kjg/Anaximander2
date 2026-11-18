using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using InWorldz.Data.Assets.Stratus;
using NUnit.Framework;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class TextureDecoderAbuseTests {
    // CC0 synthetic16x16 RGBA gradient, four8x8 tiles and three quality layers.
    // Pillow12.0/OpenJPEG2.5.4, reversible, rates12/4/1, three resolutions.
    internal const string Multitile = "/0//UQAyAAAAAAAQAAAAEAAAAAAAAAAAAAAACAAAAAgAAAAAAAAAAAAEBwEBBwEBBwEBBwEB/1IADAAAAAMAAgQEAAH/XAAKQEBISFBISFD/ZAAlAAFDcmVhdGVkIGJ5IE9wZW5KUEVHIHZlcnNpb24gMi41LjT/kAAKAAAAAACUAAH/k9wQCUPcEAaT3gwHg1nYYAjwe4CAgM4ICUCAgICA8CD38CDrgICAgICAgICAx9IMFyu8/UAgqf1AIAX9YGCkVY/9wGBPSj/D6gMADQHvofUBgAs9ecHzhIPnBg0B/38LPYf9oGCzOufB84QAIhoQV6D5wgADf+ZPwPkBwPkBgCIaDwN/5/QA/5AACgABAAAAggAB/5PIQAzfeCAGk+sFz4AwB8/3z6QYAcq/gICAgICAgICAgPAgXoDCIA0BoRALPYCAgICAgP2AgP9PxFPA/IBAl/QA/SBA776QIHnB84SD5wYNAf9/Cz2HgMHzhAAiGhBXoPnCAAN/5k/A+QHA+QGAIhoPA3/ngP+QAAoAAgAAAJUAAf+T3wBgCUP3yIALPIDYYAjwe4CAgM4ICUCAgICAgIDOCAfP/IBAT4CAgICAgIDH0gwXK7z9QCCp/YBgUccD/UBg916X/ICASj/D6gMADQHvofUBgAs9ecHzhIPnBg0B/38LPYf9oGCzOufB84QAIhoQV6D5wgADf+ZPwPkBwPkBgCIaDwN/5/QA/5AACgADAAAAhAAB/5PIQAzIgAs8z4AwD3ABz6QYAcq/gICAgICAgICA+BBRgIDCIA0BoRALPYCAgICAgP2AgP9PxFP84IDHA/zggKp/9AD9IEDvvpAgecHzhIPnBg0B/38LPYeAwfOEACIaEFeg+cIAA3/mT8D5AcD5AYAiGg8Df+eA/9k=";
    private static byte[] Raw() {
        byte[] bytes = TextureDecodeTests.Asset("textures/hidden-picture.jp2").Data;
        return bytes[bytes.AsSpan().IndexOf(new byte[] { 255, 79, 255, 81 })..];
    }
    private static StratusAsset Asset(byte[] bytes) => new() { Id = Guid.NewGuid(), Type = 0, Data = bytes };
    private static int Find(byte[] bytes, byte marker) => bytes.AsSpan().IndexOf(new byte[] { 255, marker });
    private static byte[] Insert(byte[] bytes, int offset, byte[] added) => bytes[..offset].Concat(added).Concat(bytes[offset..]).ToArray();

    [Test]
    public void ValidMultipleTilesAndQualityLayersDecodeEveryOriginalPixel() {
        var decoded = BoundedTextureDecoder.Decode(Asset(Convert.FromBase64String(Multitile)));
        Assert.That((decoded.Width, decoded.Height), Is.EqualTo((16, 16)));
        for (int y = 0; y < 16; ++y) for (int x = 0; x < 16; ++x)
            Assert.That(decoded.Rgba.AsSpan((y * 16 + x) * 4, 4).ToArray(),
                Is.EqualTo(new byte[] { (byte)(x * 17), (byte)(y * 17), (byte)((x + y) * 8), (byte)(x < 4 ? 0 : 255) }));
    }

    [TestCase("main")]
    [TestCase("tile")]
    [TestCase("component")]
    [TestCase("tile-component")]
    public void EffectivePrecinctOverridesAreBoundedBeforeCodec(string location) {
        byte[] bytes = Raw();
        // Zero decomposition, explicit1x1 precincts; payload remains tiny. No codec
        // allocation is attempted: the injectable2MiB estimate rejects metadata.
        byte[] cod = { 255, 82, 0, 13, 1, 0, 0, 1, 0, 0, 4, 4, 0, 1, 0 };
        if (location == "main") {
            int offset = Find(bytes, 82), length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 2)) + 2;
            bytes = bytes[..offset].Concat(cod).Concat(bytes[(offset + length)..]).ToArray();
        }
        else {
            bool component = location.Contains("component", StringComparison.Ordinal);
            byte[] marker = component ? new byte[] { 255, 83, 0, 10, 0, 1, 0, 4, 4, 0, 1, 0 } : cod;
            int offset = location.StartsWith("tile", StringComparison.Ordinal) ? Find(bytes, 144) + 12 : Find(bytes, 144);
            bytes = Insert(bytes, offset, marker);
            if (location.StartsWith("tile", StringComparison.Ordinal)) {
                int sot = Find(bytes, 144);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(sot + 6), (uint)(bytes.Length - sot - 2));
            }
        }
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(bytes,
            limits: new Jpeg2000Preflight.Budget(1024 * 1024, 32, 8, 4096)));
    }

    [TestCase("tile")]
    [TestCase("component")]
    [TestCase("tile-component")]
    public void BoundedEffectiveOverridesRetainValidFullDecode(string location) {
        byte[] bytes = Raw();
        bool component = location.Contains("component", StringComparison.Ordinal);
        byte[] marker;
        if (component) marker = new byte[] { 255, 83, 0, 9, 0, 0, 5, 4, 4, 0, 1 };
        else {
            int cod = Find(bytes, 82);
            marker = bytes.AsSpan(cod, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cod + 2)) + 2).ToArray();
        }
        int offset = location.StartsWith("tile", StringComparison.Ordinal) ? Find(bytes, 144) + 12 : Find(bytes, 144);
        bytes = Insert(bytes, offset, marker);
        if (location.StartsWith("tile", StringComparison.Ordinal)) {
            int sot = Find(bytes, 144);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(sot + 6), (uint)(bytes.Length - sot - 2));
        }
        Assert.That(BoundedTextureDecoder.Decode(Asset(bytes)).Rgba,
            Is.EqualTo(BoundedTextureDecoder.Decode(Asset(Raw())).Rgba));
    }

    [Test]
    public void LayerTimesBlockProductAndDeepDecompositionsAreBounded() {
        byte[] bytes = Raw();
        Jpeg2000Preflight.Validate(bytes, limits: new Jpeg2000Preflight.Budget(1024 * 1024, 32, 8, 4096));
        int cod = Find(bytes, 82);
        bytes[cod + 6] = 0; bytes[cod + 7] = 32;
        bytes[cod + 10] = 0; bytes[cod + 11] = 0; //4x4 blocks
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(bytes,
            limits: new Jpeg2000Preflight.Budget(1024 * 1024, 32, 8, 4096)));
        bytes = Raw(); bytes[Find(bytes, 82) + 9] = 32;
        Assert.Throws<InvalidDataException>(() => Jpeg2000Preflight.Validate(bytes));
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => Jpeg2000Preflight.Validate(Raw(), cancel.Token));
    }

    // A real multi-tile decode is long enough (tens of ms) for a token cancelled shortly after the
    // call starts to stop it at a tile or code-block boundary, since CoreJ2K's cancellable entry
    // point is used. A later decode of the same bytes is exact: no state leaks from a cancelled one.
    [Test]
    public void CancellationDuringCoreJ2kDecodeStopsAndTheDecoderRecovers() {
        var spec = new Jpeg2000Streams.Spec(2048, 1024, TileWidth: 128, TileHeight: 128, Layers: 4);
        byte[] bytes = Jpeg2000Streams.Build(spec, _ => Jpeg2000Streams.Visiting(Jpeg2000Streams.PacketCount(spec, 128, 128) + 8));
        for (int attempt = 0; attempt < 4; ++attempt) {
            using var cancellation = new CancellationTokenSource();
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(5));
            Assert.Throws<OperationCanceledException>(() => BoundedTextureDecoder.Decode(Asset(bytes), cancellation.Token));
        }
        var decoded = BoundedTextureDecoder.Decode(Asset(Convert.FromBase64String(Multitile)));
        Assert.That(decoded.Rgba.Length, Is.EqualTo(16 * 16 * 4));
        Assert.That(BoundedTextureDecoder.Decode(Asset(bytes)).Rgba.Length, Is.EqualTo(2048 * 1024 * 4));
    }

    private static byte[] Broken(string mutation) {
        byte[] bytes = mutation == "missing-tile" ? Convert.FromBase64String(Multitile) : Raw();
        int sot = Find(bytes, 144), sod = Find(bytes, 147) + 2;
        if (mutation == "packet-eof") {
            bytes = bytes[..^18].Concat(new byte[] { 255, 217 }).ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(sot + 6), (uint)(bytes.Length - sot - 2));
        }
        else if (mutation == "psot") BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(sot + 6), (uint)bytes.Length + 100);
        else if (mutation == "missing-tile") {
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(sot + 6));
            bytes = bytes[..(sot + length)].Concat(new byte[] { 255, 217 }).ToArray();
        }
        else Array.Fill(bytes, (byte)255, sod, 8); //invalid packet header, preserve all lengths
        return bytes;
    }

    // ADR 0028: bytes that decode, however damaged, are an ordinary success. They are persisted
    // raw once, their processed mips are committed under the same ownership rules as any other
    // texture, and later requests reuse the memoized result instead of reading and decoding again.
    [TestCase("packet-eof")]
    [TestCase("psot")]
    [TestCase("missing-tile")]
    public async Task DamagedStreamsThatDecodeGainRawAndProcessedSuccessLikeAnyOther(string mutation) {
        var damaged = Asset(Broken(mutation));
        Assert.That(BoundedTextureDecoder.Decode(damaged).Rgba.Length, Is.GreaterThan(0), mutation);
        var folder = Directory.CreateTempSubdirectory("anax-decode-damaged-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, _ => { });
            int reads = 0, writes = 0; Guid region = Guid.NewGuid();
            await using var cache = new TextureCache((_, _) => { ++reads; return Task.FromResult(damaged); },
                persist: _ => ++writes);
            using (var scope = cache.BeginRegion(store, region)) {
                var first = await cache.GetAsync(damaged.Id);
                Assert.That(first.Levels, Is.Not.Empty);
                Assert.That(await cache.GetAsync(damaged.Id), Is.SameAs(first));
                scope.Commit();
            }
            Assert.That((reads, writes), Is.EqualTo((1, 1)));
            Assert.That(cache.CachedCount, Is.EqualTo(1));
            Assert.That(store.Load(region, TextureCache.ProcessorVersion), Has.Count.EqualTo(1));
        }
        finally { folder.Delete(true); }
    }

    // What still gains no success: a stream the preflight refuses (over-bound or unsupported
    // metadata) or that CoreJ2K cannot make any pixels from is a decode failure, retried by the
    // next request and never remembered or persisted.
    [TestCase("bomb")]
    [TestCase("unsupported-depth")]
    [TestCase("no-pixels")]
    [TestCase("corrupt-packet-header")] // lengths intact, but CoreJ2K throws on the packet header: no pixels exist
    public async Task RefusedAndPixelessStreamsNeverGainRawOrProcessedSuccessAndAreRetried(string kind) {
        byte[] bad = Raw();
        if (kind == "bomb") bad = Jpeg2000Streams.Build(new Jpeg2000Streams.Spec(4096, 1024, Levels: 0, Precincts: new byte[] { 0 }), _ => Array.Empty<byte>());
        else if (kind == "unsupported-depth") bad[Find(bad, 81) + 2 + 40] = 15;
        else if (kind == "corrupt-packet-header") bad = Broken("packet-header");
        else bad = bad[..(Find(bad, 82) + 5)]; // main header cut inside COD: no pixels can exist
        var good = Asset(Raw()); var rejected = Asset(bad); rejected.Id = good.Id;
        var folder = Directory.CreateTempSubdirectory("anax-decode-rejection-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, _ => { });
            int reads = 0, writes = 0; Guid region = Guid.NewGuid();
            await using var cache = new TextureCache((_, _) => Task.FromResult(++reads <= 2 ? rejected : good),
                persist: _ => ++writes);
            using (var scope = cache.BeginRegion(store, region)) {
                for (int attempt = 0; attempt < 2; ++attempt) {
                    await Assert.ThrowsAsync<TextureDecodeException>(async () => await cache.GetAsync(good.Id));
                    Assert.That(cache.CachedCount, Is.Zero);
                    Assert.That(cache.PendingCount, Is.Zero);
                }
                scope.Commit();
            }
            Assert.That(writes, Is.Zero);
            Assert.That(store.Load(region, TextureCache.ProcessorVersion), Is.Empty);
            Assert.That((await cache.GetAsync(good.Id)).Levels, Is.Not.Empty);
            Assert.That(reads, Is.EqualTo(3)); Assert.That(writes, Is.EqualTo(1));
        }
        finally { folder.Delete(true); }
    }
}
