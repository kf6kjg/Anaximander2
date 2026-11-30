using System;
using System.Buffers.Binary;
using Anaximander.Geometry;
using NUnit.Framework;

namespace UnitTests.Geometry;

/// <summary>
/// The light-image parameter (kind 0x40) read the way the viewer reads it (ADR 0047): Firestorm 26.5.0 <c>LLLightImageParams</c> (defaults:
/// null texture, FOV pi/2, focus 0, ambiance 0; <c>unpack</c> reads the UUID, then the three floats), <c>LLDataPackerBinaryBuffer</c> (a field
/// the remaining bytes cannot hold is skipped and the cursor does not move) and <c>LLViewerObject::unpackParameterEntry</c> (every entry is
/// unpacked into the one block, nothing validated).
/// </summary>
[TestFixture]
public class ExtraParamsLightImageTests {
    internal static readonly Guid Quadrants = Guid.Parse("0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9");
    private static readonly Guid Other = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");

    internal static byte[] ImageValue(Guid texture, float fov, float focus, float ambiance, int length = 28) {
        var value = new byte[Math.Max(length, 28)];
        texture.TryWriteBytes(value, bigEndian: true, out _);
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(16), fov);
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(20), focus);
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(24), ambiance);
        return value[..length];
    }

    private static byte[] Floats(float fov, float focus, float ambiance, int length = 12) {
        var value = new byte[length];
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(0), fov);
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(4), focus);
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(8), ambiance);
        return value;
    }

    private static readonly byte[] Light = ExtraParamsLightTests.LightValue(255, 255, 255, 255, 10, 0, 0.5f);

    /// <summary>A projector's blob: a light parameter and a light-image parameter.</summary>
    internal static byte[] ProjectorBlob(Guid texture, float fov = 1f, float focus = 0f, float ambiance = 0f, byte r = 255, byte g = 255, byte b = 255,
            float radius = 10, float falloff = 0.5f) =>
        ExtraParamsLightTests.Blob((0x20, ExtraParamsLightTests.LightValue(r, g, b, 255, radius, 0, falloff)), (0x40, ImageValue(texture, fov, focus, ambiance)));

    private static LightImageParams? Image(params (ushort Kind, byte[] Value)[] parameters) {
        Assert.That(ExtraParams.TryRead(ExtraParamsLightTests.Blob(parameters), out _, out _, out var image), Is.True);
        return image;
    }

    [Test]
    public void ATwentyEightByteEntryIsTheTextureAndThreeLittleEndianFloats() {
        var image = Image((0x20, Light), (0x40, ImageValue(Quadrants, 1.25f, -3.5f, 0.75f)));
        Assert.That(image, Is.EqualTo(new LightImageParams(Quadrants, 1.25f, -3.5f, 0.75f)));
        Assert.That(image.Value.IsProjector, Is.True);
        // The UUID is the viewer's 16 raw bytes, the same order the sculpt parameter's asset is read in.
        Assert.That(Quadrants.ToString(), Is.EqualTo("0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9"));
        Assert.That(ImageValue(Quadrants, 0, 0, 0)[0], Is.EqualTo(0x0a));
        // In either order, and beside a sculpt.
        Assert.That(Image((0x40, ImageValue(Quadrants, 1.25f, -3.5f, 0.75f)), (0x30, ExtraParamsLightTests.SculptValue(1)), (0x20, Light)),
            Is.EqualTo(new LightImageParams(Quadrants, 1.25f, -3.5f, 0.75f)));
    }

    [Test]
    public void NoEntryMeansNoLightImageAndThePrimStaysAPointLight() {
        Assert.That(Image((0x20, Light)), Is.Null);
        Assert.That(ExtraParams.TryReadLight(ExtraParamsLightTests.Blob((0x20, Light)), out var light, out var projector), Is.True);
        Assert.That(projector, Is.Null);
        Assert.That(light.Radius, Is.EqualTo(10f));
    }

    [Test]
    public void FieldsTheEntryIsTooShortForKeepTheirDefaults() {
        // Shorter than 12: nothing fits, every default stays, a null texture: an ordinary point light.
        Assert.That(Image((0x40, new byte[10])), Is.EqualTo(LightImageParams.Default));
        Assert.That(LightImageParams.Default, Is.EqualTo(new LightImageParams(Guid.Empty, MathF.PI / 2, 0, 0)));
        Assert.That(Image((0x40, Array.Empty<byte>())), Is.EqualTo(LightImageParams.Default));
        // 12 to 15 bytes: too short for the UUID, which therefore does not move the cursor, so the three floats come from the first 12 bytes.
        // The texture stays null, so it is still a point light and the floats are never used.
        Assert.That(Image((0x40, Floats(2f, 3f, 0.5f, length: 15))), Is.EqualTo(new LightImageParams(Guid.Empty, 2f, 3f, 0.5f)));
        // 16 to 27 bytes: the texture, then too little for the floats: a projector with the default FOV, focus and ambiance.
        Assert.That(Image((0x40, ImageValue(Quadrants, 2f, 3f, 0.5f, length: 16))), Is.EqualTo(new LightImageParams(Quadrants, MathF.PI / 2, 0, 0)));
        Assert.That(Image((0x40, ImageValue(Quadrants, 2f, 3f, 0.5f, length: 27))), Is.EqualTo(new LightImageParams(Quadrants, MathF.PI / 2, 0, 0)));
        // Longer than 28: the rest is ignored.
        var longer = new byte[40];
        ImageValue(Quadrants, 2f, 3f, 0.5f).CopyTo(longer, 0);
        Array.Fill(longer, (byte)0xff, 28, 12);
        Assert.That(Image((0x40, longer)), Is.EqualTo(new LightImageParams(Quadrants, 2f, 3f, 0.5f)));
    }

    [Test]
    public void ARepeatedEntryIsLaidOverTheEarlierOnesSoTheLastThatHoldsAFieldWinsIt() {
        Assert.That(Image((0x40, ImageValue(Quadrants, 1f, 2f, 0.25f)), (0x40, ImageValue(Other, 2f, 4f, 0.5f))),
            Is.EqualTo(new LightImageParams(Other, 2f, 4f, 0.5f)));
        // A later short entry leaves what it cannot hold as the earlier entry set it.
        Assert.That(Image((0x40, ImageValue(Quadrants, 1f, 2f, 0.25f)), (0x40, new byte[8])), Is.EqualTo(new LightImageParams(Quadrants, 1f, 2f, 0.25f)));
        Assert.That(Image((0x40, ImageValue(Quadrants, 1f, 2f, 0.25f)), (0x40, ImageValue(Other, 9f, 9f, 9f, length: 20))),
            Is.EqualTo(new LightImageParams(Other, 1f, 2f, 0.25f)));
        Assert.That(Image((0x40, ImageValue(Quadrants, 1f, 2f, 0.25f)), (0x40, Floats(3f, 5f, 0.75f))), Is.EqualTo(new LightImageParams(Quadrants, 3f, 5f, 0.75f)));
    }

    [Test]
    public void NothingIsRangeCheckedButANonFiniteProjectorGivesNoLightAtAll() {
        // Out of the edit floater's ranges (FOV 0-3, focus -20-20, ambiance 0-1): read as they are, and still a projector.
        Assert.That(ExtraParams.TryReadLight(ExtraParamsLightTests.Blob((0x20, Light), (0x40, ImageValue(Quadrants, 3.1f, -50f, 4f))), out _, out var wide), Is.True);
        Assert.That(wide, Is.EqualTo(new LightImageParams(Quadrants, 3.1f, -50f, 4f)));
        foreach (var (fov, focus, ambiance) in new[] { (float.NaN, 0f, 0f), (1f, float.PositiveInfinity, 0f), (1f, 0f, float.NaN), (float.NegativeInfinity, 0f, 0f) }) {
            var blob = ExtraParamsLightTests.Blob((0x20, Light), (0x40, ImageValue(Quadrants, fov, focus, ambiance)));
            Assert.That(ExtraParams.TryRead(blob, out _, out var pointLight, out _), Is.True, "the blob is not refused");
            Assert.That(pointLight, Is.Not.Null);
            Assert.That(ExtraParams.TryReadLight(blob, out _, out _), Is.False, $"{fov} {focus} {ambiance}: no light at all");
        }
        // With a null texture the values are never used, so a non-finite one does not matter: an ordinary point light.
        Assert.That(ExtraParams.TryReadLight(ExtraParamsLightTests.Blob((0x20, Light), (0x40, ImageValue(Guid.Empty, float.NaN, 0f, 0f))), out _, out var none), Is.True);
        Assert.That(none, Is.Null);
    }

    [Test]
    public void ALightImageWithoutALightParameterIsNoLight() {
        Assert.That(ExtraParams.TryReadLight(ExtraParamsLightTests.Blob((0x40, ImageValue(Quadrants, 1f, 0f, 0f))), out _, out _), Is.False);
        // Nor with a light parameter the existing strict read refuses (wrong length, repeated): unchanged by the light image.
        Assert.That(ExtraParams.TryReadLight(ExtraParamsLightTests.Blob((0x20, new byte[15]), (0x40, ImageValue(Quadrants, 1f, 0f, 0f))), out _, out _), Is.False);
        Assert.That(ExtraParams.TryReadLight(ExtraParamsLightTests.Blob((0x20, Light), (0x20, Light), (0x40, ImageValue(Quadrants, 1f, 0f, 0f))), out _, out _), Is.False);
    }

    [Test]
    public void ALightImageNeverRefusesTheBlobButBrokenFramingStillDoes() {
        // Odd lengths of the light image draw as before: the sculpt is still read.
        Assert.That(ExtraParams.TryRead(ExtraParamsLightTests.Blob((0x30, ExtraParamsLightTests.SculptValue(1)), (0x40, new byte[3])), out var sculpt), Is.True);
        Assert.That(sculpt, Is.Not.Null);
        // A length running past the blob refuses it, as for every parameter.
        var blob = ExtraParamsLightTests.Blob((0x20, Light), (0x40, ImageValue(Quadrants, 1f, 0f, 0f)));
        Assert.That(ExtraParams.TryRead(blob[..^1], out _, out _, out _), Is.False);
        Assert.That(ExtraParams.TryReadLight(blob[..^1], out _, out _), Is.False);
    }
}
