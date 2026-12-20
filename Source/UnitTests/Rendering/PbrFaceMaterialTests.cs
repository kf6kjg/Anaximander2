using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0083: a PBR face made drawable from its effective material, its base colour texture transform
/// against the viewer's formula written out by hand, its coverage per alpha mode, the light stage's PBR branch and the stored values (kind 6).
/// </summary>
[TestFixture, Category("Rendering")]
public class PbrFaceMaterialTests {
    private static readonly Guid Base = Guid.Parse("0a0b0c0d-0e0f-1011-1213-141516171819");

    private static PbrMaterialValues Values(Action<PbrMaterialValues> edit = null) {
        var values = new PbrMaterialValues { Metallic = 0, Roughness = 1 };
        edit?.Invoke(values);
        return values;
    }

    private static PbrFaceMaterial Drawable(Action<PbrMaterialValues> edit = null) {
        var drawable = PbrFaceMaterial.TryCreate(Values(edit), out var reason);
        Assert.That(drawable, Is.Not.Null, reason);
        return drawable;
    }

    // ---- Factors and coverage ----

    [TestCase(0f, 0)] [TestCase(1f, 255)] [TestCase(0.5f, 128)] [TestCase(0.3f, 77)] [TestCase(0.6f, 153)] [TestCase(0.25f, 64)]
    [TestCase(-0.2f, 0)] [TestCase(1.5f, 255)] [TestCase(float.NaN, 0)]
    public void AFactorIsTheViewersRoundedByte(float value, int expected) =>
        // LLColor4U from LLColor4 (v4color.cpp 128-134): ll_round(value * 255), clamped.
        Assert.That(PbrFaceMaterial.FactorByte(value), Is.EqualTo((byte)expected));

    [TestCase(255, 0.5f, 128)] [TestCase(153, 0.5f, 213)] [TestCase(255, 0f, 1)] [TestCase(255, 1f, 255)] [TestCase(128, 0.25f, 128)]
    public void TheMaskThresholdIsTheSmallestPassingTexelByte(int factorAlpha, float cutoff, int expected) {
        byte t = PbrFaceMaterial.MaskThreshold((byte)factorAlpha, cutoff).Value;
        Assert.That(t, Is.EqualTo((byte)expected));
        // The shader discards basecolor.a < minimum_alpha (pbropaqueF.glsl): t passes and t - 1 does not.
        Assert.That(t / 255f * (factorAlpha / 255f), Is.GreaterThanOrEqualTo(cutoff));
        if (t > 1) Assert.That((t - 1) / 255f * (factorAlpha / 255f), Is.LessThan(cutoff));
    }

    [Test]
    public void AMaskNoTexelCanPassAndABlendWithFactorAlphaZeroAreNotDrawn() {
        Assert.That(PbrFaceMaterial.MaskThreshold(100, 0.5f), Is.Null, "100/255 can never reach 0.5");
        Assert.That(PbrFaceMaterial.TryCreate(Values(v => { v.AlphaMode = PbrMaterialValues.AlphaMask; v.BaseColor[3] = 0.3f; }), out var reason), Is.Null);
        Assert.That(reason, Is.Not.Null);
        // llvovolume.cpp 6334-6340: a blended face whose base colour alpha is 0 is not rendered (F10a).
        Assert.That(PbrFaceMaterial.TryCreate(Values(v => { v.AlphaMode = PbrMaterialValues.AlphaBlend; v.BaseColor[3] = 0.001f; }), out _), Is.Null);
        Assert.That(PbrFaceMaterial.TryCreate(Values(v => { v.AlphaMode = PbrMaterialValues.AlphaBlend; v.BaseColor[3] = 0.002f; }), out _), Is.Not.Null, "1/255 rounds up from 0.51");
        // An opaque face with factor alpha 0 is drawn: OPAQUE ignores alpha entirely (min_alpha -1, llfetchedgltfmaterial.cpp 71-94).
        Assert.That(PbrFaceMaterial.TryCreate(Values(v => v.BaseColor[3] = 0), out _), Is.Not.Null);
    }

    [Test]
    public void TheOverrideToNoneIdAndUnknownModesAreRefusedAndDataTexturesAreNamedNotRefused() {
        // A normal, metallic-roughness or emissive texture is drawn; the material names it and its transform.
        foreach (int slot in new[] { PbrMaterialValues.NormalSlot, PbrMaterialValues.MetallicRoughnessSlot, PbrMaterialValues.EmissiveSlot }) {
            var transform = PbrTransform.Default with { OffsetX = 0.25f, Rotation = 0.5f };
            var named = Drawable(v => { v.TextureIds[slot] = Base; v.Transforms[slot] = transform; });
            Assert.That((named.NormalTexture, named.MetallicRoughnessTexture, named.EmissiveTexture), Is.EqualTo(
                (slot == PbrMaterialValues.NormalSlot ? Base : Guid.Empty, slot == PbrMaterialValues.MetallicRoughnessSlot ? Base : Guid.Empty,
                 slot == PbrMaterialValues.EmissiveSlot ? Base : Guid.Empty)), "slot " + slot);
            Assert.That(slot == PbrMaterialValues.NormalSlot ? named.NormalTransform : slot == PbrMaterialValues.MetallicRoughnessSlot ? named.MetallicRoughnessTransform : named.EmissiveTransform,
                Is.EqualTo(transform));
            Assert.That(PbrFaceMaterial.TryCreate(Values(v => v.Transforms[slot] = PbrTransform.Default with { ScaleX = float.NaN }), out _), Is.Null, "a data texture's transform must be finite too");
        }
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot)
            Assert.That(PbrFaceMaterial.TryCreate(Values(v => v.TextureIds[slot] = PbrMaterialValues.OverrideToNoTexture), out _), Is.Null);
        Assert.That(PbrFaceMaterial.TryCreate(Values(v => v.AlphaMode = 3), out _), Is.Null);
        Assert.That(PbrFaceMaterial.TryCreate(Values(v => v.Transforms[0] = PbrTransform.Default with { Rotation = float.PositiveInfinity }), out _), Is.Null);
        // A base colour texture is drawn; so are the factors alone.
        var drawn = Drawable(v => { v.TextureIds[0] = Base; v.Metallic = 0.25f; v.Roughness = 2; v.Emissive[0] = 3; });
        Assert.That(drawn.BaseTexture, Is.EqualTo(Base));
        Assert.That((drawn.Shading.Metallic, drawn.Shading.Roughness, drawn.Shading.Emissive.X), Is.EqualTo((0.25, 1d, 3d)), "metallic and roughness clamp, emissive does not");
        Assert.That(drawn.Shading.Pass, Is.EqualTo(PbrLightPass.Deferred));
        Assert.That(Drawable(v => v.AlphaMode = PbrMaterialValues.AlphaBlend).Shading.Pass, Is.EqualTo(PbrLightPass.Forward), "BLEND is lit in the forward pass");
    }

    private static Texture Column(params (byte R, byte G, byte B, byte A)[] texels) {
        // A complete chain, smallest level first: the leading texels at each halving, then all of them (only the full level is sampled here).
        var levels = ImmutableArray.CreateBuilder<TextureMip>();
        for (int width = 1; width <= texels.Length; width *= 2)
            levels.Add(new TextureMip(width, 1, texels.Take(width).SelectMany(t => new[] { t.R, t.G, t.B, t.A }).ToImmutableArray()));
        return new Texture(levels.ToImmutable(), 1);
    }

    private static SKColor SampleAt(FaceTextureSampler sampler, int texel) {
        var level = sampler.Texture.Levels[^1];
        return sampler.Sample(level, (texel + 0.5) / level.Width, 0.5);
    }

    [Test]
    public void TheSampledColourIsTheTexelInLinearLightTimesTheFactorAndItsAlphaFollowsTheMode() {
        var texture = Column((200, 100, 40, 0), (200, 100, 40, 64), (200, 100, 40, 128), (200, 100, 40, 255));
        static byte Expected(byte texel, float factor) =>
            DisplayTransform.ToByte(WaterFog.LinearToSrgb(WaterFog.SrgbToLinear(texel / 255d) * (PbrFaceMaterial.FactorByte(factor) / 255d)));
        var opaque = new FaceTextureSampler(texture, Drawable(v => { v.BaseColor[0] = 0.5f; v.BaseColor[1] = 0.8f; v.BaseColor[2] = 1; v.BaseColor[3] = 0.2f; }), false);
        for (int i = 0; i < 4; ++i)
            Assert.That(SampleAt(opaque, i), Is.EqualTo(new SKColor(Expected(200, 0.5f), Expected(100, 0.8f), 40, 255)), "OPAQUE: alpha 255 whatever the texel and factor");
        Assert.That(opaque.IsInvisible, Is.False);
        // MASK: the texel's own alpha on the mask chain (the cut is the variant's, at the threshold); BLEND: texel alpha times factor alpha, rounded.
        var mask = new FaceTextureSampler(texture, Drawable(v => v.AlphaMode = PbrMaterialValues.AlphaMask), false);
        Assert.That(Enumerable.Range(0, 4).Select(i => SampleAt(mask, i).Alpha), Is.EqualTo(new byte[] { 0, 64, 128, 255 }));
        var blend = new FaceTextureSampler(texture, Drawable(v => { v.AlphaMode = PbrMaterialValues.AlphaBlend; v.BaseColor[3] = 0.5f; }), false);
        Assert.That(Enumerable.Range(0, 4).Select(i => SampleAt(blend, i).Alpha), Is.EqualTo(new byte[] { 0, 32, 64, 128 }));
        // A face every texel of which is clear draws nothing.
        var clear = Column((1, 2, 3, 0), (1, 2, 3, 1));
        Assert.That(new FaceTextureSampler(clear, Drawable(v => v.AlphaMode = PbrMaterialValues.AlphaBlend), false).IsInvisible, Is.True);
        Assert.That(new FaceTextureSampler(clear, Drawable(), false).IsInvisible, Is.False, "OPAQUE ignores the texture's alpha");
        // The sampler carries the face's factors for the light stage.
        Assert.That(blend.Pbr, Is.Not.Null);
        Assert.That(new FaceTextureSampler(texture, new Primitive.TextureEntry(UUID.Zero).DefaultTexture).Pbr, Is.Null, "a legacy face has none");
    }

    // ---- The base colour transform against the viewer's formula ----

    /// <summary>
    /// textureUtilV.glsl's texture_transform, written out by hand: the vertex coordinate (s, t) in the viewer's bottom-origin convention is flipped
    /// (t' = 1 - t), scaled, rotated by GLSL's column-major <c>mat3(cos, -sin, 0, sin, cos, 0, ...)</c>, offset, and flipped back. Returns the
    /// viewer's (s, t) after the transform.
    /// </summary>
    private static (double S, double T) Viewer(double s, double t, PbrTransform k) {
        double x = s, y = 1 - t;                                     // to the left-handed system
        x *= k.ScaleX; y *= k.ScaleY;                                // scale_mat
        double c = Math.Cos(k.Rotation), n = Math.Sin(k.Rotation);
        double rx = c * x + n * y, ry = -n * x + c * y;              // rotation_mat: columns (cos, -sin) and (sin, cos)
        rx += k.OffsetX; ry += k.OffsetY;                            // offset_mat
        return (rx, 1 - ry);                                         // back to the right-handed system
    }

    private static readonly PbrTransform[] Transforms = [
        PbrTransform.Default,
        new(0.25f, 0.1f, 1, 1, 0),                 // offset
        new(0, 0, 2, 3, 0),                        // scale
        new(0, 0, 1, 1, MathF.PI / 6),             // rotation
        new(0, 0, 1, 1, MathF.PI / 2),
        new(0.25f, 0.1f, 2, 3, MathF.PI / 6),      // all three (the F6 panel)
        new(-0.5f, 0.75f, -1, 0.5f, -1.2f),        // a mirror and a negative rotation
    ];

    [Test]
    public void TheBaseColourTransformIsTheViewersInImageRowCoordinates([Range(0, 6)] int which) {
        var transform = Transforms[which];
        var sampler = new FaceTextureSampler(Texture.DEFAULT, Drawable(v => { v.TextureIds[0] = Base; v.Transforms[0] = transform; }), false);
        foreach (var (s, t) in new[] { (0d, 0d), (1d, 0d), (0d, 1d), (1d, 1d), (0.3, 0.8), (0.75, 0.2), (0.5, 0.5) }) {
            var (vs, vt) = Viewer(s, t, transform);
            // Our vertex coordinates are image rows (V down): v = 1 - t, and the sampled image row is 1 - the viewer's final t.
            var ours = sampler.Transform(new MeshVertex(default, new Vector3(0, 0, 1), new Vector2((float)s, (float)(1 - t))), Vector3.One);
            Assert.That(ours.U, Is.EqualTo(vs).Within(1e-5), $"transform {which}, ({s}, {t}): u");
            Assert.That(ours.V, Is.EqualTo(1 - vt).Within(1e-5), $"transform {which}, ({s}, {t}): image row");
        }
    }

    [Test]
    public void APbrFaceIgnoresTheTextureEntrysRepeatsOffsetsAndRotation() {
        var sampler = new FaceTextureSampler(Texture.DEFAULT, Drawable(), planar: false);
        var ours = sampler.Transform(new MeshVertex(default, new Vector3(0, 0, 1), new Vector2(0.3f, 0.7f)), Vector3.One);
        Assert.That((ours.U, ours.V), Is.EqualTo((0.3d, (double)0.7f)).Using<(double, double)>((a, b) => Math.Abs(a.Item1 - b.Item1) < 1e-6 && Math.Abs(a.Item2 - b.Item2) < 1e-6 ? 0 : 1),
            "the default transform leaves the coordinate as it is");
    }

    // ---- The light stage ----

    [Test]
    public void TheLightStageShadesAPbrFragmentThroughThePbrModelStraightDown() {
        var frame = TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 });
        var grade = new LightGrade(frame, SceneLights.None);
        var face = Drawable(v => { v.Metallic = 1; v.Roughness = 0.4f; v.BaseColor[0] = 0.9f; }).Shading;
        var point = new SurfacePoint(100, 100, 30, SurfacePoint.Up, false, 0.25);
        var surface = new SKColor(230, 120, 60, 200);
        var direct = new PbrShade(frame, SceneLights.None).ShadeLinear(
            face.Sample(new Vec3(WaterFog.SrgbToLinear(230 / 255d), WaterFog.SrgbToLinear(120 / 255d), WaterFog.SrgbToLinear(60 / 255d)), SurfacePoint.Up),
            SurfacePoint.Up, 0.75, new Vec3(100, 100, 30), face.Pass);
        var linear = grade.ShadePbrLinear(surface, face, point);
        Assert.That((linear.X, linear.Y, linear.Z), Is.EqualTo((direct.X, direct.Y, direct.Z)).Using<(double, double, double)>((a, b) =>
            Math.Abs(a.Item1 - b.Item1) < 1e-9 && Math.Abs(a.Item2 - b.Item2) < 1e-9 && Math.Abs(a.Item3 - b.Item3) < 1e-9 ? 0 : 1));
        var shaded = grade.ShadePbr(surface, face, point);
        Assert.That(shaded.Alpha, Is.EqualTo(200), "alpha is kept");
        // Emissive is added whatever the shadow and is not affected by fullbright; the point's emissive flag is not read.
        var glowing = Drawable(v => { v.Emissive[0] = 1; v.BaseColor[0] = v.BaseColor[1] = v.BaseColor[2] = 0.05f; }).Shading;
        var night = new LightGrade(TestFrames.PitchBlack(), SceneLights.None);
        var dark = night.ShadePbr(new SKColor(10, 10, 10), glowing, point with { Shadow = 1 });
        Assert.That(dark.Red, Is.EqualTo(255)); Assert.That(dark.Green, Is.LessThan(40));
        Assert.That(night.ShadePbr(new SKColor(10, 10, 10), glowing, point with { Emissive = true }), Is.EqualTo(night.ShadePbr(new SKColor(10, 10, 10), glowing, point)));
    }

    // ---- The stored values (processed store kind 6) ----

    [Test]
    public void TheStoredValuesRoundTripAndAFactorsOnlyMaterialIsFortyFourBytes() {
        Assert.That(PbrMaterialDocument.TryReadJson(PbrWire.FullJson(PbrWire.TextureA, PbrWire.TextureB, PbrWire.MaterialA, PbrWire.MaterialB), out var full, out var reason), Is.True, reason);
        full.Transforms[0] = new PbrTransform(0.25f, 0.1f, 2, 3, 0.5f); full.DoubleSided = true;
        var bytes = PbrMaterialCodec.Encode(full);
        Assert.That(PbrMaterialCodec.Decode(bytes).ValueEquals(full), Is.True);
        var factors = Values(v => { v.BaseColor[0] = 0.3f; v.Emissive[2] = 0.7f; v.AlphaMode = PbrMaterialValues.AlphaMask; v.AlphaCutoff = 0.25f; });
        var small = PbrMaterialCodec.Encode(factors);
        Assert.That(small.Length, Is.EqualTo(44));
        Assert.That(PbrMaterialCodec.Decode(small).ValueEquals(factors), Is.True);
        Assert.That(small[0], Is.EqualTo(1), "format 1");
    }

    [Test]
    public void StoredValuesTheReaderWouldRefuseAreNeverReadBack() {
        var good = PbrMaterialCodec.Encode(Values());
        byte[] Edit(Action<byte[]> edit) { var copy = (byte[])good.Clone(); edit(copy); return copy; }
        Assert.Throws<InvalidDataException>(() => PbrMaterialCodec.Decode(good.AsSpan(0, good.Length - 1)), "truncated");
        Assert.Throws<InvalidDataException>(() => PbrMaterialCodec.Decode(good.Concat(new byte[] { 0 }).ToArray()), "trailing byte");
        Assert.Throws<InvalidDataException>(() => PbrMaterialCodec.Decode(Edit(b => b[0] = 2)), "unknown format");
        Assert.Throws<InvalidDataException>(() => PbrMaterialCodec.Decode(Edit(b => b[1] |= 0x08)), "reserved flag");
        Assert.Throws<InvalidDataException>(() => PbrMaterialCodec.Decode(Edit(b => b[2] = 3)), "unknown alpha mode");
        Assert.Throws<InvalidDataException>(() => PbrMaterialCodec.Decode(Edit(b => BitConverter.GetBytes(float.NaN).CopyTo(b, 4))), "NaN factor");
        Assert.Throws<InvalidDataException>(() => PbrMaterialCodec.Decode(Edit(b => BitConverter.GetBytes(1.5f).CopyTo(b, 4))), "factor over 1");
        Assert.Throws<InvalidDataException>(() => PbrMaterialCodec.Decode(Edit(b => b[1] |= 0x10)), "a texture flag without its id");
    }
}
