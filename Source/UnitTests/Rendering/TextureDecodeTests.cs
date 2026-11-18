using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.Json;
using Anaximander;
using InWorldz.Data.Assets.Stratus;
using NUnit.Framework;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class TextureDecodeTests {
    internal static StratusAsset Asset(string name) => new() {
        Id = Guid.NewGuid(), Type = 0,
        Data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "brief01-fixtures", name))
    };

    [TestCase("textures/alpha-zero-rgb.jp2", 255, 0, 0)]
    [TestCase("sculpts/plane-alpha-zero-16.jp2", 255, 0, 77)]
    public void OwnedFullDecodePreservesInvisibleCoordinateRgb(string name, int r, int g, int b) {
        var decoded = BoundedTextureDecoder.Decode(Asset(name));
        Assert.That((decoded.Width, decoded.Height), Is.EqualTo((16, 16)));
        int offset = 15 * 4;
        Assert.That(decoded.Rgba.AsSpan(offset, 4).ToArray(), Is.EqualTo(new byte[] { (byte)r, (byte)g, (byte)b, 0 }));
        // The decoded bytes are caller owned, independently of pooled codec buffers.
        byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(1024);
        try {
            Array.Fill(rented, (byte)99);
            Assert.That(decoded.Rgba.AsSpan(offset, 4).ToArray(), Is.EqualTo(new byte[] { (byte)r, (byte)g, (byte)b, 0 }));
        } finally { System.Buffers.ArrayPool<byte>.Shared.Return(rented); }
    }

    [Test]
    public void FullDecodeMatchesAnalyticalCorpusProbePixels() {
        using var expected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "brief01-fixtures", "expected.json")));
        int probes = 0;
        foreach (var pair in expected.RootElement.EnumerateObject()) {
            if (!pair.Name.EndsWith(".jp2", StringComparison.Ordinal) || !pair.Value.TryGetProperty("pixels", out var pixels)) continue;
            var decoded = BoundedTextureDecoder.Decode(Asset(pair.Name));
            foreach (var pixel in pixels.EnumerateObject()) {
                var xy = pixel.Name.Split(',').Select(int.Parse).ToArray();
                Assert.That(decoded.Rgba.AsSpan((xy[1]*decoded.Width+xy[0])*4,4).ToArray(),
                    Is.EqualTo(pixel.Value.EnumerateArray().Select(v => v.GetByte()).ToArray()), pair.Name+" "+pixel.Name);
                ++probes;
            }
        }
        Assert.That(probes, Is.GreaterThanOrEqualTo(30));
    }

    [TestCase("AAAADGpQICANCocKAAAAFGZ0eXBqcDIgAAAAAGpwMiAAAAAtanAyaAAAABZpaGRyAAAAAgAAAAIAAQcHAAAAAAAPY29scgEAAAAAABEAAACVanAyY/9P/1EAKQAAAAAAAgAAAAIAAAAAAAAAAAAAAAIAAAACAAAAAAAAAAAAAQcBAf9SAAwAAAABAAEEBAAB/1wAB0BASEhQ/2QAJQABQ3JlYXRlZCBieSBPcGVuSlBFRyB2ZXJzaW9uIDIuNS40/5AACgAAAAAAIAAB/5PD5wIHx9oFPwAoPqAQAn8C1wD/2Q==", new byte[] { 0, 64, 128, 255 }, new byte[] { 255, 255, 255, 255 })]
    [TestCase("AAAADGpQICANCocKAAAAFGZ0eXBqcDIgAAAAAGpwMiAAAABDanAyaAAAABZpaGRyAAAAAgAAAAIAAgcHAAAAAAAPY29scgEAAAAAABEAAAAWY2RlZgACAAAAAAABAAEAAQAAAAAAq2pwMmP/T/9RACwAAAAAAAIAAAACAAAAAAAAAAAAAAACAAAAAgAAAAAAAAAAAAIHAQEHAQH/UgAMAAAAAQABBAQAAf9cAAdAQEhIUP9kACUAAUNyZWF0ZWQgYnkgT3BlbkpQRUcgdmVyc2lvbiAyLjUuNP+QAAoAAAAAADMAAf+TwfICCD/AIQfH2gU/ACh9oEADHwQLBDfH2gU/ACgHwggCvwMHA//Z", new byte[] { 11, 64, 128, 255 }, new byte[] { 0, 80, 170, 255 })]
    public void EnumeratedGrayAndUnassociatedGrayAlphaExpandWithoutPremultiplication(string encoded, byte[] luminance, byte[] alpha) {
        // CC0 synthetic 2x2 L/LA, reversible OpenJPEG2.5.4 via Pillow. Enumgray17,
        // optional cdef unassociated alpha. Kept inline to isolate the component layout contract.
        var asset = new StratusAsset { Id = Guid.NewGuid(), Type = 0, Data = Convert.FromBase64String(encoded) };
        var decoded = BoundedTextureDecoder.Decode(asset);
        for (int i = 0; i < 4; ++i)
            Assert.That(decoded.Rgba.AsSpan(i*4,4).ToArray(), Is.EqualTo(new[] { luminance[i], luminance[i], luminance[i], alpha[i] }));
    }

    [Test]
    public void RawCodestreamUsesSameOwnedChannelsAsValidatedJp2Wrapper() {
        var asset = Asset("sculpts/plane-alpha-zero-16.jp2");
        var wrapped = BoundedTextureDecoder.Decode(asset);
        int start = asset.Data.AsSpan().IndexOf(new byte[] { 255, 79, 255, 81 });
        asset.Data = asset.Data[start..];
        Assert.That(BoundedTextureDecoder.Decode(asset).Rgba, Is.EqualTo(wrapped.Rgba));
    }

    [TestCase("icc")]
    [TestCase("premultiplied")]
    [TestCase("subsample")]
    [TestCase("tiles")]
    [TestCase("depth")]
    public void UnprovenMetadataAndAllocationLayoutsAreRejected(string mutation) {
        var asset = Asset("textures/asymmetric-repeat.jp2");
        int siz = asset.Data.AsSpan().IndexOf(new byte[] { 255, 79, 255, 81 }) + 2;
        if (mutation == "icc") {
            int colr = asset.Data.AsSpan().IndexOf("colr"u8); asset.Data[colr + 4] = 2;
        }
        else if (mutation == "premultiplied") {
            int cdef = asset.Data.AsSpan().IndexOf("cdef"u8); asset.Data[cdef + 4 + 2 + 3*6 + 3] = 2;
        }
        else if (mutation == "subsample") asset.Data[siz + 41] = 2;
        else if (mutation == "depth") asset.Data[siz + 40] = 127;
        else {
            BinaryPrimitives.WriteUInt32BigEndian(asset.Data.AsSpan(siz + 22), 1);
            BinaryPrimitives.WriteUInt32BigEndian(asset.Data.AsSpan(siz + 26), 1);
            // 16x16x4 is permitted; force4096x4096 both wrapper andcodestream.
            BinaryPrimitives.WriteUInt32BigEndian(asset.Data.AsSpan(siz + 6), 4096);
            BinaryPrimitives.WriteUInt32BigEndian(asset.Data.AsSpan(siz + 10), 1024);
        }
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(asset));
    }

    [Test]
    public void BoxAndDimensionAbuseFailBeforeCodecAllocation() {
        var asset = Asset("textures/asymmetric-repeat.jp2");
        BinaryPrimitives.WriteUInt32BigEndian(asset.Data.AsSpan(32), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(asset));
        asset = Asset("textures/asymmetric-repeat.jp2");
        int siz = asset.Data.AsSpan().IndexOf(new byte[] { 255, 79, 255, 81 }) + 2;
        BinaryPrimitives.WriteUInt32BigEndian(asset.Data.AsSpan(siz + 6), 100_000);
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(asset));
        asset.Data = new byte[BoundedTextureDecoder.MaximumCompressedBytes + 1];
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(asset));
    }

    [Test]
    public void DecodeChecksCancellationBeforeAnyWork() {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => BoundedTextureDecoder.Decode(Asset("textures/fence-cutout.jp2"), cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => BoundedTextureDecoder.Decode(Fixtures.Asset(name: "texture.jpg", type: 19), cancellation.Token));
        Assert.That(BoundedTextureDecoder.Decode(Fixtures.Asset(name: "texture.jpg", type: 19)).Width, Is.EqualTo(8));
    }

    [Test]
    public void ManagedDecoderHasNoNativeCodecDependency() {
        var assembly = typeof(Texture).Assembly;
        Assert.That(assembly.GetType("Anaximander.OpenJpegDecoder"), Is.Null);
        Assert.That(assembly.GetType("Anaximander.NativeJpeg2000UnavailableException"), Is.Null);
        Assert.That(BoundedTextureDecoder.Decode(Asset("textures/solid-gray84.jp2")).Rgba.Length, Is.EqualTo(16 * 16 * 4));
    }
}
