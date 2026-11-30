using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Anaximander;
using Anaximander.Eep;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Geometry;

namespace UnitTests.Eep;

/// <summary>
/// Projector shadow maps (ADR 0047, Brief 04 stage P2): a perspective depth raster from each projector over the render's triangles and
/// the terrain (Firestorm 26.5.0 <c>pipeline.cpp</c> <c>generateSunShadow</c>/<c>renderShadow</c>, <c>shadowUtil.glsl</c>
/// <c>sampleSpotShadow</c>), and its use on the diffuse term only.
/// </summary>
[TestFixture]
public class ProjectorShadowTests {
    private const double Ground = 30;
    private static readonly Vec3 Up = new(0, 0, 1);
    private static readonly Func<double, double, double> Flat = (_, _) => Ground;

    private static SceneLight Light(Vector3 at, Quaternion? rotation = null, float fov = 1f, float radius = 20, float ambiance = 0, Guid? id = null) =>
        OBBRenderer.SceneLightsOf(new[] { new DataReader.PrimLight(id ?? Guid.NewGuid(), at, default, null,
            ExtraParamsLightImageTests.ProjectorBlob(ExtraParamsLightImageTests.Quadrants, fov, 100, ambiance, radius: radius), rotation ?? Quaternion.Identity,
            new Vector3(0.5f, 0.5f, 0.1f)) }, 10_000, default).Single();

    private static Projector Down(float x = 128, float y = 128, float z = 40, float radius = 20) => Light(new Vector3(x, y, z), radius: radius).Projector;

    /// <summary>The 12 outward-facing triangles of an axis-aligned box.</summary>
    internal static IEnumerable<ShadowCaster> Box(Vec3 centre, Vec3 size, Guid? prim = null, FaceTextureSampler sampler = null) {
        var h = size * 0.5;
        Vec3 P(int sx, int sy, int sz) => new(centre.X + sx * h.X, centre.Y + sy * h.Y, centre.Z + sz * h.Z);
        // Each face as two triangles, counterclockwise seen from outside.
        var faces = new (Vec3, Vec3, Vec3, Vec3)[] {
            (P(-1, -1, 1), P(1, -1, 1), P(1, 1, 1), P(-1, 1, 1)),       // top
            (P(-1, 1, -1), P(1, 1, -1), P(1, -1, -1), P(-1, -1, -1)),   // bottom
            (P(1, -1, -1), P(1, 1, -1), P(1, 1, 1), P(1, -1, 1)),       // east
            (P(-1, 1, -1), P(-1, -1, -1), P(-1, -1, 1), P(-1, 1, 1)),   // west
            (P(1, 1, -1), P(-1, 1, -1), P(-1, 1, 1), P(1, 1, 1)),       // north
            (P(-1, -1, -1), P(1, -1, -1), P(1, -1, 1), P(-1, -1, 1)),   // south
        };
        var uv = new[] { new TextureCoordinate(0, 1), new TextureCoordinate(1, 1), new TextureCoordinate(1, 0), new TextureCoordinate(0, 0) };
        foreach (var (a, b, c, d) in faces) {
            yield return new ShadowCaster(prim ?? Guid.Empty, a, b, c, sampler, uv[0], uv[1], uv[2]);
            yield return new ShadowCaster(prim ?? Guid.Empty, a, c, d, sampler, uv[0], uv[2], uv[3]);
        }
    }

    private static ProjectorShadowMap Map(Projector projector, IEnumerable<ShadowCaster> casters, Func<double, double, double> terrain = null,
            ProjectorShadowBudget budget = null) =>
        ProjectorShadowMap.Build(projector, casters.ToArray(), terrain, budget ?? new ProjectorShadowBudget(), CancellationToken.None);

    [Test]
    public void TheMapSpansTheViewersShadowFrustum() {
        var p = Down();
        var map = Map(p, Array.Empty<ShadowCaster>());
        Assert.That(map.Near, Is.EqualTo(p.Near + 0.01).Within(1e-12), "near = dist + 0.01");
        Assert.That(map.Far, Is.EqualTo(p.Near + 30).Within(1e-12), "far = dist + 1.5 radius");
        Assert.That(map.Casters, Is.Zero);
        Assert.That(map.DepthAt(128, 128), Is.EqualTo(float.PositiveInfinity));
        Assert.That(map.Visibility(new Vec3(128, 128, Ground), Up), Is.EqualTo(1));
    }

    [Test]
    public void ABoxBetweenTheProjectorAndTheGroundShadowsTheGroundBehindItAndNotItsOwnTop() {
        var p = Down();
        var map = Map(p, Box(new Vec3(128, 128, 33), new Vec3(2, 2, 2)), Flat);
        Assert.That(map.Visibility(new Vec3(128, 128, Ground), Up), Is.EqualTo(0), "straight below the box");
        // The box top (34 m, 1 m either side) projects from the origin onto the ground at 30 m about 1.62 m either side.
        double scale = (p.Origin.Z - Ground) / (p.Origin.Z - 34);
        Assert.That(scale, Is.EqualTo(1.62).Within(0.01));
        Assert.That(map.Visibility(new Vec3(128 + 1.4, 128, Ground), Up), Is.EqualTo(0));
        Assert.That(map.Visibility(new Vec3(128 + 1.7, 128, Ground), Up), Is.EqualTo(1));
        Assert.That(map.Visibility(new Vec3(128, 128 - 1.7, Ground), Up), Is.EqualTo(1));
        // A point of the box's lit top is not shadowed by its own surface (no sampling-mismatch acne), nor is the ground anywhere else in the frustum.
        foreach (double dx in new[] { -0.9, -0.3, 0, 0.4, 0.9 })
            Assert.That(map.Visibility(new Vec3(128 + dx, 128 + dx / 2, 34), Up), Is.EqualTo(1), $"top {dx}");
        for (double x = 123; x <= 133; x += 0.37)
            for (double y = 123; y <= 133; y += 0.41)
                if (Math.Abs(x - 128) > 1.7 || Math.Abs(y - 128) > 1.7)
                    Assert.That(map.Visibility(new Vec3(x, y, Ground), Up), Is.EqualTo(1), $"{x},{y}");
    }

    [Test]
    public void AShadowTouchesItsCasterWithoutPeterPanning() {
        // A 2 m cube standing on the ground east of the axis: the light passes over it, so its shadow starts at its own far edge.
        var p = Down();
        var map = Map(p, Box(new Vec3(131, 128, 31), new Vec3(2, 2, 2)), Flat);
        Assert.That(map.Visibility(new Vec3(132.05, 128, Ground), Up), Is.LessThan(0.5), "5 cm past the box");
        Assert.That(map.Visibility(new Vec3(132.5, 128, Ground), Up), Is.EqualTo(0));
        Assert.That(map.Visibility(new Vec3(129.7, 128, Ground), Up), Is.EqualTo(1), "on the lit side");
        // Its west face, facing the light, is lit, not shadowed by itself.
        Assert.That(map.Visibility(new Vec3(130, 128, 31), new Vec3(-1, 0, 0)), Is.EqualTo(1));
    }

    [Test]
    public void APointOfFlatOrSlopedGroundIsNeverShadowedByItsOwnSurfaceAtAnyAngle() {
        foreach (double tilt in new[] { 0, 30, 60, 80 }) {
            // Tilted about +X toward the north: the light reaches the ground ever more obliquely.
            var p = Light(new Vector3(128, 128, 34), ProjectorTests.About(Vector3.UnitX, tilt), fov: 1.2f).Projector;
            foreach (var (slope, name) in new[] { (0.0, "flat"), (0.3, "sloped") }) {
                Func<double, double, double> terrain = (x, y) => Ground + slope * (x - 128);
                var map = Map(p, Array.Empty<ShadowCaster>(), terrain);
                var normal = new Vec3(-slope, 0, 1).Normalized();
                int lit = 0, tested = 0;
                for (double x = 100; x <= 156; x += 0.53)
                    for (double y = 100; y <= 156; y += 0.47) {
                        var point = new Vec3(x, y, terrain(x, y));
                        if (!p.TryProject(point, out _, out _) || (point - p.Centre).Length >= p.Size) continue;
                        ++tested;
                        if (map.Visibility(point, normal) == 1) ++lit;
                    }
                Assert.That(tested, Is.GreaterThan(100), $"{tilt} {name}");
                Assert.That(lit, Is.EqualTo(tested), $"tilt {tilt}, {name}: shadowed by its own surface (sampling-mismatch acne)");
            }
        }
    }

    [Test]
    public void AProjectorUnderAnEaveIsNotBlockedByTheRoofAboveIt() {
        // Halcyon's lab case 11, in shape: a 12 x 12 x 0.3 m roof, underside 4 m up; the projector 0.5 m under it, 1.5 m inside the north edge,
        // turned 45 degrees about X so its -Z points down and north past the eave. A height field would put everything under the roof's top in
        // its shadow, the projector included; the depth map sees nothing between the projector and the ground beyond the eave.
        var roof = Box(new Vec3(128, 128, Ground + 4.15), new Vec3(12, 12, 0.3)).ToList();
        var posts = new[] { (-5.5, -5.5), (5.5, -5.5), (-5.5, 5.5), (5.5, 5.5) }
            .SelectMany(o => Box(new Vec3(128 + o.Item1, 128 + o.Item2, Ground + 2), new Vec3(0.4, 0.4, 4)));
        var light = Light(new Vector3(128, 132.5f, (float)Ground + 3.5f), ProjectorTests.About(Vector3.UnitX, 45), radius: 15);
        var p = light.Projector;
        var map = Map(p, roof.Concat(posts), Flat);
        int lit = 0;
        for (double y = 133; y <= 150; y += 0.5) {
            var point = new Vec3(128, y, Ground);
            if (!p.TryProject(point, out _, out _)) continue;
            Assert.That(map.Visibility(point, Up), Is.EqualTo(1), $"ground at y {y}");
            ++lit;
        }
        Assert.That(lit, Is.GreaterThan(10));
        Assert.That(map.Casters, Is.Zero, "nothing of the roof or its posts faces the projector inside its frustum");
        var heightShadow = HeightShadowPlaneOver(roof);
        Assert.That(heightShadow, Is.GreaterThan(light.Z), "a height field would put the projector itself under the roof's top");
    }

    // The top of the highest caster over the projector's own column, what a top-down height field holds there.
    private static double HeightShadowPlaneOver(IEnumerable<ShadowCaster> casters) => casters.Max(c => Math.Max(c.A.Z, Math.Max(c.B.Z, c.C.Z)));

    [Test]
    public void ACasterBehindTheProjectorOrBeyondItsFarPlaneDoesNotCast() {
        var p = Down();
        // Above a downward projector: behind its origin.
        var behind = Map(p, Box(new Vec3(128, 128, 45), new Vec3(4, 4, 1)), Flat);
        Assert.That(behind.Visibility(new Vec3(128, 128, Ground), Up), Is.EqualTo(1));
        // Between the origin and the shadow near plane (inside the projector's own prim): clipped.
        var inside = Map(p, Box(new Vec3(128, 128, 40), new Vec3(0.3, 0.3, 0.05)), Flat);
        Assert.That(inside.Visibility(new Vec3(128, 128, Ground), Up), Is.EqualTo(1));
        // Beyond far (dist + 1.5 radius): nothing is written. A short-reach projector over a deep pit.
        var shortReach = Down(radius: 4);
        var deep = Map(shortReach, Box(new Vec3(128, 128, 40 - shortReach.Near - 7), new Vec3(4, 4, 0.2)));
        Assert.That(Enumerable.Range(0, ProjectorShadowMap.Resolution).All(i => float.IsPositiveInfinity(deep.DepthAt(i, i))), Is.True);
        // A slanted plate crossing the near plane (from 41 m on its west edge to 36 m on its east edge) keeps the part beyond it.
        var a = new Vec3(126, 126, 41); var b = new Vec3(131, 126, 36); var c = new Vec3(131, 130, 36); var d = new Vec3(126, 130, 41);
        var plate = new[] { new ShadowCaster(Guid.Empty, a, b, c, null, default, default, default), new ShadowCaster(Guid.Empty, a, c, d, null, default, default, default) };
        var crossing = Map(p, plate, Flat);
        Assert.That(crossing.Visibility(new Vec3(130, 128, Ground), Up), Is.EqualTo(0));
    }

    [Test]
    public void TheProjectorsOwnPrimDoesNotCast() {
        var owner = Guid.NewGuid();
        var p = Light(new Vector3(128, 128, 40), id: owner).Projector;
        Assert.That(p.Owner, Is.EqualTo(owner));
        var own = Map(p, Box(new Vec3(128, 128, 36), new Vec3(2, 2, 2), owner), Flat);
        Assert.That(own.Visibility(new Vec3(128, 128, Ground), Up), Is.EqualTo(1));
        var other = Map(p, Box(new Vec3(128, 128, 36), new Vec3(2, 2, 2), Guid.NewGuid()), Flat);
        Assert.That(other.Visibility(new Vec3(128, 128, Ground), Up), Is.EqualTo(0));
    }

    [Test]
    public void TerrainCastsShadowsOntoTerrainBehindARidge() {
        // A horizontal projector 2 m up pointing north, a 4 m ridge 10 m ahead: the ground past the ridge is in its shadow.
        var p = Light(new Vector3(128, 130, (float)Ground + 2), ProjectorTests.About(Vector3.UnitX, 90)).Projector;
        Func<double, double, double> ridge = (x, y) => y >= 139 && y <= 141 ? Ground + 4 : Ground;
        var beyond = new Vec3(128, 146, Ground);
        Assert.That(p.TryProject(beyond, out _, out _), Is.True);
        Assert.That(Map(p, Array.Empty<ShadowCaster>(), ridge).Visibility(beyond, Up), Is.EqualTo(0));
        Assert.That(Map(p, Array.Empty<ShadowCaster>(), Flat).Visibility(beyond, Up), Is.EqualTo(1));
        Assert.That(Map(p, Array.Empty<ShadowCaster>()).Visibility(beyond, Up), Is.EqualTo(1), "no terrain, no terrain shadow");
    }

    [Test]
    public void OnlyVisiblyOpaqueTexelsCast() {
        var p = Down();
        static FaceTextureSampler Sampler(byte[] rgba, int width, float tintAlpha = 1f) {
            var face = new Primitive.TextureEntry(new UUID(Guid.NewGuid())).DefaultTexture;
            face.RGBA = new Color4(1f, 1f, 1f, tintAlpha);
            return new FaceTextureSampler(Texture.FromRgba(width, rgba.Length / 4 / width, rgba), face);
        }
        var opaque = Sampler(new byte[] { 255, 255, 255, 255 }, 1);
        var translucentFace = Sampler(new byte[] { 255, 255, 255, 255 }, 1, 0.5f);
        var translucentTexels = Sampler(new byte[] { 255, 255, 255, 200 }, 1);
        // Left half opaque, right half clear (rows from the top; u along the box's x).
        var mask = Sampler(Enumerable.Range(0, 16 * 16).SelectMany(i => new byte[] { 255, 255, 255, (byte)(i % 16 < 8 ? 255 : 0) }).ToArray(), 16);
        var slab = new Vec3(4, 4, 0.2);
        var at = new Vec3(128, 128, 35);
        Assert.That(Map(p, Box(at, slab, sampler: opaque), Flat).Visibility(new Vec3(128.5, 128, Ground), Up), Is.EqualTo(0));
        Assert.That(Map(p, Box(at, slab, sampler: translucentFace), Flat).Visibility(new Vec3(128.5, 128, Ground), Up), Is.EqualTo(1));
        Assert.That(Map(p, Box(at, slab, sampler: translucentTexels), Flat).Visibility(new Vec3(128.5, 128, Ground), Up), Is.EqualTo(1));
        var masked = Map(p, Box(at, slab, sampler: mask), Flat);
        double scale = (p.Origin.Z - Ground) / (p.Origin.Z - 35.1);
        Assert.That(masked.Visibility(new Vec3(128 - 1 * scale, 128, Ground), Up), Is.EqualTo(0), "under the opaque half");
        Assert.That(masked.Visibility(new Vec3(128 + 1 * scale, 128, Ground), Up), Is.EqualTo(1), "under the clear half");
    }

    [Test]
    public void TheResultDoesNotDependOnTheOrderOfTheCasters() {
        var p = Down();
        var casters = Box(new Vec3(127, 128, 33), new Vec3(2, 2, 2)).Concat(Box(new Vec3(129.5, 127, 35), new Vec3(1, 3, 0.5)))
            .Concat(Box(new Vec3(128, 130, 31), new Vec3(3, 1, 2))).ToArray();
        var forward = Map(p, casters, Flat);
        var backward = Map(p, casters.Reverse(), Flat);
        var shuffled = Map(p, casters.OrderBy(c => c.A.X * 7 + c.B.Y * 3 + c.C.Z), Flat);
        for (int y = 0; y < ProjectorShadowMap.Resolution; ++y)
            for (int x = 0; x < ProjectorShadowMap.Resolution; ++x) {
                Assert.That(backward.DepthAt(x, y), Is.EqualTo(forward.DepthAt(x, y)));
                Assert.That(shuffled.DepthAt(x, y), Is.EqualTo(forward.DepthAt(x, y)));
            }
    }

    [Test]
    public void ReceiversOutsideTheMapOrBeforeItsNearPlaneAreLitAndTinyCastersAreHandled() {
        var p = Down();
        var map = Map(p, Box(new Vec3(128, 128, 33), new Vec3(30, 30, 0.2)), Flat);
        Assert.That(map.Visibility(new Vec3(128, 128, Ground), Up), Is.EqualTo(0), "a caster wider than the frustum covers it all");
        Assert.That(map.Visibility(new Vec3(200, 128, Ground), Up), Is.EqualTo(1), "outside the map");
        Assert.That(map.Visibility(new Vec3(128, 128, 45), Up), Is.EqualTo(1), "behind the origin");
        // A caster far smaller than a texel may miss every texel centre; it never throws and never shadows more than its texel's worth.
        var tiny = Map(p, Box(new Vec3(128.3, 128.2, 33), new Vec3(0.001, 0.001, 0.001)), Flat);
        Assert.That(tiny.Visibility(new Vec3(125, 128, Ground), Up), Is.EqualTo(1));
    }

    [Test]
    public void TheBudgetFailsTheTileInsteadOfDroppingAShadow() {
        var p = Down();
        var texels = new ProjectorShadowBudget(maxTexelTests: 1000);
        var error = Assert.Throws<ProjectorShadowBudgetException>(() => Map(p, Box(new Vec3(128, 128, 33), new Vec3(6, 6, 2)), Flat, texels));
        Assert.That(error.Message, Does.Contain("projector shadow budget"));
        Assert.That(error, Is.InstanceOf<InvalidOperationException>());
        // The collector charges every triangle it keeps for a projector.
        var lights = SceneLights.Create(new[] { Light(new Vector3(128, 128, 40)) });
        var collector = ProjectorCasters.For(lights, new ProjectorShadowBudget(maxTriangles: 5));
        var reach = collector.Reaching(new Vec3(127, 127, 31), new Vec3(129, 129, 33));
        Assert.That(reach, Is.EqualTo(new[] { 0 }));
        Assert.Throws<ProjectorShadowBudgetException>(() => {
            foreach (var c in Box(new Vec3(128, 128, 32), new Vec3(2, 2, 2)))
                collector.Add(reach, c.Prim, c.A, c.B, c.C, null, c.UvA, c.UvB, c.UvC);
        });
        Assert.That(collector.Reaching(new Vec3(200, 200, 30), new Vec3(201, 201, 31)), Is.Null, "out of reach: not collected");
        Assert.That(ProjectorCasters.For(SceneLights.Create(new[] { Light(new Vector3(128, 128, 40)) with { Projector = null } }), null), Is.Null);
    }

    /// <summary>Review 03 L4: at a wide FOV the shadow-map texels are coarse; the first shadowed receiver past a thin wall's foot is measured.</summary>
    [TestCase(1.5f, 0.10)]
    [TestCase(2.0f, 0.10)]
    [TestCase(2.8f, 0.10)]
    [TestCase(3.0f, 0.15)]
    public void AWideFovShadowStaysAttachedToItsCaster(float fov, double bound) {
        var p = Light(new Vector3(128, 128, 40), fov: fov).Projector;
        // A wall 0.1 m thick and 2 m tall standing 6 m east of the axis, long in y (the review's probe P06).
        var map = Map(p, Box(new Vec3(134, 128, 31), new Vec3(0.1, 8, 2)), Flat);
        // The geometric shadow on the ground runs from the wall's foot to where the ray over its top far edge (134.05, 32) lands.
        double shadowEnd = p.Origin.X + (134.05 - p.Origin.X) * (p.Origin.Z - Ground) / (p.Origin.Z - 32);
        double first = double.NaN;
        for (double x = 134.05; x < shadowEnd; x += 0.01)
            if (map.Visibility(new Vec3(x, 128, Ground), Up) < 0.5) { first = x; break; }
        TestContext.Out.WriteLine($"FOV {fov}: the shadow starts {first - 134.05:F3} m past the wall's foot");
        Assert.That(first - 134.05, Is.LessThanOrEqualTo(bound), $"FOV {fov}: the shadow starts {first - 134.05:F2} m past the wall");
        // The far end stays within a texel of where it belongs, and the flat ground beyond is lit.
        double texel = 2 * (p.Origin.Z - Ground) * Math.Tan(fov / 2.0) / ProjectorShadowMap.Resolution;
        Assert.That(map.Visibility(new Vec3(shadowEnd - 0.3, 128, Ground), Up), Is.LessThan(0.5));
        Assert.That(map.Visibility(new Vec3(shadowEnd + texel * 1.5, 128, Ground), Up), Is.EqualTo(1), $"texel {texel:F2} m");
    }

    /// <summary>Review 03 L2: a projector that gives no light is dropped before the cap, so it does not hold a slot a lamp could use.</summary>
    [Test]
    public void AProjectorThatGivesNoLightHoldsNoSlotUnderTheCap() {
        var lamps = Enumerable.Range(0, SceneLights.MaxLights).Select(i => new DataReader.PrimLight(Guid.NewGuid(), new Vector3(10 + i, 10, 30), default, null,
            ExtraParamsLightTests.LightBlob(radius: 15))).ToList();
        var weakest = new DataReader.PrimLight(Guid.NewGuid(), new Vector3(200, 200, 30), default, null, ExtraParamsLightTests.LightBlob(radius: 1));
        var dark = new DataReader.PrimLight(Guid.NewGuid(), new Vector3(128, 128, 40), default, null,
            ExtraParamsLightImageTests.ProjectorBlob(ExtraParamsLightImageTests.Quadrants, fov: 0f, radius: 20), Quaternion.Identity, new Vector3(1, 1, 1));
        var kept = SceneLights.Create(OBBRenderer.SceneLightsOf(lamps.Append(weakest).Append(dark), 10_000, default));
        Assert.That(kept.Count, Is.EqualTo(SceneLights.MaxLights));
        Assert.That(kept.Lights.Any(l => l.X == 200 && l.Y == 200), Is.False, "the weakest lamp is beyond the cap");
        Assert.That(kept.Dropped, Is.EqualTo(1), "only the weakest lamp: the FOV 0 projector never competed");
        // Without the dead projector the same lamps are kept: it changes nothing.
        var keptWithout = SceneLights.Create(OBBRenderer.SceneLightsOf(lamps.Append(weakest), 10_000, default));
        Assert.That(keptWithout.Lights, Is.EqualTo(kept.Lights));
    }

    [Test]
    public void TheShadowTakesTheDiffuseTermOnlyNeverTheAmbiance() {
        var light = Light(new Vector3(128, 128, 40), ambiance: 1);
        var p = light.Projector;
        var map = Map(p, Box(new Vec3(128, 128, 35), new Vec3(4, 4, 0.2)), Flat);
        var lights = SceneLights.Create(new[] { light });
        var shadowed = SceneLights.Create(new[] { light with { Projector = p.WithShadow(map) } });
        var floor = new Vec3(128.5, 128, Ground);
        Assert.That(lights.Irradiance(floor.X, floor.Y, floor.Z, Up).X, Is.GreaterThan(0));
        Assert.That(shadowed.Irradiance(floor.X, floor.Y, floor.Z, Up), Is.EqualTo(default(Vec3)), "a floor facing the projector gets only diffuse");
        // A surface facing away from the origin inside the frustum (the underside of a shelf below the slab) gets the ambiance, shadow or not.
        var under = new Vec3(128.5, 128, 32);
        var down = new Vec3(0, 0, -1);
        var open = lights.Irradiance(under.X, under.Y, under.Z, down);
        var behind = shadowed.Irradiance(under.X, under.Y, under.Z, down);
        Assert.That(open.X, Is.GreaterThan(0.1));
        Assert.That(behind.X, Is.EqualTo(open.X).Within(1e-5), "only the 1e-6 n.l diffuse floor differs");
    }
}
