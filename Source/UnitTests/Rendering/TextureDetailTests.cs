using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class TextureDetailTests {
    [Test]
    public void NonPowerOfTwoReductionIncludesEveryOriginalPixelAndFractionalCell() {
        var rgba = new byte[3 * 5 * 4];
        for (int i = 0; i < 15; ++i) { rgba[4*i] = (byte)(i*10); rgba[4*i+3] = 255; }
        var texture = Texture.FromRgba(3, 5, rgba);
        Assert.That(texture.AverageColor, Is.EqualTo(Color.FromArgb(70, 0, 0)));
        var finest = texture.Levels[^1];
        Assert.That((finest.Width, finest.Height), Is.EqualTo((2, 4)));
        // First finest cell covers source X[0,1.5], Y[0,1.25].
        // Weighted R = (0 + .5*10 + .25*30 + .125*40) / (1.5*1.25).
        Assert.That(finest.Pixels[0], Is.EqualTo(9));
        Assert.That(texture.Levels[0].Pixels.AsSpan().ToArray(), Is.EqualTo(new byte[] { 70, 0, 0, 255 }));
    }

    [Test]
    public void InvisibleRgbDoesNotContaminateAnyMipAndCompatibilitySummaryIsKept() {
        var texture = Texture.FromRgba(2, 1, new byte[] { 255, 0, 240, 0, 20, 100, 40, 255 });
        Assert.That(texture.AverageColor, Is.EqualTo(Color.FromArgb(127, 20, 100, 40)));
        Assert.That(texture.OpaqueShare, Is.EqualTo(.5));
        var compatible = new Texture(Color.FromArgb(9, 40, 50, 60), .25);
        Assert.That(compatible.Levels[0].Pixels.AsSpan().ToArray(), Is.EqualTo(new byte[] { 40, 50, 60, 9 }));
        Assert.That(compatible.OpaqueShare, Is.EqualTo(.25));
    }

    [Test]
    public void SummaryRoundtripRetainsEveryMipAndRejectsMalformedLevels() {
        var texture = Texture.FromAsset(TextureDecodeTests.Asset("textures/fence-cutout.jp2"));
        var bytes = TextureSummaryCodec.Encode(texture);
        var decoded = TextureSummaryCodec.Decode(bytes);
        Assert.That(decoded.Levels.Length, Is.EqualTo(texture.Levels.Length));
        for (int i = 0; i < decoded.Levels.Length; ++i)
            Assert.That(decoded.Levels[i].Pixels, Is.EqualTo(texture.Levels[i].Pixels));
        Assert.That(decoded.OpaqueShare, Is.EqualTo(7d/16));
        bytes[^1] = 99; // Colors are bounded bytes; structural corruption instead changes width.
        bytes[13] = 0;
        Assert.Throws<InvalidDataException>(() => TextureSummaryCodec.Decode(bytes));
    }

    [Test]
    public async Task FenceHolesRemainTerrainAndHiddenPictureReducesToGray() {
        using var folder = new TemporaryFolder();
        foreach (string name in new[] { "fence-cutout", "hidden-picture" }) {
            var asset = TextureDecodeTests.Asset("textures/" + name + ".jp2");
            await using var cache = new TextureCache((id, _) => Task.FromResult(id == asset.Id ? asset : null));
            var prim = Prim(asset.Id, name == "hidden-picture" ? new Vector3(16, 16, 2) : new Vector3(64, 64, 2));
            using var image = new DirectBitmap(256, 256);
            await new OBBRenderer(Fixtures.Config(folder.Path), cache).RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, image);
            if (name == "fence-cutout") {
                int terrain = 0, bars = 0;
                for (int y = 98; y < 158; ++y) for (int x = 98; x < 158; ++x) {
                    var color = image.Bitmap.GetPixel(x, y);
                    if (color == Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()) ++terrain;
                    else if (color == new SKColor(32, 180, 80)) ++bars;
                }
                Assert.That(terrain, Is.GreaterThan(1000)); Assert.That(bars, Is.GreaterThan(1000));
            }
            else {
                for (int y = 121; y < 135; ++y) for (int x = 121; x < 135; ++x)
                    Assert.That(image.Bitmap.GetPixel(x,y), Is.EqualTo(new SKColor(128,128,128)), "Area reduction cannot reveal the sparse-sampled X.");
            }
            Fixtures.Review("texture-detail-" + name + ".png", image.Bitmap);
        }
    }

    internal static Prim Prim(Guid texture, Vector3 scale, Action<Primitive.TextureEntryFace> change = null) {
        var prim = Fixtures.LinkedPrim(texture);
        Fixtures.Set(prim, "RootRotation", null); Fixtures.Set(prim, "Position", Vector3.Zero);
        Fixtures.Set(prim, "Rotation", Quaternion.Identity); Fixtures.Set(prim, "GroupPosition", new Vector3(128, 128, 30));
        Fixtures.Set(prim, "Scale", scale);
        var entry = new Primitive.TextureEntry(new UUID(texture)); entry.DefaultTexture.RGBA = Color4.White;
        change?.Invoke(entry.DefaultTexture); Fixtures.Set(prim, "Texture", entry.GetBytes()); return prim;
    }
    internal sealed class TemporaryFolder : IDisposable {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("anax-texture-");
        internal string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(true);
    }
}
