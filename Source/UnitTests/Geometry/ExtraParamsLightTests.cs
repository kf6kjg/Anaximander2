using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Anaximander.Geometry;
using NUnit.Framework;

namespace UnitTests.Geometry;

/// <summary>Reading the light parameter (kind 0x20) of a prim's ExtraParams (Brief 04 E2). Wire layout: Firestorm 26.5.0 <c>LLLightParams::unpack</c>.</summary>
[TestFixture]
public class ExtraParamsLightTests {
    private static readonly Guid Asset = Guid.Parse("12345678-9abc-def0-1234-56789abcdef0");

    internal static byte[] LightValue(byte r, byte g, byte b, byte intensity, float radius, float cutoff, float falloff) {
        var value = new byte[16];
        value[0] = r; value[1] = g; value[2] = b; value[3] = intensity;
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(4), radius);
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(8), cutoff);
        BinaryPrimitives.WriteSingleLittleEndian(value.AsSpan(12), falloff);
        return value;
    }

    internal static byte[] SculptValue(byte flags) {
        var value = new byte[17];
        Asset.TryWriteBytes(value, bigEndian: true, out _);
        value[16] = flags;
        return value;
    }

    internal static byte[] Blob(params (ushort Kind, byte[] Value)[] parameters) {
        var bytes = new List<byte> { (byte)parameters.Length };
        foreach (var (kind, value) in parameters) {
            bytes.AddRange(BitConverter.GetBytes(kind));
            bytes.AddRange(BitConverter.GetBytes(value.Length));
            bytes.AddRange(value);
        }
        return bytes.ToArray();
    }

    /// <summary>A blob holding one valid light parameter.</summary>
    internal static byte[] LightBlob(byte r = 255, byte g = 255, byte b = 255, byte intensity = 255, float radius = 10, float cutoff = 0, float falloff = 0.75f) =>
        Blob((0x20, LightValue(r, g, b, intensity, radius, cutoff, falloff)));

    [Test]
    public void AValidLightIsReadWithLinearBytesOver255() {
        Assert.That(ExtraParams.TryRead(Blob((0x20, LightValue(255, 128, 0, 51, 10.5f, 90, 0.75f))), out var sculpt, out var light), Is.True);
        Assert.That(sculpt, Is.Null);
        Assert.That(light, Is.EqualTo(new PrimLightParams(1f, 128 / 255f, 0f, 51 / 255f, 10.5f, 90f, 0.75f)));
    }

    [Test]
    public void NoLightParameterMeansNoLight() {
        Assert.That(ExtraParams.TryRead(ReadOnlySpan<byte>.Empty, out _, out var light), Is.True);
        Assert.That(light, Is.Null);
        Assert.That(ExtraParams.TryRead(Blob((0x10, new byte[16]), (0x40, new byte[28])), out _, out light), Is.True);
        Assert.That(light, Is.Null);
    }

    [Test]
    public void SculptAndLightTogetherInEitherOrder() {
        foreach (var blob in new[] {
                Blob((0x30, SculptValue(3)), (0x20, LightValue(10, 20, 30, 255, 5, 0, 1))),
                Blob((0x20, LightValue(10, 20, 30, 255, 5, 0, 1)), (0x10, new byte[16]), (0x30, SculptValue(3))) }) {
            Assert.That(ExtraParams.TryRead(blob, out var sculpt, out var light), Is.True);
            Assert.That(sculpt, Is.EqualTo(new SculptReference(Asset, 3, false, false)));
            Assert.That(light, Is.EqualTo(new PrimLightParams(10 / 255f, 20 / 255f, 30 / 255f, 1f, 5f, 0f, 1f)));
            // The sculpt-only reader sees the same sculpt and ignores the light.
            Assert.That(ExtraParams.TryRead(blob, out var only), Is.True);
            Assert.That(only, Is.EqualTo(sculpt));
        }
    }

    [Test]
    public void ALightBadlySizedOrNonFiniteIsIgnoredWithoutRefusingTheBlobOrTheSculpt() {
        var sculptEntry = (ushort)0x30;
        var bad = new Dictionary<string, byte[]> {
            ["short"] = new byte[15], ["long"] = new byte[17], ["empty"] = Array.Empty<byte>(),
            ["nan radius"] = LightValue(1, 2, 3, 4, float.NaN, 0, 0.5f), ["nan cutoff"] = LightValue(1, 2, 3, 4, 5, float.NaN, 0.5f),
            ["nan falloff"] = LightValue(1, 2, 3, 4, 5, 0, float.NaN), ["infinite radius"] = LightValue(1, 2, 3, 4, float.PositiveInfinity, 0, 0.5f),
            ["negative infinite falloff"] = LightValue(1, 2, 3, 4, 5, 0, float.NegativeInfinity),
        };
        foreach (var (name, value) in bad) {
            var blob = Blob((0x20, value), (sculptEntry, SculptValue(2)));
            Assert.That(ExtraParams.TryRead(blob, out var sculpt, out var light), Is.True, name);
            Assert.That(light, Is.Null, name);
            Assert.That(sculpt, Is.EqualTo(new SculptReference(Asset, 2, false, false)), name);
        }
    }

    [Test]
    public void OutOfRangeFiniteValuesAreClampedToTheViewersLimits() {
        Assert.That(ExtraParams.TryRead(Blob((0x20, LightValue(1, 1, 1, 255, 1e9f, 720, 99))), out _, out var light), Is.True);
        Assert.That(light, Is.EqualTo(new PrimLightParams(1 / 255f, 1 / 255f, 1 / 255f, 1f, 20f, 180f, 2f)));
        Assert.That(ExtraParams.TryRead(Blob((0x20, LightValue(1, 1, 1, 255, -3, -1, -0.5f))), out _, out light), Is.True);
        Assert.That(light.Value.Radius, Is.EqualTo(0f));
        Assert.That(light.Value.Cutoff, Is.EqualTo(0f));
        Assert.That(light.Value.Falloff, Is.EqualTo(0f));
    }

    [Test]
    public void TwoLightParametersAreAmbiguousSoNeitherCounts() {
        var blob = Blob((0x20, LightValue(1, 2, 3, 4, 5, 0, 1)), (0x20, LightValue(9, 9, 9, 9, 6, 0, 1)));
        Assert.That(ExtraParams.TryRead(blob, out _, out var light), Is.True);
        Assert.That(light, Is.Null);
    }

    [Test]
    public void TruncatedOrMisframedBlobsAreRefusedAsBefore() {
        var good = LightBlob();
        for (int length = 1; length < good.Length; ++length) {
            Assert.That(ExtraParams.TryRead(good.AsSpan(0, length), out _, out var light), Is.False, $"length {length}");
            Assert.That(light, Is.Null);
        }
        var trailing = new byte[good.Length + 1];
        good.CopyTo(trailing, 0);
        Assert.That(ExtraParams.TryRead(trailing, out _, out _), Is.False);
        // A parameter that claims more bytes than remain.
        var claims = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(claims.AsSpan(3), 17);
        Assert.That(ExtraParams.TryRead(claims, out _, out _), Is.False);
        // More parameters than the bound, and an oversized blob.
        Assert.That(ExtraParams.TryRead(new byte[] { 65 }, out _, out _), Is.False);
        Assert.That(ExtraParams.TryRead(new byte[65537], out _, out _), Is.False);
    }

    [Test]
    public void ASpoiledSculptStillRefusesTheBlobWhateverTheLightSays() {
        Assert.That(ExtraParams.TryRead(Blob((0x20, LightValue(1, 2, 3, 4, 5, 0, 1)), (0x30, new byte[16])), out _, out var light), Is.False);
        Assert.That(light, Is.Null);
        Assert.That(ExtraParams.TryRead(Blob((0x30, SculptValue(9)), (0x20, LightValue(1, 2, 3, 4, 5, 0, 1))), out _, out _), Is.False);
    }
}
