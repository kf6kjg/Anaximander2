using System;
using System.Collections.Immutable;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Rendering;

/// <summary>
/// The tangent vectors and data samples (ADR 0083): the per-triangle frame from the face's texture coordinates, the
/// viewer's <c>tangent_space_transform</c> for the normal map's own <c>KHR_texture_transform</c>, and what a fragment reads from each data texture.
/// The hand-worked expectations restate the viewer's rules (<c>pbropaqueF.glsl</c>: <c>B = sign * cross(N, T)</c>, green up the image; <c>textureUtilV.glsl</c>
/// 114-151).
/// </summary>
[TestFixture, Category("Rendering")]
public class PbrTangentTests {
    private static readonly Vec3 Up = new(0, 0, 1);

    private static void AssertVec(Vec3 actual, Vec3 expected, string message = null) {
        Assert.That((actual.X, actual.Y, actual.Z), Is.EqualTo((expected.X, expected.Y, expected.Z)).Within(1e-6), message);
    }

    // A flat triangle on the ground (z 0): (0,0), (1,0), (0,1) in x and y, with the given native coordinates.
    private static bool Tangent(TextureCoordinate a, TextureCoordinate b, TextureCoordinate c, out Vec3 tangent, out double sign) =>
        PbrTriangleFrame.TryTangent((0, 0, 0), (1, 0, 0), (0, 1, 0), a, b, c, Up, out tangent, out sign);

    private static TextureCoordinate Uv(double u, double v) => new(u, v);

    [Test]
    public void ANorthUpImageMapsGreenNorthAndTheTangentEastWithAPositiveSign() {
        // u east, v up the image toward the north (v = y; the face's native V is the viewer's, up the image). The viewer's tangent is east, its
        // bitangent (the V-up direction) north. ADR 0083 corrected an earlier sign: its tests took V to run down the image, and Firestorm's brick
        // relief on the dev grid (Map Lab Matériaux F8) showed the opposite.
        Assert.That(Tangent(Uv(0, 0), Uv(1, 0), Uv(0, 1), out var t, out var sign), Is.True);
        AssertVec(t, new Vec3(1, 0, 0)); Assert.That(sign, Is.EqualTo(1));
        Assert.That(PbrTriangleFrame.ApplyNormalTransform(t, sign, Up, PbrTransform.Default), Is.EqualTo((t, sign)), "the default transform leaves the frame");
    }

    [Test]
    public void AMirroredUCoordinateFlipsTheTangentAndTheSignAMirroredVOnlyTheSign() {
        // u west: the tangent follows the coordinate (dP/du points west) and the handedness is reversed.
        Assert.That(Tangent(Uv(1, 0), Uv(0, 0), Uv(1, 1), out var t, out var sign), Is.True);
        AssertVec(t, new Vec3(-1, 0, 0)); Assert.That(sign, Is.EqualTo(-1), "mirrored in u");
        // v down toward the south (v = 1 - y): the tangent is the same, the green axis points south, against cross(N, T).
        Assert.That(Tangent(Uv(0, 1), Uv(1, 1), Uv(0, 0), out t, out sign), Is.True);
        AssertVec(t, new Vec3(1, 0, 0)); Assert.That(sign, Is.EqualTo(-1), "mirrored in v");
        // Both mirrored is a rotation by half a turn: the handedness is the natural one again.
        Assert.That(Tangent(Uv(1, 1), Uv(0, 1), Uv(1, 0), out t, out sign), Is.True);
        AssertVec(t, new Vec3(-1, 0, 0)); Assert.That(sign, Is.EqualTo(1), "mirrored in both");
    }

    [Test]
    public void ATiltedFacesTangentLiesInItsPlaneAndDegenerateCoordinatesHaveNoTangent() {
        // A face leaning 45 degrees about the x axis: the tangent is projected into its plane and stays unit.
        double s = Math.Sqrt(0.5);
        var normal = new Vec3(0, -s, s);
        Assert.That(PbrTriangleFrame.TryTangent((0, 0, 0), (1, 0, 0), (0, s, s), Uv(0, 0), Uv(1, 0), Uv(0, 1), normal, out var t, out var sign), Is.True);
        Assert.That(t.Length, Is.EqualTo(1).Within(1e-12)); Assert.That(t.Dot(normal), Is.EqualTo(0).Within(1e-12));
        AssertVec(t, new Vec3(1, 0, 0)); Assert.That(sign, Is.EqualTo(1));
        // Equal coordinates at every vertex, or collinear ones: no gradient.
        Assert.That(Tangent(Uv(0.5, 0.5), Uv(0.5, 0.5), Uv(0.5, 0.5), out _, out _), Is.False);
        Assert.That(Tangent(Uv(0, 0), Uv(1, 1), Uv(2, 2), out _, out _), Is.False);
        Assert.That(Tangent(Uv(0, 0), Uv(double.NaN, 1), Uv(1, 0), out _, out _), Is.False);
    }

    [Test]
    public void TheNormalMapsTransformTurnsTheTangentAsTheViewersTangentSpaceTransformDoes() {
        var t = new Vec3(1, 0, 0); // bitangent B = sign * cross(N, T) = (0, 1, 0) for sign +1
        // A quarter turn: the viewer weights (cos, sin) = (0, 1), flips the y weight and takes -B.
        var (turned, sign) = PbrTriangleFrame.ApplyNormalTransform(t, 1, Up, PbrTransform.Default with { Rotation = (float)(Math.PI / 2) });
        AssertVec(turned, new Vec3(0, -1, 0)); Assert.That(sign, Is.EqualTo(1));
        // A half turn: -T. A three-quarter turn: +B.
        (turned, _) = PbrTriangleFrame.ApplyNormalTransform(t, 1, Up, PbrTransform.Default with { Rotation = (float)Math.PI });
        AssertVec(turned, new Vec3(-1, 0, 0));
        (turned, _) = PbrTriangleFrame.ApplyNormalTransform(t, 1, Up, PbrTransform.Default with { Rotation = (float)(3 * Math.PI / 2) });
        AssertVec(turned, new Vec3(0, 1, 0));
        // An eighth of a turn lies between T and -B.
        (turned, _) = PbrTriangleFrame.ApplyNormalTransform(t, 1, Up, PbrTransform.Default with { Rotation = (float)(Math.PI / 4) });
        AssertVec(turned, new Vec3(Math.Sqrt(0.5), -Math.Sqrt(0.5), 0));
        // A mirrored scale: the sign flips once per negative axis, and a negative x scale also flips the tangent (the weight's sign).
        (turned, sign) = PbrTriangleFrame.ApplyNormalTransform(t, 1, Up, PbrTransform.Default with { ScaleX = -1 });
        AssertVec(turned, new Vec3(-1, 0, 0)); Assert.That(sign, Is.EqualTo(-1));
        (turned, sign) = PbrTriangleFrame.ApplyNormalTransform(t, 1, Up, PbrTransform.Default with { ScaleY = -1 });
        AssertVec(turned, new Vec3(1, 0, 0)); Assert.That(sign, Is.EqualTo(-1));
        (turned, sign) = PbrTriangleFrame.ApplyNormalTransform(t, 1, Up, PbrTransform.Default with { ScaleX = -2, ScaleY = -3 });
        AssertVec(turned, new Vec3(-1, 0, 0)); Assert.That(sign, Is.EqualTo(1), "mirrored on both axes");
        // The scale's size and the offset do not matter, only its sign.
        (turned, sign) = PbrTriangleFrame.ApplyNormalTransform(t, 1, Up, PbrTransform.Default with { ScaleX = 7, ScaleY = 0.25f, OffsetX = 3 });
        AssertVec(turned, t); Assert.That(sign, Is.EqualTo(1));
        // A mirrored frame keeps its handedness through a rotation: B = sign * cross(N, T) is (0, -1, 0) for sign -1.
        (turned, sign) = PbrTriangleFrame.ApplyNormalTransform(t, -1, Up, PbrTransform.Default with { Rotation = (float)(Math.PI / 2) });
        AssertVec(turned, new Vec3(0, 1, 0)); Assert.That(sign, Is.EqualTo(-1));
    }

    private static Texture Single(byte r, byte g, byte b) =>
        new(ImmutableArray.Create(new TextureMip(1, 1, ImmutableArray.Create(r, g, b, (byte)255))), 1);

    private static PbrFragmentData Evaluate(PbrDataSampler data, PbrFaceShading shading, TextureCoordinate a, TextureCoordinate b, TextureCoordinate c) {
        // A 4 x 4 pixel triangle in the rasterizer's vertex order (A, C, B), counterclockwise as the rasterizer wants it.
        var frame = PbrTriangleFrame.Create(data, (0, 0, 0), (1, 0, 0), (0, 1, 0), a, b, c, Up,
            new PbrTriangleFrame.Point(0, 4), new PbrTriangleFrame.Point(0, 0), new PbrTriangleFrame.Point(4, 4), 16);
        return frame.Evaluate(shading, 0.25, 0.25);
    }

    [Test]
    public void AFragmentTakesItsNormalFromTheMapWithGreenUpTheImageAndRedAlongU() {
        var shading = new PbrFaceShading(0.5, 0.5, new Vec3(0, 0, 0), PbrLightPass.Deferred);
        TextureCoordinate a = Uv(0, 0), b = Uv(1, 0), c = Uv(0, 1); // north-up image: u east, v up the image toward the north
        PbrFragmentData At(byte r, byte g, byte bl) {
            var data = new PbrDataSampler(null, PbrTransform.Default, null, PbrTransform.Default, Single(r, g, bl), PbrTransform.Default);
            return Evaluate(data, shading with { Data = data }, a, b, c);
        }
        var flat = At(128, 128, 255).Normal; // (0.0039, 0.0039, 1) normalised: the map's flat texel is almost the geometric normal
        Assert.That(flat.Z, Is.GreaterThan(0.9999));
        var east = At(255, 128, 255).Normal;
        Assert.That(east.X, Is.EqualTo(Math.Sqrt(0.5)).Within(0.01)); Assert.That(east.Y, Is.EqualTo(0).Within(0.01));
        var north = At(128, 255, 255).Normal;
        Assert.That(north.Y, Is.EqualTo(Math.Sqrt(0.5)).Within(0.01), "green up the image is north when the image is north up"); Assert.That(north.X, Is.EqualTo(0).Within(0.01));
        Assert.That(At(0, 128, 255).Normal.X, Is.LessThan(-0.7)); Assert.That(At(128, 0, 255).Normal.Y, Is.LessThan(-0.7));
        // The same map on a mirrored face (u west) still tilts toward the viewer's tangent, which now points west.
        var mirroredData = new PbrDataSampler(null, PbrTransform.Default, null, PbrTransform.Default, Single(255, 128, 255), PbrTransform.Default);
        var west = Evaluate(mirroredData, shading with { Data = mirroredData }, Uv(1, 0), Uv(0, 0), Uv(1, 1)).Normal;
        Assert.That(west.X, Is.LessThan(-0.7), "red follows dP/du, which points west on a mirrored face");
        // Without a normal map the geometric normal is kept whatever the face's coordinates.
        var withoutMap = new PbrDataSampler(Single(255, 255, 255), PbrTransform.Default, null, PbrTransform.Default, null, PbrTransform.Default);
        AssertVec(Evaluate(withoutMap, shading with { Data = withoutMap }, a, b, c).Normal, Up);
    }

    [Test]
    public void TheMetallicRoughnessAndEmissiveTexelsScaleTheFactorsAsTheViewerDoes() {
        var shading = new PbrFaceShading(0.8, 0.5, new Vec3(1, 0.5, 0), PbrLightPass.Deferred);
        TextureCoordinate a = Uv(0, 1), b = Uv(1, 1), c = Uv(0, 0);
        // Red is occlusion (not scaled by anything), green times the roughness factor, blue times the metallic factor, emissive is the factor times the
        // linearised sRGB texel.
        var data = new PbrDataSampler(Single(51, 102, 204), PbrTransform.Default, Single(255, 128, 0), PbrTransform.Default, null, PbrTransform.Default);
        var fragment = Evaluate(data, shading with { Data = data }, a, b, c);
        Assert.That(fragment.Occlusion, Is.EqualTo(0.2).Within(1e-12));
        Assert.That(fragment.Roughness, Is.EqualTo(0.5 * 0.4).Within(1e-12));
        Assert.That(fragment.Metallic, Is.EqualTo(0.8 * 0.8).Within(1e-12));
        Assert.That(fragment.Emissive.X, Is.EqualTo(1 * 1).Within(1e-9));
        Assert.That(fragment.Emissive.Y, Is.EqualTo(0.5 * WaterFog.SrgbToLinear(128 / 255d)).Within(1e-9));
        Assert.That(fragment.Emissive.Z, Is.EqualTo(0));
        // A face with none of those textures keeps its factors, full occlusion and the geometric normal.
        var none = new PbrDataSampler(null, PbrTransform.Default, null, PbrTransform.Default, null, PbrTransform.Default);
        var plain = Evaluate(none, shading with { Data = none }, a, b, c);
        Assert.That((plain.Occlusion, plain.Metallic, plain.Roughness, plain.Emissive), Is.EqualTo((1d, 0.8, 0.5, new Vec3(1, 0.5, 0))));
        AssertVec(plain.Normal, Up);
    }

    [Test]
    public void TheNativeCoordinateIsRecoveredFromTheBaseColoursTransformAndAFaceThatCannotGiveItBackIsNotDrawn() {
        var shading = new PbrDataSampler(null, PbrTransform.Default, Single(255, 255, 255), PbrTransform.Default, null, PbrTransform.Default);
        foreach (var transform in new[] { PbrTransform.Default, new PbrTransform(0.25f, -0.5f, 2f, 3f, 0.6f), new PbrTransform(3f, 1f, -1.5f, 0.5f, -2.5f), new PbrTransform(0f, 0f, 1e5f, 1e-5f, 1f) }) {
            var material = PbrFaceMaterial.TryCreate(new PbrMaterialValues { Transforms = { [0] = transform } }, out var reason);
            Assert.That(material, Is.Not.Null, reason);
            var sampler = new FaceTextureSampler(Texture.DEFAULT, material, planar: false, shading);
            Assert.That(sampler.IsInvisible, Is.False);
            foreach (var (u, v) in new[] { (0d, 0d), (0.3, 0.9), (-1.25, 2.5), (7, -3) }) {
                var vertex = new MeshVertex(new Vector3(0, 0, 0), new Vector3(0, 0, 1), new Vector2((float)u, (float)v));
                var native = sampler.NativeOf(sampler.Transform(vertex, new Vector3(1, 1, 1)));
                Assert.That(native.U, Is.EqualTo((double)(float)u).Within(1e-6 * Math.Max(1, Math.Abs(u))), transform.ToString());
                Assert.That(native.V, Is.EqualTo((double)(float)v).Within(1e-6 * Math.Max(1, Math.Abs(v))), transform.ToString());
            }
        }
        // A base scale of zero on an axis loses that axis of the native coordinate: with data textures the face is not drawn, without them it is.
        var flatScale = PbrFaceMaterial.TryCreate(new PbrMaterialValues { Transforms = { [0] = PbrTransform.Default with { ScaleX = 0 } } }, out _);
        Assert.That(new FaceTextureSampler(Texture.DEFAULT, flatScale, planar: false, shading).IsInvisible, Is.True);
        Assert.That(new FaceTextureSampler(Texture.DEFAULT, flatScale, planar: false).IsInvisible, Is.False);
    }

    [Test]
    public void EachDataTextureHasItsOwnTransformInImageRows() {
        // Two texels side by side: left (u 0 to 0.5) red, right green. A scale of 2 samples twice the range, an offset of 0.5 swaps the halves.
        var texture = Texture.FromRgba(2, 1, new byte[] { 255, 0, 0, 255, 0, 255, 0, 255 }, default, 64, ignoreAlpha: true);
        var plain = new PbrDataSampler(null, PbrTransform.Default, texture, PbrTransform.Default, null, PbrTransform.Default);
        var shifted = new PbrDataSampler(null, PbrTransform.Default, texture, PbrTransform.Default with { OffsetX = 0.5f }, null, PbrTransform.Default);
        var one = new PbrFaceShading(0, 1, new Vec3(1, 1, 1), PbrLightPass.Deferred);
        TextureCoordinate a = Uv(0.1, 1), b = Uv(0.1, 1), c = Uv(0.1, 0.9);
        // A degenerate-looking triangle is fine for the emissive: every vertex samples u = 0.1 (the left texel) or, shifted by half, the right one.
        a = Uv(0.1, 0.9); b = Uv(0.2, 0.9); c = Uv(0.1, 0.8);
        Assert.That(Evaluate(plain, one with { Data = plain }, a, b, c).Emissive.X, Is.GreaterThan(0.99));
        Assert.That(Evaluate(shifted, one with { Data = shifted }, a, b, c).Emissive.Y, Is.GreaterThan(0.99));
    }
}
