using System;
using System.Linq;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Geometry;

namespace UnitTests.Eep;

/// <summary>
/// Projectors as textured frustum lights (ADR 0047): the frustum from the prim's rotation and scale, the gate, the texel, the blur and fades,
/// the legacy ambiance and the ranking. Viewer evidence: Firestorm 26.5.0 <c>pipeline.cpp</c> <c>setupSpotLight</c>,
/// <c>class3/deferred/spotLightF.glsl</c> (legacy branch) and <c>class1/deferred/deferredUtil.glsl</c>.
/// </summary>
[TestFixture]
public class ProjectorTests {
    private static readonly Guid TextureId = ExtraParamsLightImageTests.Quadrants;
    private const double Tolerance = 1e-9;

    internal static Quaternion About(Vector3 axis, double degrees) {
        double half = degrees * Math.PI / 360;
        return new Quaternion((float)(axis.X * Math.Sin(half)), (float)(axis.Y * Math.Sin(half)), (float)(axis.Z * Math.Sin(half)), (float)Math.Cos(half));
    }

    internal static PrimLight ProjectorPrim(Vector3 position, Quaternion rotation, Vector3 scale, byte[] blob, Quaternion? root = null, Vector3 offset = default) =>
        new(Guid.NewGuid(), position, offset, root, blob, rotation, scale);

    private static SceneLight[] Lights(params PrimLight[] prims) => OBBRenderer.SceneLightsOf(prims, 10_000, default).ToArray();
    private static SceneLight One(PrimLight prim) => Lights(prim).Single();

    /// <summary>A projector 10 m above flat ground at z = 30, pointing straight down, square, FOV 1 rad, radius 20 (reach 30 m).</summary>
    private static SceneLight Down(float fov = 1f, float focus = 0f, float ambiance = 0f, Vector3? scale = null, Quaternion? rotation = null, float radius = 20) =>
        One(ProjectorPrim(new Vector3(128, 128, 40), rotation ?? Quaternion.Identity, scale ?? new Vector3(2, 2, 0.5f),
            ExtraParamsLightImageTests.ProjectorBlob(TextureId, fov, focus, ambiance, radius: radius)));

    private static void AssertNear(Vec3 actual, Vec3 expected, double tolerance = 1e-6) =>
        Assert.That(actual.Near(expected, tolerance), $"{actual} vs {expected}");

    // A 16 x 16 image in four quadrants, rows from the top: top-left red, top-right green, bottom-left blue, bottom-right yellow.
    internal static Texture QuadrantTexture(int size = 16) {
        var rgba = new byte[size * size * 4];
        for (int y = 0; y < size; ++y)
            for (int x = 0; x < size; ++x) {
                bool right = x >= size / 2, bottom = y >= size / 2;
                (byte r, byte g, byte b) = (right, bottom) switch {
                    (false, false) => ((byte)255, (byte)0, (byte)0), (true, false) => ((byte)0, (byte)255, (byte)0),
                    (false, true) => ((byte)0, (byte)0, (byte)255), _ => ((byte)255, (byte)255, (byte)0),
                };
                int i = (y * size + x) * 4;
                rgba[i] = r; rgba[i + 1] = g; rgba[i + 2] = b; rgba[i + 3] = 255;
            }
        return Texture.FromRgba(size, size, rgba);
    }

    // ---- frustum

    [Test]
    public void ADownwardSquareProjectorsFrustumFollowsTheViewer() {
        var light = Down();
        var p = light.Projector;
        Assert.That(p, Is.Not.Null);
        AssertNear(p.Forward, new Vec3(0, 0, -1));
        AssertNear(p.Right, new Vec3(1, 0, 0));
        AssertNear(p.Up, new Vec3(0, 1, 0));
        double near = 1 / Math.Tan(0.5);                                   // (scale.y / 2) / tan(fov / 2)
        Assert.That(p.Near, Is.EqualTo(near).Within(Tolerance));
        AssertNear(p.Origin, new Vec3(128, 128, 40 - 0.25 + near));        // behind the -Z face (z = 39.75) by near
        Assert.That(p.Far, Is.EqualTo(30 + near - 0.5).Within(Tolerance)); // 1.5 radius + near - scale.z, from the origin
        Assert.That(p.Aspect, Is.EqualTo(1).Within(Tolerance));
        Assert.That(p.Range, Is.EqualTo(29.5).Within(Tolerance));
        Assert.That(light.Size, Is.EqualTo(30));
    }

    [Test]
    public void TheAspectIsScaleXOverScaleYAndTheVerticalFovIsTheParameter() {
        var p = Down(fov: 0.8f, scale: new Vector3(4, 2, 1)).Projector;
        Assert.That(p.Aspect, Is.EqualTo(2).Within(Tolerance));
        Assert.That(p.Near, Is.EqualTo(1 / Math.Tan(0.4)).Within(1e-6));
        // On the ground 30.75 m along the axis from the origin, the lit rectangle spans tan(fov/2) * w either side north-south and twice that east-west.
        double w = p.Origin.Z - 30, halfY = Math.Tan(0.4) * w, halfX = 2 * halfY;
        Assert.That(p.TryProject(new Vec3(128 + halfX * 0.98, 128, 30), out double u, out double t), Is.True);
        Assert.That(u, Is.EqualTo(0.99).Within(1e-6));
        Assert.That(t, Is.EqualTo(0.5).Within(1e-9));
        Assert.That(p.TryProject(new Vec3(128 + halfX * 1.02, 128, 30), out _, out _), Is.False);
        Assert.That(p.TryProject(new Vec3(128, 128 + halfY * 0.98, 30), out _, out t), Is.True);
        Assert.That(t, Is.EqualTo(0.99).Within(1e-6));
        Assert.That(p.TryProject(new Vec3(128, 128 + halfY * 1.02, 30), out _, out _), Is.False);
    }

    [Test]
    public void TheAxisIsTheLocalMinusZTurnedByTheRotation() {
        // Pitched 90 degrees about +X: local -Z turns to +Y (north), local +Y to +Z.
        var pitched = Down(rotation: About(Vector3.UnitX, 90)).Projector;
        AssertNear(pitched.Forward, new Vec3(0, 1, 0));
        AssertNear(pitched.Right, new Vec3(1, 0, 0));
        AssertNear(pitched.Up, new Vec3(0, 0, 1));
        // Yawed 90 degrees about +Z and still pointing down: the image's horizontal axis now runs north.
        var yawed = Down(rotation: About(Vector3.UnitZ, 90)).Projector;
        AssertNear(yawed.Forward, new Vec3(0, 0, -1));
        AssertNear(yawed.Right, new Vec3(0, 1, 0));
        AssertNear(yawed.Up, new Vec3(-1, 0, 0));
        // Straight up.
        AssertNear(Down(rotation: About(Vector3.UnitX, 180)).Projector.Forward, new Vec3(0, 0, 1));
    }

    [Test]
    public void AChildsAxisCombinesItsRootsRotationAsItsPositionDoes() {
        // Root yawed 90 degrees about +Z; the child pitched 90 degrees about its own +X, 8 m along the root's +X.
        var root = About(Vector3.UnitZ, 90);
        var light = One(ProjectorPrim(new Vector3(100, 100, 40), About(Vector3.UnitX, 90), new Vector3(2, 2, 0.5f),
            ExtraParamsLightImageTests.ProjectorBlob(TextureId), root: root, offset: new Vector3(8, 0, 0)));
        Assert.That(light.X, Is.EqualTo(100).Within(1e-4));
        Assert.That(light.Y, Is.EqualTo(108).Within(1e-4));
        // The child alone would point north (+Y); turned by the root it points west.
        AssertNear(light.Projector.Forward, new Vec3(-1, 0, 0));
        AssertNear(light.Projector.Right, new Vec3(0, 1, 0));
        AssertNear(light.Projector.Up, new Vec3(0, 0, 1));
        // Exactly the geometry loop's composition: root * own, applied to the local axis.
        var rot = root * About(Vector3.UnitX, 90);
        var forward = new Vector3(0, 0, -1) * rot;
        AssertNear(light.Projector.Forward, new Vec3(forward.X, forward.Y, forward.Z));
    }

    // ---- the gate

    [Test]
    public void OnlyPointsInsideTheFrustumAndBeyondTheNearPlaneAreLit() {
        var light = Down();
        var lights = SceneLights.Create(new[] { light });
        var up = new Vec3(0, 0, 1);
        Assert.That(lights.Irradiance(128, 128, 30, up).X, Is.GreaterThan(0), "straight below");
        // Behind the projector (above the origin), beside it, and between the origin and the near plane: nothing.
        Assert.That(lights.Irradiance(128, 128, 44, new Vec3(0, 0, -1)), Is.EqualTo(default(Vec3)), "behind the origin");
        Assert.That(lights.Irradiance(128, 128, 40.5, new Vec3(0, 0, -1)), Is.EqualTo(default(Vec3)), "between the origin and the near plane");
        Assert.That(lights.Irradiance(128, 128, 39.9, new Vec3(0, 0, -1)), Is.EqualTo(default(Vec3)), "inside the prim, above its -Z face (the near plane)");
        Assert.That(lights.Irradiance(150, 128, 30, up), Is.EqualTo(default(Vec3)), "outside the side planes");
        Assert.That(lights.Irradiance(128, 150, 30, up), Is.EqualTo(default(Vec3)), "outside the side planes");
        // A point light of the same parameters lights all of these.
        var point = SceneLights.Create(new[] { light with { Projector = null } });
        Assert.That(point.Irradiance(150, 128, 30, up).X, Is.GreaterThan(0));
        Assert.That(point.Irradiance(128, 128, 44, new Vec3(0, 0, -1)).X, Is.GreaterThan(0));
    }

    [Test]
    public void TheFarPlaneSetsOnlyTheBlurAndTheSphereStillBoundsTheLight() {
        // Radius 4: reach 6 m, far 6 + near - 0.5 from the origin, that is 5.75 m below the centre. The viewer's shader never tests the far
        // plane, so a point beyond it but inside the sphere is lit (at the coarsest blur); one beyond the sphere is not.
        var light = Down(radius: 4);
        var lights = SceneLights.Create(new[] { light });
        double farBelowCentre = light.Projector.Far - (light.Projector.Origin.Z - 40);
        Assert.That(farBelowCentre, Is.EqualTo(5.75).Within(1e-9));
        Assert.That(lights.Irradiance(128, 128, 40 - 5.9, new Vec3(0, 0, 1)).X, Is.GreaterThan(0), "beyond far, inside the sphere");
        Assert.That(light.Projector.Blur(5.9), Is.EqualTo(1));
        Assert.That(lights.Irradiance(128, 128, 40 - 6.01, new Vec3(0, 0, 1)), Is.EqualTo(default(Vec3)), "beyond the sphere");
    }

    // ---- which prims are projectors

    [Test]
    public void ANullTextureIsAnOrdinaryPointLight() {
        var blob = ExtraParamsLightTests.Blob((0x20, ExtraParamsLightTests.LightValue(255, 255, 255, 255, 20, 0, 0.5f)),
            (0x40, ExtraParamsLightImageTests.ImageValue(Guid.Empty, 1f, 0f, 1f)));
        var withImage = One(ProjectorPrim(new Vector3(128, 128, 40), Quaternion.Identity, new Vector3(2, 2, 0.5f), blob));
        var plain = One(ProjectorPrim(new Vector3(128, 128, 40), Quaternion.Identity, new Vector3(2, 2, 0.5f),
            ExtraParamsLightTests.Blob((0x20, ExtraParamsLightTests.LightValue(255, 255, 255, 255, 20, 0, 0.5f)))));
        Assert.That(withImage.Projector, Is.Null);
        Assert.That(withImage, Is.EqualTo(plain));
        // A point light needs no rotation or scale.
        Assert.That(Lights(new PrimLight(Guid.NewGuid(), new Vector3(1, 2, 3), default, null, blob)), Has.Length.EqualTo(1));
    }

    [Test]
    public void NonFiniteValuesAZeroFovAndAMissingFrameGiveNoLight() {
        var at = new Vector3(128, 128, 40);
        var scale = new Vector3(2, 2, 0.5f);
        Assert.That(Lights(ProjectorPrim(at, Quaternion.Identity, scale, ExtraParamsLightImageTests.ProjectorBlob(TextureId, fov: float.NaN))), Is.Empty);
        Assert.That(Lights(ProjectorPrim(at, Quaternion.Identity, scale, ExtraParamsLightImageTests.ProjectorBlob(TextureId, focus: float.PositiveInfinity))), Is.Empty);
        Assert.That(Lights(ProjectorPrim(at, Quaternion.Identity, scale, ExtraParamsLightImageTests.ProjectorBlob(TextureId, ambiance: float.NaN))), Is.Empty);
        // FOV 0 puts the origin at infinity: the viewer lights nothing, and so does the map.
        Assert.That(Lights(ProjectorPrim(at, Quaternion.Identity, scale, ExtraParamsLightImageTests.ProjectorBlob(TextureId, fov: 0f))), Is.Empty);
        // A projector whose rotation or scale is unknown, or unusable, cannot be aimed: no light.
        Assert.That(Lights(new PrimLight(Guid.NewGuid(), at, default, null, ExtraParamsLightImageTests.ProjectorBlob(TextureId))), Is.Empty);
        Assert.That(Lights(ProjectorPrim(at, new Quaternion(0, 0, 0, 2), scale, ExtraParamsLightImageTests.ProjectorBlob(TextureId))), Is.Empty);
        // The light image alone is no light.
        Assert.That(Lights(ProjectorPrim(at, Quaternion.Identity, scale,
            ExtraParamsLightTests.Blob((0x40, ExtraParamsLightImageTests.ImageValue(TextureId, 1f, 0f, 0f))))), Is.Empty);
        // Out-of-range values are used as they are (Halcyon clamps FOV to 0..3 but the viewer does not).
        Assert.That(Lights(ProjectorPrim(at, Quaternion.Identity, scale, ExtraParamsLightImageTests.ProjectorBlob(TextureId, fov: 3f, focus: -40f, ambiance: 3f))), Has.Length.EqualTo(1));
    }

    // ---- the texture

    [Test]
    public void TheImageLiesUprightSeenFromAboveAlongTheLocalAxes() {
        // The viewer's projector matrix maps light-space +X to u (left to right) and +Y to t, which runs from the bottom row of the image
        // (viewer images are decoded bottom up). Pointing down with no rotation, local +X is east and +Y north: the image reads upright on the
        // north-up map, unmirrored. Focus far beyond the ground keeps it sharp.
        var image = ProjectorTexture.From(QuadrantTexture());
        var lights = SceneLights.Create(new[] { Down(focus: 100) }).WithProjectorTextures(_ => image);
        var up = new Vec3(0, 0, 1);
        static string Hue(Vec3 c) => c.X > 0 && c.Y > 0 && c.Z == 0 ? "yellow" : c.X > 0 && c.Y == 0 && c.Z == 0 ? "red"
            : c.Y > 0 && c.X == 0 && c.Z == 0 ? "green" : c.Z > 0 && c.X == 0 && c.Y == 0 ? "blue" : c.ToString();
        Assert.That(Hue(lights.Irradiance(126, 130, 30, up)), Is.EqualTo("red"), "north-west: top left");
        Assert.That(Hue(lights.Irradiance(130, 130, 30, up)), Is.EqualTo("green"), "north-east: top right");
        Assert.That(Hue(lights.Irradiance(126, 126, 30, up)), Is.EqualTo("blue"), "south-west: bottom left");
        Assert.That(Hue(lights.Irradiance(130, 126, 30, up)), Is.EqualTo("yellow"), "south-east: bottom right");

        // Yawed 90 degrees (local +X north, +Y west): the image turns with the prim.
        var turned = SceneLights.Create(new[] { Down(focus: 100, rotation: About(Vector3.UnitZ, 90)) }).WithProjectorTextures(_ => image);
        Assert.That(Hue(turned.Irradiance(126, 130, 30, up)), Is.EqualTo("green"), "north-west: top right");
        Assert.That(Hue(turned.Irradiance(130, 130, 30, up)), Is.EqualTo("yellow"), "north-east: bottom right");
        Assert.That(Hue(turned.Irradiance(126, 126, 30, up)), Is.EqualTo("red"), "south-west: top left");
        Assert.That(Hue(turned.Irradiance(130, 126, 30, up)), Is.EqualTo("blue"), "south-east: bottom left");
    }

    [Test]
    public void TheTexelIsLinearColourTimesNdotLTimesTheLegacyAttenuation() {
        var image = ProjectorTexture.From(QuadrantTexture());
        var light = Down(focus: 100);
        var lights = SceneLights.Create(new[] { light }).WithProjectorTextures(_ => image);
        // Straight below the centre, 10 m down, facing up: n.l toward the origin is 1 there.
        var at = new Vec3(129.5, 126.5, 30);
        var toOrigin = (light.Projector.Origin - at).Normalized();
        double atten = light.Attenuation((new Vec3(128, 128, 40) - at).Length);
        var expected = new Vec3(1, 1, 0) * (toOrigin.Z * atten); // yellow, linear 1, opaque, sharp, far from the border
        AssertNear(lights.Irradiance(at.X, at.Y, at.Z, new Vec3(0, 0, 1)), expected, 1e-9);
    }

    [Test]
    public void AMissingImageProjectsTheViewersGreyConstant() {
        Assert.That(ProjectorTexture.Grey.IsGrey, Is.True);
        Assert.That(ProjectorTexture.Grey.ViewerWidth, Is.EqualTo(128));
        Assert.That(ProjectorTexture.Grey.MipCount, Is.EqualTo(7));
        foreach (double lod in new[] { 0, 3.5, 7 }) {
            var (srgb, alpha) = ProjectorTexture.Grey.Sample(0.3, 0.8, lod);
            AssertNear(srgb, new Vec3(127 / 255d, 127 / 255d, 127 / 255d), 1e-12);
            Assert.That(alpha, Is.EqualTo(1));
        }
        // An unbound projector (null texture object) projects the same grey.
        var light = Down(focus: 100);
        var unbound = SceneLights.Create(new[] { light });
        var grey = unbound.WithProjectorTextures(_ => ProjectorTexture.Grey);
        var missing = unbound.WithProjectorTextures(_ => null);
        var expected = grey.Irradiance(129, 127, 30, new Vec3(0, 0, 1));
        Assert.That(expected.X, Is.GreaterThan(0));
        Assert.That(expected.X, Is.EqualTo(expected.Y));
        Assert.That(unbound.Irradiance(129, 127, 30, new Vec3(0, 0, 1)), Is.EqualTo(expected));
        Assert.That(missing.Irradiance(129, 127, 30, new Vec3(0, 0, 1)), Is.EqualTo(expected));
    }

    [Test]
    public void TheMipCountIsLog2OfTheViewersWidth() {
        Assert.That(ProjectorTexture.From(QuadrantTexture(16)).MipCount, Is.EqualTo(4));
        Assert.That(ProjectorTexture.From(QuadrantTexture(8)).ViewerWidth, Is.EqualTo(8));
        // The kept chain stops at 32 texels; such a chain stands for an image of the assumed 512 texels.
        var capped = ProjectorTexture.From(QuadrantTexture(64));
        Assert.That(capped.ViewerWidth, Is.EqualTo(ProjectorTexture.AssumedLargestAxis));
        Assert.That(capped.MipCount, Is.EqualTo(9));
        Assert.That(ProjectorTexture.From(new Texture(System.Drawing.Color.Red)).MipCount, Is.EqualTo(0));
    }

    [Test]
    public void TheBlurGrowsFromTheFocusToTheFarPlaneAndPicksTheLevel() {
        var p = Down(focus: 4).Projector;
        Assert.That(p.Blur(3), Is.EqualTo(0));
        Assert.That(p.Blur(4), Is.EqualTo(0));
        Assert.That(p.Blur(4 + p.Range / 2), Is.EqualTo(0.5).Within(1e-12));
        Assert.That(p.Blur(4 + p.Range), Is.EqualTo(1).Within(1e-12));
        Assert.That(p.Blur(100), Is.EqualTo(1));
        // Level 0 is the full image, the mip count the 1 x 1 average; between them trilinear.
        var image = ProjectorTexture.From(QuadrantTexture(16));
        AssertNear(image.Sample(0.25, 0.75, 0).Srgb, new Vec3(1, 0, 0), 1e-12);    // inside the red (top-left) quadrant
        var average = new Vec3(127 / 255d, 127 / 255d, 63 / 255d);                       // the four colours' average, as the chain quantizes it
        AssertNear(image.Sample(0.25, 0.75, 4).Srgb, average, 1e-12);
        var halfway = image.Sample(0.25, 0.75, 3.5).Srgb;                               // halfway between the 2 x 2 level and the average
        AssertNear(halfway, Vec3.Lerp(image.Sample(0.25, 0.75, 3).Srgb, average, 0.5), 1e-12);
        // And in the light: a point at the focus distance is sharp, one at the far plane is the average.
        var sharp = SceneLights.Create(new[] { Down(focus: 10) }).WithProjectorTextures(_ => image).Irradiance(126.5, 129.5, 30, new Vec3(0, 0, 1));
        Assert.That(sharp.Y, Is.EqualTo(0));
        Assert.That(sharp.Z, Is.EqualTo(0));
        var blurred = SceneLights.Create(new[] { Down(focus: -20) }).WithProjectorTextures(_ => image).Irradiance(126.5, 129.5, 30, new Vec3(0, 0, 1));
        Assert.That(blurred.Y, Is.GreaterThan(0));
        Assert.That(blurred.Z, Is.GreaterThan(0));
    }

    [Test]
    public void TheDiffuseTexelFadesTowardTheBorderOnlyAsItBlurs() {
        Assert.That(Projector.EdgeFade(0.001, 0.5, 0), Is.EqualTo(1), "sharp: no fade");
        Assert.That(Projector.EdgeFade(0.125, 0.5, 1), Is.EqualTo(0.5).Within(1e-12), "fully blurred: the outer quarter fades");
        Assert.That(Projector.EdgeFade(0.5, 0.5, 1), Is.EqualTo(1));
        Assert.That(Projector.EdgeFade(0.5, 0.9375, 0.25), Is.EqualTo(0.5).Within(1e-12), "a quarter blurred: the outer eighth");
        Assert.That(Projector.EdgeFade(0.5, 0.5, 0.75), Is.EqualTo(1));
        Assert.That(Projector.RadialFade(0.5, 0.5), Is.EqualTo(1));
        Assert.That(Projector.RadialFade(0.75, 0.5), Is.EqualTo(0.75).Within(1e-12));
        Assert.That(Projector.RadialFade(1, 0.5), Is.EqualTo(0));
        Assert.That(Projector.RadialFade(0.9, 0.9), Is.EqualTo(0));
    }

    [Test]
    public void TheLegacyAmbianceLightsOnlySurfacesFacingAwayFromTheOrigin() {
        // The amount: ambiance x (n.l/2 + 1/2 + 1 + (n.l)^2/2 + 1/2) x attenuation, capped at 1 - n.l x attenuation.
        Assert.That(Projector.AmbianceAmount(1, Projector.MinFacing, 0.5), Is.EqualTo(1 - Projector.MinFacing * 0.5).Within(1e-15), "capped");
        Assert.That(Projector.AmbianceAmount(0.2, Projector.MinFacing, 1), Is.EqualTo(0.2 * (2 + Projector.MinFacing * 0.5 + Projector.MinFacing * Projector.MinFacing * 0.5)).Within(1e-15));
        Assert.That(Projector.AmbianceAmount(0.2, 1, 1), Is.EqualTo(0), "facing the origin the cap 1 - lit is 0 at attenuation 1");
        Assert.That(Projector.AmbianceAmount(0.2, 1, 0.25), Is.EqualTo(0.6 * 0.25).Within(1e-15));

        var dim = Down(ambiance: 0, focus: 100);
        var bright = Down(ambiance: 1, focus: 100);
        // Facing the origin (a floor under a downward projector): the ambiance adds nothing.
        var a = SceneLights.Create(new[] { dim }).Irradiance(128.5, 127.5, 30, new Vec3(0, 0, 1));
        var b = SceneLights.Create(new[] { bright }).Irradiance(128.5, 127.5, 30, new Vec3(0, 0, 1));
        Assert.That(b, Is.EqualTo(a));
        // Facing away (a downward normal, as under a shelf): the diffuse term is the shader's floor n.l = 1e-6, the ambiance is the coarsest
        // texel (the viewer's grey here) faded radially, times the amount.
        var at = new Vec3(128, 128, 30);
        var back = new Vec3(0, 0, -1);
        double atten = bright.Attenuation(10);
        var l = (bright.Projector.Origin - at).Normalized();
        double nl = Math.Clamp(back.Dot(l), Projector.MinFacing, 1), weight = Math.Max(-back.Dot(l), 0);
        double grey = WaterFog.SrgbToLinear(127 / 255d);
        double expected = grey * nl * atten + grey * Projector.AmbianceAmount(1, nl, atten) * weight;
        var lit = SceneLights.Create(new[] { bright }).Irradiance(at.X, at.Y, at.Z, back);
        Assert.That(lit.X, Is.EqualTo(expected).Within(1e-12));
        Assert.That(lit.X, Is.GreaterThan(0.5 * grey * atten));
        Assert.That(SceneLights.Create(new[] { dim }).Irradiance(at.X, at.Y, at.Z, back).X, Is.EqualTo(grey * nl * atten).Within(1e-15));
        // Side-on (n.l = 0): neither term, beyond the floor.
        Assert.That(SceneLights.Create(new[] { bright }).Irradiance(at.X, at.Y, at.Z, new Vec3(1, 0, 0)).X, Is.LessThan(1e-5));
    }

    // ---- the cap

    [Test]
    public void AProjectorRanksAsThePointLightItWouldBeSoTheKeptSetDoesNotChange() {
        var light = Down(fov: 0.2f);
        Assert.That(light.Power, Is.EqualTo((light with { Projector = null }).Power));
        // With more lights than the cap, exactly the lights a point-light reading would keep are kept, projector or not.
        var points = Enumerable.Range(0, SceneLights.MaxLights).Select(i => SceneLight.From(10 + i, 10, 30, new PrimLightParams(1, 1, 1, 1, 15 + i % 7, 0, 0.5f))).ToArray();
        var offered = points.Append(light).Append(Down(fov: 2.5f, radius: 5)).ToArray();
        var kept = SceneLights.Create(offered);
        var asPoints = SceneLights.Create(offered.Select(l => l with { Projector = null }));
        Assert.That(kept.Lights.Select(l => l with { Projector = null }), Is.EqualTo(asPoints.Lights));
        Assert.That(kept.Lights.Count(l => l.Projector != null), Is.EqualTo(1), "the bright narrow projector is kept, the dim wide one is not");
        Assert.That(kept.Dropped, Is.EqualTo(asPoints.Dropped));
    }

    [Test]
    public void TheSumDoesNotDependOnTheOrderTheProjectorsWereRead() {
        var image = ProjectorTexture.From(QuadrantTexture());
        var lights = new[] { Down(focus: 3), Down(fov: 0.6f, ambiance: 0.5f), Down(rotation: About(Vector3.UnitZ, 30)), Down() with { Projector = null } };
        var forward = SceneLights.Create(lights).WithProjectorTextures(_ => image);
        var backward = SceneLights.Create(lights.Reverse()).WithProjectorTextures(_ => image);
        foreach (var (x, y) in new[] { (128.3, 127.1), (125.0, 131.0), (131.5, 124.5) })
            Assert.That(backward.Irradiance(x, y, 30, new Vec3(0, 0, 1)), Is.EqualTo(forward.Irradiance(x, y, 30, new Vec3(0, 0, 1))));
        Assert.That(forward.ProjectorTextureIds, Is.EqualTo(new[] { TextureId }));
    }
}
