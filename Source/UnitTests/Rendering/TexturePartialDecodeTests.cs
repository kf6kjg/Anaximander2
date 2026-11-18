using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Anaximander;
using InWorldz.Data.Assets.Stratus;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0028 partial-decode fixtures (they replace the exhaustive truncation sweep, which asserted
/// that every cut stream fails). A stream is whatever bytes the grid stores, so a JPEG2000 or JPEG
/// cut anywhere, missing tiles or its trailer, or damaged without changing any length, decodes
/// whatever it holds or, when no pixels can exist (the main header itself is gone), fails as an
/// ordinary decode failure. Nothing else may escape, and a result is always inside its bounds.
/// </summary>
[TestFixture, Category("Rendering")]
public class TexturePartialDecodeTests {
    // CC0 synthetic 32x32 RGBA (noise over gradients), four 16x16 tiles, four quality
    // layers, two resolutions, 8x8 code-blocks, reversible, rates 24/12/6/1, raw
    // J2K via Pillow 12.1.1 / OpenJPEG 2.5.4 (3058 bytes).
    private static readonly string MultiLayerTile = string.Concat(new[] {
            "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"
    });
    private const string SmallMultitile = TextureDecoderAbuseTests.Multitile;

    private static byte[] HiddenPicture() {
        byte[] bytes = TextureDecodeTests.Asset("textures/hidden-picture.jp2").Data;
        return bytes[bytes.AsSpan().IndexOf(new byte[] { 255, 79, 255, 81 })..];
    }

    private static StratusAsset Asset(byte[] bytes, int type = 0) => new() { Id = Guid.NewGuid(), Type = (sbyte)type, Data = bytes };

    private static (int Sot, int Length)[] TileParts(byte[] stream) {
        var parts = new List<(int, int)>();
        int position = stream.AsSpan().IndexOf(new byte[] { 255, 144 });
        while (position >= 0 && position + 2 <= stream.Length && stream[position] == 255 && stream[position + 1] == 144) {
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(position + 6));
            parts.Add((position, length));
            position += length;
        }
        Assert.That(position, Is.EqualTo(stream.Length - 2), "tile-parts must end at EOC");
        return parts.ToArray();
    }

    /// <summary>Keep stream[..cut], repair the Psot of the tile-part containing the cut, append an EOC.</summary>
    private static byte[] CutAndRepair((int Sot, int Length)[] parts, byte[] stream, int cut) {
        var part = parts.Last(p => p.Sot < cut);
        byte[] result = stream[..cut].Concat(new byte[] { 255, 217 }).ToArray();
        if (cut >= part.Sot + 10) BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(part.Sot + 6), (uint)(cut - part.Sot));
        return result;
    }

    private static IEnumerable<TestCaseData> Streams() {
        yield return new TestCaseData(Convert.FromBase64String(MultiLayerTile)).SetName("32x32 four tiles four layers");
        yield return new TestCaseData(Convert.FromBase64String(SmallMultitile)).SetName("16x16 four tiles three layers");
        yield return new TestCaseData(HiddenPicture()).SetName("64x64 hidden-picture raw codestream");
    }

    private enum Outcome { Decoded, DecodeFailure }

    /// <summary>Decodes through the full entry point; only a result in bounds or InvalidDataException is acceptable.</summary>
    private static Outcome Decode(byte[] stream, int width, int height, string label, out DecodedTexture decoded) {
        decoded = null;
        try { decoded = BoundedTextureDecoder.Decode(Asset(stream)); }
        catch (InvalidDataException) { return Outcome.DecodeFailure; }
        Assert.That((decoded.Width, decoded.Height), Is.EqualTo((width, height)), label);
        Assert.That(decoded.Rgba, Has.Length.EqualTo(width * height * 4), label);
        return Outcome.Decoded;
    }

    private static (int Width, int Height) Size(byte[] stream) {
        int siz = stream.AsSpan().IndexOf(new byte[] { 255, 81 });
        return ((int)BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(siz + 6)) - (int)BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(siz + 14)),
            (int)BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(siz + 10)) - (int)BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(siz + 18)));
    }

    [TestCaseSource(nameof(Streams))]
    public void ValidControlDecodesExactlyAndWithoutItsTrailerToTheSamePixels(byte[] stream) {
        var (width, height) = Size(stream);
        Assert.That(Decode(stream, width, height, "control", out var full), Is.EqualTo(Outcome.Decoded));
        Assert.That(Decode(stream[..^2], width, height, "EOC removed", out var noEoc), Is.EqualTo(Outcome.Decoded));
        Assert.That(noEoc.Rgba, Is.EqualTo(full.Rgba));
        var parts = TileParts(stream);
        Assert.That(CutAndRepair(parts, stream, stream.Length - 2), Is.EqualTo(stream)); // the repair helper is a no-op at full length
    }

    [Test]
    public void ValidMultilayerMultitileControlStillDecodesEveryOriginalPixel() {
        // The 16x16 gradient stream of TextureDecoderAbuseTests, decoded through the same entry point.
        var decoded = BoundedTextureDecoder.Decode(Asset(Convert.FromBase64String(SmallMultitile)));
        for (int y = 0; y < 16; ++y) for (int x = 0; x < 16; ++x)
            Assert.That(decoded.Rgba.AsSpan((y * 16 + x) * 4, 4).ToArray(),
                Is.EqualTo(new byte[] { (byte)(x * 17), (byte)(y * 17), (byte)((x + y) * 8), (byte)(x < 4 ? 0 : 255) }));
    }

    // Every possible length of the stored bytes, with and without a repaired Psot and an appended
    // EOC. These are the shapes a viewer meets for a short or damaged asset. Observed CoreJ2K
    // behavior, relied on here: nothing exists to decode until the first tile-part's SOT and SOD
    // marker segments are complete (cuts before that fail in the codec or in the preflight), and
    // from the first packet byte on, every cut decodes the packets it holds.
    [TestCaseSource(nameof(Streams))]
    public void EveryCutDecodesWithinBoundsOrFailsOnlyAsADecodeFailure(byte[] stream) {
        var (width, height) = Size(stream);
        var parts = TileParts(stream);
        int firstData = parts[0].Sot + 14; // SOT (12) + SOD (2)
        var failed = new List<int>(); int decoded = 0, total = 0;
        for (int cut = 0; cut < stream.Length; ++cut) {
            total++;
            if (Decode(stream[..cut], width, height, $"raw cut {cut}", out _) == Outcome.Decoded) decoded++; else failed.Add(cut);
            if (cut > parts[0].Sot) {
                total++;
                if (Decode(CutAndRepair(parts, stream, cut), width, height, $"repaired cut {cut}", out _) == Outcome.Decoded) decoded++;
            }
        }
        Assert.That(decoded, Is.GreaterThan(total * 3 / 4), "most cuts keep decodable data");
        Assert.That(failed.Where(cut => cut > firstData + 2), Is.Empty, "every cut past the first SOD and packet byte decodes");
        foreach (int cut in new[] { 0, 1, 4, 20, parts[0].Sot - 1 })
            Assert.That(failed, Does.Contain(cut), $"a cut inside the main header ({cut}) has no pixels");
    }

    [TestCaseSource(nameof(Streams))]
    public void ShapesOfPartialStreamDecodeWithinBoundsAndKeepTheirIntactTilesWhenRepaired(byte[] stream) {
        var (width, height) = Size(stream);
        var parts = TileParts(stream);
        Decode(stream, width, height, "full", out var full);
        var last = parts[^1];
        int half = last.Sot + 14 + (last.Length - 14) / 2;
        // Tile-parts that end before the cut decode exactly when the stream is consistent (Psot
        // repaired and an EOC present). CoreJ2K spreads a rate budget over every tile when a Psot
        // runs past the payload, so the unrepaired shapes only promise bounds.
        var consistent = new Dictionary<string, (byte[] Bytes, int IntactTiles)> {
            ["mid code-block, repaired"] = (CutAndRepair(parts, stream, half), parts.Length - 1),
            ["first packet byte, repaired"] = (CutAndRepair(parts, stream, last.Sot + 15), parts.Length - 1),
        };
        if (parts.Length > 1) // dropping the only tile-part leaves no tile at all
            consistent["tile-part boundary, EOC kept"] = (stream[..last.Sot].Concat(new byte[] { 255, 217 }).ToArray(), parts.Length - 1);
        foreach (var (label, (bytes, intact)) in consistent) {
            Assert.That(Decode(bytes, width, height, label, out var result), Is.EqualTo(Outcome.Decoded), label);
            for (int tile = 0; tile < intact; ++tile) AssertTileEqual(stream, width, height, tile, result, full, label);
            if (parts.Length > 1) Assert.That(result.Rgba, Is.Not.EqualTo(full.Rgba), label + " lost its last tile");
        }
        var tolerated = new Dictionary<string, byte[]> {
            ["mid code-block"] = stream[..half],
            ["Psot beyond payload"] = Psot(stream, last.Sot, (uint)last.Length + 5000),
            ["Psot beyond payload, truncated"] = Psot(stream[..half], last.Sot, (uint)last.Length + 5000),
            ["Psot zero"] = Psot(stream, last.Sot, 0),
            ["last byte missing"] = stream[..^1],
            ["EOC removed"] = stream[..^2],
            ["trailing zero bytes"] = stream.Concat(new byte[4]).ToArray(),
        };
        if (parts.Length > 1) tolerated["tile-part boundary, EOC removed"] = stream[..last.Sot];
        foreach (var (label, bytes) in tolerated)
            Assert.That(Decode(bytes, width, height, label, out _), Is.EqualTo(Outcome.Decoded), label);
        // No tile-part at all, with or without the EOC: nothing to show. The preflight accepts the
        // structure (every tile absent, charged with the main-header coding); CoreJ2K then either
        // fails or returns an empty picture, and both are within bounds.
        Decode(stream[..parts[0].Sot].Concat(new byte[] { 255, 217 }).ToArray(), width, height, "trailing EOC only", out _);
        Decode(stream[..parts[0].Sot], width, height, "main header only", out _);
        // A cut inside the last tile-part's SOT, SOD or first packet byte leaves earlier tile-parts to decode; for a
        // single tile-part there is no pixel, a decode failure.
        foreach (int cut in new[] { last.Sot + 8, last.Sot + 13, last.Sot + 15 }) {
            var outcome = Decode(stream[..cut], width, height, $"cut {cut}", out _);
            if (parts.Length > 1) Assert.That(outcome, Is.EqualTo(Outcome.Decoded), $"cut {cut}");
        }
    }

    private static void AssertTileEqual(byte[] stream, int width, int height, int tile, DecodedTexture result, DecodedTexture full, string label) {
        int tw = TileWidth(stream), th = TileHeight(stream), across = (width + tw - 1) / tw;
        int x0 = tile % across * tw, y0 = tile / across * th;
        for (int y = y0; y < Math.Min(height, y0 + th); ++y)
            Assert.That(result.Rgba.AsSpan((y * width + x0) * 4, Math.Min(tw, width - x0) * 4).ToArray(),
                Is.EqualTo(full.Rgba.AsSpan((y * width + x0) * 4, Math.Min(tw, width - x0) * 4).ToArray()), $"{label}: tile {tile} row {y}");
    }

    private static byte[] Psot(byte[] stream, int sot, uint value) {
        byte[] copy = (byte[])stream.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(sot + 6), value);
        return copy;
    }
    private static int TileWidth(byte[] stream) => (int)BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(stream.AsSpan().IndexOf(new byte[] { 255, 81 }) + 22));
    private static int TileHeight(byte[] stream) => (int)BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(stream.AsSpan().IndexOf(new byte[] { 255, 81 }) + 26));

    [Test]
    public void MissingTilesDecodeTheTilesThatArePresent() {
        byte[] stream = Convert.FromBase64String(SmallMultitile);
        var parts = TileParts(stream);
        Decode(stream, 16, 16, "full", out var full);
        for (int kept = 1; kept < parts.Length; ++kept) {
            byte[] partial = stream[..(parts[kept].Sot)].Concat(new byte[] { 255, 217 }).ToArray();
            Assert.That(Decode(partial, 16, 16, $"{kept} tiles", out var result), Is.EqualTo(Outcome.Decoded));
            for (int tile = 0; tile < kept; ++tile) {
                int x0 = tile % 2 * 8, y0 = tile / 2 * 8;
                for (int y = y0; y < y0 + 8; ++y)
                    Assert.That(result.Rgba.AsSpan((y * 16 + x0) * 4, 32).ToArray(), Is.EqualTo(full.Rgba.AsSpan((y * 16 + x0) * 4, 32).ToArray()));
            }
            // An absent tile is not an error and not the original pixels.
            Assert.That(result.Rgba, Is.Not.EqualTo(full.Rgba));
        }
        // Tile-parts out of order, or the first tile absent, decode what is present too.
        byte[] reordered = stream[..parts[0].Sot].Concat(stream[parts[2].Sot..(parts[2].Sot + parts[2].Length)])
            .Concat(new byte[] { 255, 217 }).ToArray();
        Assert.That(Decode(reordered, 16, 16, "only tile 2", out _), Is.EqualTo(Outcome.Decoded));
    }

    // Length-consistent damage: every length field still adds up, so the stream parses as a
    // complete image and CoreJ2K decodes whatever the corrupt packet data says. Fixed seed.
    [TestCaseSource(nameof(Streams))]
    public void CorruptedButLengthConsistentStreamsDecodeOrFailAsDecodeFailures(byte[] stream) {
        var (width, height) = Size(stream);
        var parts = TileParts(stream);
        int dataStart = parts[0].Sot;
        var random = new Random(0x28);
        int decoded = 0, failed = 0;
        for (int round = 0; round < 400; ++round) {
            byte[] bad = (byte[])stream.Clone();
            int flips = 1 + random.Next(6);
            for (int i = 0; i < flips; ++i) {
                int position = dataStart + random.Next(stream.Length - dataStart - 2);
                // Keep every SOT/SOD marker and Psot intact so the lengths stay consistent.
                if (parts.Any(p => position >= p.Sot && position < p.Sot + 14)) continue;
                bad[position] = (byte)random.Next(256);
            }
            var started = DateTime.UtcNow;
            if (Decode(bad, width, height, $"round {round}", out _) == Outcome.Decoded) decoded++; else failed++;
            Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(10)), $"round {round} took too long");
        }
        Assert.That(decoded + failed, Is.EqualTo(400));
        Assert.That(decoded, Is.GreaterThan(0));
    }

    [Test]
    public void PartialJpeg2000ResultsFlowThroughTheTextureEntryPointAsOrdinaryTextures() {
        byte[] stream = Convert.FromBase64String(MultiLayerTile);
        var parts = TileParts(stream);
        var partial = Asset(stream[..(parts[^1].Sot + 20)]);
        var texture = Texture.FromAsset(partial);
        Assert.That(texture.Levels, Is.Not.Empty);
        Assert.That(texture.Levels[0].Width, Is.EqualTo(1));
        Assert.Throws<TextureDecodeException>(() => Texture.FromAsset(Asset(stream[..30])));
    }

    // ---- JP2-wrapped files cut anywhere (review 04a F1) ----

    private static int CodestreamBoxStart(byte[] jp2) => jp2.AsSpan().IndexOf("jp2c"u8) - 4;

    // The final jp2c box of a cut file declares more bytes than remain; it is clamped to the end of the
    // data like a raw codestream. Every length from the end of jp2h on decodes inside its bounds or fails
    // as an ordinary decode failure, and once the first packet byte is present it always decodes.
    [TestCase("sculpts/plane-16.jp2", 1)]
    [TestCase("textures/hidden-picture.jp2", 3)]
    [TestCase("textures/alpha-zero-rgb.jp2", 1)]
    public void JP2FilesCutAfterTheirHeaderDecodeWhatTheyHoldOrFailAsDecodeFailures(string name, int stride) {
        byte[] jp2 = TextureDecodeTests.Asset(name).Data;
        int box = CodestreamBoxStart(jp2);
        int firstSot = jp2.AsSpan().IndexOf(new byte[] { 255, 144 });
        var (width, height) = Size(jp2[(box + 8)..]);
        Assert.That(Decode(jp2, width, height, "full", out var full), Is.EqualTo(Outcome.Decoded));
        int decoded = 0, failed = 0;
        for (int cut = box; cut < jp2.Length; cut += stride) {
            var outcome = Decode(jp2[..cut], width, height, $"{name} cut {cut}", out var result);
            if (outcome == Outcome.Decoded) decoded++; else failed++;
            if (cut > firstSot + 16) Assert.That(outcome, Is.EqualTo(Outcome.Decoded), $"{name}: cut {cut} holds packet data");
        }
        Assert.That(decoded, Is.GreaterThan(0)); Assert.That(failed, Is.GreaterThan(0), "a cut inside the main header has no pixels");
        // Cuts before the codestream box (inside the wrapper header) stay failures: nothing to decode.
        for (int cut = 0; cut < box; cut += 7)
            Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(jp2[..cut])), $"{name}: wrapper cut {cut}");
        Assert.That(BoundedTextureDecoder.TryLocateCodestream(jp2[..(jp2.Length / 2 + box / 2)], out int start, out int length), Is.True);
        Assert.That((start, length), Is.EqualTo((box + 8, jp2.Length / 2 + box / 2 - box - 8)));
        Assert.That(BoundedTextureDecoder.TryLocateCodestream(jp2, out start, out length), Is.True);
        Assert.That((start, length), Is.EqualTo((box + 8, jp2.Length - box - 8)));
        Assert.That(BoundedTextureDecoder.TryLocateCodestream(jp2[..(box + 4)], out _, out _), Is.False);
        Assert.That(BoundedTextureDecoder.TryLocateCodestream(jp2[..20], out _, out _), Is.False);
    }

    [TestCase("sculpts/plane-16.jp2")]
    [TestCase("textures/hidden-picture.jp2")]
    public void ACutSculptMapOrTextureJP2IsAnOrdinarySuccessThroughTheTextureEntryPoint(string name) {
        byte[] jp2 = TextureDecodeTests.Asset(name).Data;
        int cut = CodestreamBoxStart(jp2) + (jp2.Length - CodestreamBoxStart(jp2)) * 3 / 4;
        var texture = Texture.FromAsset(Asset(jp2[..cut]));
        Assert.That(texture.Levels, Is.Not.Empty);
        // A hostile box stays refused: a jp2c box that is not last cannot be clamped, nor can another box.
        byte[] other = (byte[])jp2.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(other.AsSpan(32), (uint)jp2.Length * 2); // jp2h box (after sig 12 + ftyp 20)
        Assert.Throws<TextureDecodeException>(() => Texture.FromAsset(Asset(other)));
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(jp2[..(CodestreamBoxStart(jp2) - 5)])), "cut inside the wrapper header");
        byte[] huge = (byte[])jp2.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(huge.AsSpan(CodestreamBoxStart(jp2)), uint.MaxValue);
        Assert.DoesNotThrow(() => BoundedTextureDecoder.Decode(Asset(huge)), "an oversized final box is the cut-file case");
    }

    // ---- what damage looks like (review 04a F4/F6): a deliberate, visible contract ----

    // Undecoded wavelet samples reconstruct to mid-gray, alpha included, so a cut four-component texture
    // is gray at alpha 128 where data is missing, not dark. That is below the opaque threshold, so a badly
    // cut RGBA texture is no longer fully opaque for visibility (ADR 0024). Missing data pulls means and the
    // opaque share toward it, as in a viewer.
    [Test]
    public void CutFourComponentLosslessStreamReconstructsMissingSamplesAsMidGrayWithHalfAlpha() {
        byte[] stream = HiddenPicture();
        var parts = TileParts(stream);
        Assert.That(Decode(stream, 64, 64, "full", out var full), Is.EqualTo(Outcome.Decoded));
        Assert.That(full.Rgba.Where((_, i) => i % 4 == 3), Is.All.EqualTo((byte)255), "the complete stream is opaque");
        Assert.That(Texture.FromAsset(Asset(stream)).OpaqueShare, Is.EqualTo(1d));

        // Nothing decoded but the headers: every channel, alpha included, is 128.
        byte[] none = CutAndRepair(parts, stream, parts[0].Sot + 15);
        Assert.That(Decode(none, 64, 64, "first packet byte", out var gray), Is.EqualTo(Outcome.Decoded));
        Assert.That(gray.Rgba, Is.All.EqualTo((byte)128));
        var grayTexture = Texture.FromAsset(Asset(none));
        Assert.That(grayTexture.OpaqueShare, Is.Zero);
        Assert.That(grayTexture.AverageColor.A, Is.EqualTo(128));

        // Two of four tiles present: those decode normally (opaque here), the rest is gray at alpha 128.
        byte[] tiles = Convert.FromBase64String(MultiLayerTile);
        var tileParts = TileParts(tiles);
        Decode(tiles, 32, 32, "full", out var fullTiles);
        byte[] twoTiles = tiles[..tileParts[2].Sot].Concat(new byte[] { 255, 217 }).ToArray();
        Assert.That(Decode(twoTiles, 32, 32, "two tiles", out var cut), Is.EqualTo(Outcome.Decoded));
        var fullAlpha = fullTiles.Rgba.Where((_, i) => i % 4 == 3).Select(v => (double)v).ToArray();
        var alpha = cut.Rgba.Where((_, i) => i % 4 == 3).Select(v => (double)v).ToArray();
        Assert.That(cut.Rgba.AsSpan(0, 16 * 32 * 4).ToArray(), Is.EqualTo(fullTiles.Rgba.AsSpan(0, 16 * 32 * 4).ToArray()), "present tiles decode exactly");
        Assert.That(cut.Rgba.AsSpan(16 * 32 * 4).ToArray(), Is.All.EqualTo((byte)128), "absent tiles are gray at alpha 128");
        Assert.That(alpha.Average(), Is.LessThan(fullAlpha.Average()));
        Assert.That(Texture.FromAsset(Asset(twoTiles)).OpaqueShare, Is.LessThan(Texture.FromAsset(Asset(tiles)).OpaqueShare),
            "missing data lowers the opaque share (alpha 128 is below the 250 threshold)");
    }

    // ---- JPEG: viewer-style partial decode through Skia's scanline decoder ----

    // 32x32 progressive JPEG (Pillow), quality 85 on a noise gradient.
    private const string ProgressiveJpeg = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAUDBAQEAwUEBAQFBQUGBwwIBwcHBw8LCwkMEQ8SEhEPERETFhwXExQaFRERGCEYGh0dHx8fExciJCIeJBweHx7/2wBDAQUFBQcGBw4ICA4eFBEUHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh4eHh7/wgARCAAgACADASIAAhEBAxEB/8QAFgABAQEAAAAAAAAAAAAAAAAABQQH/8QAGQEAAgMBAAAAAAAAAAAAAAAAAQYDBAUH/9oADAMBAAIQAxAAAAHNEL0AIFqlbTgSlYnnchkTtVnbf//EABsQAQACAwEBAAAAAAAAAAAAAAMAAQIRIRIi/9oACAEBAAEFAsMOiO4R6mA9MIYzAekVawH6IvNgUIbhHexPone8Tq5//8QAFxEBAQEBAAAAAAAAAAAAAAAABAAhYf/aAAgBAwEBPwETexFwmw2Zf//EABgRAAMBAQAAAAAAAAAAAAAAAAACIQFR/9oACAECAQE/AVaQXaK0hjcP/8QAJBAAAQMCBAcAAAAAAAAAAAAAAAERITFxAhBRgRIiQmFikdH/2gAIAQEABj8CbtoYYuPBy0TJ2Ri3SVueKrqbC19GFOGUFhVPiEQO2x//xAAgEAACAwACAgMBAAAAAAAAAAABEQAhMUFRYYGx0fDh/9oACAEBAAE/IS9bse0KCEATqHwp4/dQiYwR2VE4qIOiD75WKCjjJpg8Dtfu4k2wuQ3+/EOgIVAY5gAjfkq5lZpD5J/SitoDHA9wYBwDT3Hgkuae/UCKp2lXEAUEIBjRyf/aAAwDAQACAAMAAAAQGZ7/AP/EAB0RAAIBBAMAAAAAAAAAAAAAAAERACGBofBBUdH/2gAIAQMBAT8QGCDVudUECATaz3EM0/I+rnHU/8QAGxEAAQUBAQAAAAAAAAAAAAAAAQAxQZHwUeH/2gAIAQIBAT8Qay1o4ziaO24gAyrzWv/EAB0QAQEBAQADAQEBAAAAAAAAAAERITEAQVFhcbH/2gAIAQEAAT8QUtBdBiBA33B+5l8W48cV3oRcq9kD+eBCmLC7H2Qvpj1Pd8MGI6hCsW0APv1+eaqSgAXc7Mff1n4hAKCDgqoxevv6ffCBDIpJOBE7XdxsnkCtSSodY7hwN4P0i8uiEpxPdsNDOgxqVgkAVpKiVnNJh5KVO4XSFkwt7js8eC0rkiHEhWULs9L4OiSJsaxVZ3ktbsPNQWzEZUJcJ17h3wabOBVQECqFDuO/Dw4kUI/A9Puh/nn/2Q==";

    private static byte[] BaselineJpeg(int width, int height) {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var random = new Random(5);
        for (int y = 0; y < height; ++y) for (int x = 0; x < width; ++x)
            bitmap.SetPixel(x, y, new SKColor((byte)random.Next(256), (byte)(x * 255 / width), (byte)(y * 255 / height), 255));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    [Test]
    public void JpegMissingItsTrailerOrCutThroughEntropyDataDecodesTheRowsDelivered() {
        byte[] jpeg = BaselineJpeg(64, 64);
        var full = BoundedTextureDecoder.Decode(Asset(jpeg, 19));
        Assert.That(full.Rgba.Where((_, i) => i % 4 == 3), Is.All.EqualTo((byte)255));
        // Missing EOI: an ordinary result (rows delivered before the codec ran out of input).
        var noTrailer = BoundedTextureDecoder.Decode(Asset(jpeg[..^2], 19));
        Assert.That((noTrailer.Width, noTrailer.Height), Is.EqualTo((64, 64)));
        Assert.That(noTrailer.Rgba.Where((_, i) => i % 4 == 3), Is.All.EqualTo((byte)255), "JPEG has no alpha");
        Assert.That(noTrailer.Rgba.AsSpan(0, 64 * 4 * 8).ToArray(), Is.EqualTo(full.Rgba.AsSpan(0, 64 * 4 * 8).ToArray()));
        int decoded = 0, failed = 0;
        for (int cut = jpeg.Length - 1; cut > 4; cut -= Math.Max(1, jpeg.Length / 97)) {
            DecodedTexture result = null;
            try { result = BoundedTextureDecoder.Decode(Asset(jpeg[..cut], 19)); decoded++; }
            catch (InvalidDataException) { failed++; }
            if (result == null) continue;
            Assert.That(result.Rgba, Has.Length.EqualTo(64 * 64 * 4), $"cut {cut}");
            // Rows that were delivered match the complete decode; the rest are opaque black.
            int firstBlack = Enumerable.Range(0, 64).FirstOrDefault(row =>
                Enumerable.Range(0, 64).All(x => result.Rgba[(row * 64 + x) * 4] == 0 && result.Rgba[(row * 64 + x) * 4 + 1] == 0
                    && result.Rgba[(row * 64 + x) * 4 + 2] == 0), 64);
            Assert.That(result.Rgba.AsSpan(0, Math.Max(0, firstBlack - 1) * 64 * 4).ToArray(),
                Is.EqualTo(full.Rgba.AsSpan(0, Math.Max(0, firstBlack - 1) * 64 * 4).ToArray()), $"cut {cut}");
        }
        Assert.That(decoded, Is.GreaterThan(failed));
        Assert.That(failed, Is.GreaterThan(0), "cutting inside the header leaves no scan to decode");
    }

    [Test]
    public void JpegWithNoDeliveredRowIsADecodeFailure() {
        byte[] jpeg = BaselineJpeg(64, 64);
        int sos = jpeg.AsSpan().IndexOf(new byte[] { 255, 218 });
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(jpeg[..sos], 19)));
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(jpeg[..(sos + 14)], 19)));
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(jpeg[..2], 19)));
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(new byte[] { 1, 2, 3, 4, 5 }, 19)));
        // A truncated progressive JPEG is refused by Skia before its first scanline: no pixels exist.
        byte[] progressive = Convert.FromBase64String(ProgressiveJpeg);
        Assert.That(BoundedTextureDecoder.Decode(Asset(progressive, 19)).Rgba, Has.Length.EqualTo(32 * 32 * 4));
        Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(progressive[..(progressive.Length / 2)], 19)));
    }

    [Test]
    public void CorruptedJpegDecodesOrFailsAsADecodeFailure() {
        byte[] jpeg = BaselineJpeg(64, 64);
        var random = new Random(0x28);
        int decoded = 0;
        for (int round = 0; round < 200; ++round) {
            byte[] bad = (byte[])jpeg.Clone();
            for (int i = 0, flips = 1 + random.Next(4); i < flips; ++i) bad[random.Next(bad.Length)] = (byte)random.Next(256);
            try {
                var result = BoundedTextureDecoder.Decode(Asset(bad, 19));
                Assert.That(result.Rgba, Has.Length.EqualTo(result.Width * result.Height * 4));
                decoded++;
            }
            catch (InvalidDataException) { }
        }
        Assert.That(decoded, Is.GreaterThan(0));
    }
}
