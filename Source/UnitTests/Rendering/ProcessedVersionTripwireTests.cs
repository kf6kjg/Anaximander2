using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Anaximander;
using Anaximander.Geometry;
using NUnit.Framework;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// Version tripwires. Stored values are keyed by asset and variant only, so a change to the sculpt mesher, mesh parser,
/// simplifier, mask builder, texture decoder or any codec would keep serving stale values from older files unless
/// <see cref="TextureCache.ProcessorVersion"/> is bumped. Each test encodes the stored form of every kind from fixed fixtures and pins
/// its SHA-256. A failure means the stored bytes changed: if that is intended, bump TextureCache.ProcessorVersion AND update the pinned
/// constants here in the same change; if not, the change broke determinism or the format.
/// </summary>
[TestFixture, Category("Rendering")]
public class ProcessedVersionTripwireTests {
    // Inputs: sculpts/plane-16.jp2 (type 3, invert, sides 4/8/16); meshes/high-ring-low-solid.llmesh detail tiers 0-3;
    // textures/alpha-mask.jp2 mask thresholds 64/128/255; textures/fence-cutout.jp2 color summary and terrain detail chain.
    // Sizes at pinning time: sculpt 9,803 bytes, mesh 1,966, mask 282, color 5,485 (processor version 4); terrain detail 21,871
    // (processor version 5, ADR 0065; re-pinned before it was first committed when the chains began to ignore alpha, so no stored
    // kind 5 value of the earlier bytes exists and the version stays 5).
    private const string SculptGroupSha256 = "dfc83b3aa9842a69aa11a631d0366160f05247172c6083df87929f8b8d5ebc28";
    private const string MeshGroupSha256 = "a68b42c2c3bf6c88efb82206fb34ac59f896b0489b47a7a5dddd56d96176971e";
    private const string MaskGroupSha256 = "8f0ab3fc5a1f61c631b40563ef6234bb50adcf2e419e1a8f8f5c2528b4b0ef83";
    private const string ColorSummarySha256 = "9af507cb3bb15e35906f67dce05ed855b1e33e5e01d1bc0d804649950a192a22";
    private const string TerrainDetailSha256 = "c29ad729e9898648178499ce43b6391df394af4d323bb639c0c73ca73ed5c85c";
    // Kind 6, PBR material values (processor version 6, ADR 0083): 148 bytes, pinned when the kind was introduced.
    private const string PbrMaterialSha256 = "7b674e740cb6e6907602de8c4cc8b43443cfdd2d875668796f96920e19f4ef52";

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void Pin(string kind, byte[] bytes, string expected) =>
        Assert.That(Sha(bytes), Is.EqualTo(expected), $"The stored {kind} bytes changed (actual {Sha(bytes)}, {bytes.Length} bytes). If the mesher, simplifier, mask builder, " +
            "decoder, parser or a codec output changed on purpose, bump TextureCache.ProcessorVersion (currently " + TextureCache.ProcessorVersion + ") and update the pinned constant in this " +
            "file in the same change; otherwise the change broke determinism or the format.");

    [Test]
    public void SculptGroupBytesArePinned() {
        var variants = DetailSides().Select(sides => (new SculptVariantKey(3, false, true, sides), GeometryGroupCodecTests.Sculpt(sides, 3, false, true))).ToArray();
        Pin("sculpt group", SculptGeometryGroupCodec.Encode(variants), SculptGroupSha256);
    }

    private static IEnumerable<int> DetailSides() => SculptMesher.DetailSides;

    [Test]
    public void MeshGroupBytesArePinned() {
        var variants = Enumerable.Range(0, 4).Select(d => (d, GeometryGroupCodecTests.Mesh(d))).ToArray();
        Pin("mesh group", MeshGeometryGroupCodec.Encode(variants), MeshGroupSha256);
    }

    [Test]
    public void MaskGroupBytesArePinned() {
        var decoded = MaskVariantTests.Decode("textures/alpha-mask.jp2");
        var variants = new byte[] { 64, 128, 255 }.Select(t => MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, t)).ToArray();
        Pin("mask group", MaskVariantCodec.Encode(variants), MaskGroupSha256);
    }

    [Test]
    public void TerrainDetailBytesArePinned() =>
        Pin("terrain detail", TextureSummaryCodec.EncodeDetail(Anaximander.ViewerTerrain.TerrainDetail.FromAsset(
            TextureDecodeTests.Asset("textures/fence-cutout.jp2"), default)), TerrainDetailSha256);

    /// <summary>Kind 6 (processor version 6): the stored values of the PBR reader's full reference document, with a base colour transform.</summary>
    [Test]
    public void PbrMaterialBytesArePinned() {
        Assert.That(PbrMaterialDocument.TryReadJson(PbrWire.FullJson(PbrWire.TextureA, PbrWire.TextureB, PbrWire.MaterialA, PbrWire.MaterialB), out var values, out var reason), Is.True, reason);
        values.Transforms[PbrMaterialValues.BaseColorSlot] = new PbrTransform(0.25f, 0.1f, 2, 3, 0.5f);
        Pin("PBR material", PbrMaterialCodec.Encode(values), PbrMaterialSha256);
    }

    [Test]
    public void ColorSummaryBytesArePinned() =>
        Pin("color summary", TextureSummaryCodec.Encode(Texture.FromAsset(TextureDecodeTests.Asset("textures/fence-cutout.jp2"))), ColorSummarySha256);
}
