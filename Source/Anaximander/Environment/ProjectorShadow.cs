using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Anaximander.Eep;

/// <summary>
/// One triangle that may cast into a projector's shadow map (ADR 0047): region metres, wound counterclockwise seen
/// from outside (the side its normal points to), with the face sampler and the texture coordinates the picture uses, so the caster's
/// texels are judged exactly as the picture judges them. A null <see cref="Sampler"/> is opaque. <see cref="Prim"/> lets the projector
/// skip its own prim, as the viewer does.
/// </summary>
internal readonly record struct ShadowCaster(Guid Prim, Vec3 A, Vec3 B, Vec3 C, FaceTextureSampler Sampler,
    TextureCoordinate UvA, TextureCoordinate UvB, TextureCoordinate UvC);

/// <summary>
/// The per-tile bound on projector shadow work (ADR 0047): caster triangles that a projector can see (facing it, inside its frustum and
/// shadow-map range; each counted once for every projector that sees it), and the shadow texels their bounding boxes cover. Exceeding
/// either fails the tile with <see cref="ProjectorShadowBudgetException"/>, as the rasterizer's own budget does (ADR 0026); a shadow is
/// never silently dropped. Not thread-safe: one per render, used sequentially.
/// </summary>
internal sealed class ProjectorShadowBudget {
    /// <summary>Caster triangles per tile, each counted once per projector that sees it (provisional; the rasterizer's own triangle budget).</summary>
    internal const long DefaultMaxTriangles = 262_144;
    /// <summary>Shadow-map texel tests per tile, summed over every shadow map: the rasterizer's own pixel-test budget (provisional).</summary>
    internal const long DefaultMaxTexelTests = 268_435_456;

    internal long MaxTriangles { get; }
    internal long MaxTexelTests { get; }
    internal long Triangles { get; private set; }
    internal long TexelTests { get; private set; }

    /// <summary>The projectors of the render, for the failure message.</summary>
    internal int Projectors { get; set; }

    internal ProjectorShadowBudget(long maxTriangles = DefaultMaxTriangles, long maxTexelTests = DefaultMaxTexelTests) {
        MaxTriangles = maxTriangles; MaxTexelTests = maxTexelTests;
    }

    internal void Spend(long triangles, long texelTests) {
        Triangles += triangles; TexelTests += texelTests;
        if (Triangles > MaxTriangles || TexelTests > MaxTexelTests)
            throw new ProjectorShadowBudgetException(Triangles, MaxTriangles, TexelTests, MaxTexelTests, Projectors);
    }
}

/// <summary>The region's projector shadows exceed the per-tile budget: the tile fails, like the rasterizer budget (ADR 0026, ADR 0047).</summary>
internal sealed class ProjectorShadowBudgetException : InvalidOperationException {
    internal ProjectorShadowBudgetException(long triangles, long maxTriangles, long texelTests, long maxTexelTests, int projectors)
        : base($"The region exceeds the projector shadow budget: its {projectors} projector(s) see {triangles} caster triangles so far " +
            $"(at most {maxTriangles}) and {texelTests} shadow-map texel tests (at most {maxTexelTests}); the tile is not rendered. " +
            "Each projector's shadow map covers the triangles inside its light cone: fewer projectors, narrower ones, or less detailed " +
            "geometry inside their cones bring the region within the budget.") { }
}

/// <summary>
/// The terrain surface the picture lights, as a shadow caster (ADR 0047). Terrain casts shadows onto terrain and prims: a
/// receiver is in the terrain's shadow exactly when this surface rises above the straight segment from the receiver to the projector's
/// origin, so a ridge shades its lee side. The surface is the picture's own (the height the terrain pass lights at a region point), so a
/// surface point is never shadowed by its own surface (no sampling-mismatch acne): there is no caster lattice, no triangulation and no bias. The segment is sampled every <see cref="Step"/> metres; a ridge thinner than
/// that may be missed (a shadow absent, never one that is wrong).
/// </summary>
internal sealed class TerrainCaster {
    /// <summary>Horizontal spacing of the samples along a segment, in metres (a quarter of the terrain's sample spacing).</summary>
    internal const double Step = 0.25;
    /// <summary>A segment must pass this far below the surface to count as blocked (rounding only).</summary>
    internal const double Tolerance = 1e-6;

    private readonly Func<double, double, double> _height;
    private readonly double _top;

    /// <param name="height">The terrain height at a region point inside the region square.</param>
    /// <param name="top">An upper bound of <paramref name="height"/> wherever a segment may pass (the highest terrain sample under the
    /// projector's reach), or +infinity: a rising segment above it cannot be blocked any more.</param>
    internal TerrainCaster(Func<double, double, double> height, double top = double.PositiveInfinity) {
        _height = height ?? throw new ArgumentNullException(nameof(height)); _top = top;
    }

    /// <summary>Whether the terrain blocks the segment from <paramref name="receiver"/> to <paramref name="light"/>.</summary>
    internal bool Blocks(Vec3 receiver, Vec3 light) {
        var delta = light - receiver;
        double horizontal = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Min(horizontal, 1e5) / Step));
        for (int i = 1; i <= steps; ++i) {
            var point = receiver + delta * ((double)i / steps);
            if (point.Z > _top && delta.Z >= 0) return false;
            if (!(point.X >= 0 && point.X <= 256 && point.Y >= 0 && point.Y <= 256)) return false; // no terrain known beyond the region
            if (_height(point.X, point.Y) > point.Z + Tolerance) return true;
        }
        return false;
    }
}

/// <summary>
/// A projector's shadow map (ADR 0047): a perspective depth raster from the projector over the render's own triangles,
/// as the viewer renders one for a shadowed spot light (Firestorm 26.5.0 <c>pipeline.cpp</c> <c>generateSunShadow</c>: the
/// projector's own view and perspective, near <c>dist + 0.01</c>, far <c>dist + 1.5 radius</c>; <c>renderShadow</c>: back faces culled, the
/// projector's own prim left out). Each texel holds the distance along the axis (from the frustum origin) of the nearest caster.
/// <para>
/// <see cref="Visibility"/> is the fraction of the diffuse light that reaches a receiver: 1 lit, 0 shadowed. The receiver is moved
/// <see cref="NormalOffset"/> along its normal (the viewer's <c>RenderSpotShadowOffset</c> default). Each of the four nearest texels is
/// compared with the depth at which <i>that texel's own ray</i> meets the receiver's plane (receiver-plane depth), less a constant bias,
/// and the comparisons are blended bilinearly (the 2 x 2 filtering a GL shadow sampler does per tap; the viewer's 5-tap jittered PCF at
/// screen resolution is not reproduced). A point of a planar receiver is therefore never shadowed by its own surface (no sampling-mismatch
/// acne) at any angle or FOV, with no slope-scaled bias
/// that would detach shadows from their casters where texels are coarse. The terrain casts through <see cref="TerrainCaster"/>,
/// not through this map.
/// </para>
/// Immutable once built; safe to share across threads. Memory: <see cref="Resolution"/> squared floats (256 KiB).
/// </summary>
internal sealed class ProjectorShadowMap : IProjectorShadow {
    /// <summary>Texels per side (provisional): 256 x 256 x 4 bytes = 256 KiB per projector, 32 MiB at the 128-light cap.</summary>
    internal const int Resolution = 256;
    /// <summary>The shadow map's near plane lies this far beyond the light's (the viewer's <c>near_clip = dist + 0.01</c>).</summary>
    internal const double NearOffset = 0.01;
    /// <summary>Receivers move this far along their normal before the lookup (the viewer's <c>RenderSpotShadowOffset</c> default, 0.04 m).</summary>
    internal const double NormalOffset = 0.04;
    /// <summary>Constant depth bias in metres (provisional): covers rounding of the stored single-precision depth and of the raster.</summary>
    internal const double ConstantBias = 0.02;

    private readonly Projector _projector;
    private readonly float[] _depth;
    private readonly TerrainCaster _terrain;
    private readonly double _near, _far, _xScale, _yScale;

    /// <summary>The caster triangles rasterized into this map (after culling and clipping).</summary>
    internal int Casters { get; }
    internal double Near => _near;
    internal double Far => _far;

    private ProjectorShadowMap(Projector projector, float[] depth, int casters, TerrainCaster terrain) {
        _projector = projector; _depth = depth; Casters = casters; _terrain = terrain;
        _near = projector.Near + NearOffset;
        _far = projector.Near + projector.Size;
        _xScale = projector.XScale; _yScale = projector.YScale;
    }

    /// <summary>
    /// Whether a triangle can matter to <paramref name="projector"/>'s shadow map: it faces the projector (the viewer culls back faces) and is
    /// not wholly outside the frustum's side planes, before its shadow near plane or beyond its far plane. A conservative, exact cull: a
    /// triangle it rejects never writes a texel.
    /// </summary>
    internal static bool Sees(Projector projector, Vec3 a, Vec3 b, Vec3 c) {
        var normal = Cross(b - a, c - a);
        if (!(normal.Dot(projector.Origin - a) > 0)) return false;
        double near = projector.Near + NearOffset, far = projector.Near + projector.Size;
        double xs = Math.Abs(projector.XScale), ys = Math.Abs(projector.YScale);
        Vec3 v0 = a - projector.Origin, v1 = b - projector.Origin, v2 = c - projector.Origin;
        double w0 = v0.Dot(projector.Forward), w1 = v1.Dot(projector.Forward), w2 = v2.Dot(projector.Forward);
        double x0 = xs * v0.Dot(projector.Right), x1 = xs * v1.Dot(projector.Right), x2 = xs * v2.Dot(projector.Right);
        double y0 = ys * v0.Dot(projector.Up), y1 = ys * v1.Dot(projector.Up), y2 = ys * v2.Dot(projector.Up);
        if (w0 < near && w1 < near && w2 < near) return false;
        if (w0 > far && w1 > far && w2 > far) return false;
        if (x0 > w0 && x1 > w1 && x2 > w2) return false;
        if (x0 < -w0 && x1 < -w1 && x2 < -w2) return false;
        if (y0 > w0 && y1 > w1 && y2 > w2) return false;
        if (y0 < -w0 && y1 < -w1 && y2 < -w2) return false;
        return true;
    }

    private static Vec3 Cross(Vec3 u, Vec3 v) => new(u.Y * v.Z - u.Z * v.Y, u.Z * v.X - u.X * v.Z, u.X * v.Y - u.Y * v.X);

    /// <summary>The stored depth (metres along the axis) of a texel, or +infinity where nothing casts. Column <paramref name="x"/> follows
    /// <c>u</c>, row <paramref name="y"/> follows the viewer's <c>t</c> (row 0 at <c>t = 0</c>).</summary>
    internal float DepthAt(int x, int y) => _depth[y * Resolution + x];

    /// <summary>
    /// Builds the map of <paramref name="projector"/> from the render's <paramref name="casters"/>, charging <paramref name="budget"/> for the
    /// texels they cover, and keeps the terrain (<paramref name="terrainHeight"/>: the height of the terrain surface the picture lights at a
    /// region point, which casts as the viewer's terrain draw pool does; <paramref name="terrainTop"/>: an upper bound of it under the light's
    /// reach, or null) for <see cref="Visibility"/>. The projector's own prim (<see cref="Projector.Owner"/>) does not cast. The order of the
    /// casters does not change the result: each texel keeps the minimum depth.
    /// </summary>
    internal static ProjectorShadowMap Build(Projector projector, IReadOnlyList<ShadowCaster> casters, Func<double, double, double> terrainHeight,
            ProjectorShadowBudget budget, CancellationToken cancellationToken, double? terrainTop = null) {
        ArgumentNullException.ThrowIfNull(projector);
        cancellationToken.ThrowIfCancellationRequested();
        var depth = new float[Resolution * Resolution];
        Array.Fill(depth, float.PositiveInfinity);
        var raster = new Raster(projector, depth, budget);
        if (casters != null)
            foreach (var caster in casters) {
                cancellationToken.ThrowIfCancellationRequested();
                if (caster.Prim == projector.Owner && projector.Owner != Guid.Empty) continue;
                raster.Add(caster);
            }
        var terrain = terrainHeight == null ? null : new TerrainCaster(terrainHeight, terrainTop ?? double.PositiveInfinity);
        return new ProjectorShadowMap(projector, depth, raster.Count, terrain);
    }

    /// <summary>
    /// The fraction of the projector's diffuse light that reaches a receiver at <paramref name="point"/> with unit <paramref name="normal"/>:
    /// 1 when nothing casts between it and the projector, 0 in full shadow, between at a shadow's edge. A receiver outside the map, or
    /// nearer than its near plane, is lit.
    /// </summary>
    public double Visibility(Vec3 point, Vec3 normal) {
        double lit = MapVisibility(point, normal);
        if (lit > 0 && _terrain != null && _terrain.Blocks(point, _projector.Origin)) return 0;
        return lit;
    }

    private double MapVisibility(Vec3 point, Vec3 normal) {
        var p = point + normal * NormalOffset;
        var q = p - _projector.Origin;
        double w = q.Dot(_projector.Forward);
        if (!(w > _near)) return 1;
        double fx = (0.5 * _xScale * q.Dot(_projector.Right) / w + 0.5) * Resolution - 0.5;
        double fy = (0.5 * _yScale * q.Dot(_projector.Up) / w + 0.5) * Resolution - 0.5;
        if (!(fx > -1 && fx < Resolution && fy > -1 && fy < Resolution)) return 1;
        // Receiver-plane depth: the depth at which each texel's own ray (from the origin through the texel's centre) meets the plane through
        // the receiver with its normal. A ray that misses the plane, or meets it behind the origin, takes the receiver's own depth.
        double plane = normal.Dot(q);
        int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
        double ax = fx - x0, ay = fy - y0;
        double Lit(int x, int y) {
            x = Math.Clamp(x, 0, Resolution - 1); y = Math.Clamp(y, 0, Resolution - 1);
            double u = ((x + 0.5) / Resolution - 0.5) * 2 / _xScale, v = ((y + 0.5) / Resolution - 0.5) * 2 / _yScale;
            var ray = _projector.Forward + _projector.Right * u + _projector.Up * v; // ray . Forward = 1, so its parameter is the depth
            double along = normal.Dot(ray);
            double depth = along != 0 ? plane / along : double.NaN;
            if (!(depth > 0) || !double.IsFinite(depth)) depth = w;
            return depth - ConstantBias <= _depth[y * Resolution + x] ? 1 : 0;
        }
        double l00 = Lit(x0, y0), l10 = Lit(x0 + 1, y0), l01 = Lit(x0, y0 + 1), l11 = Lit(x0 + 1, y0 + 1);
        double count = l00 + l10 + l01 + l11;
        if (count == 4) return 1;
        if (count == 0) return 0;
        return Math.Clamp(l00 * (1 - ax) * (1 - ay) + l10 * ax * (1 - ay) + l01 * (1 - ax) * ay + l11 * ax * ay, 0, 1);
    }

    // ---- the depth raster: perspective, near-clipped, back faces culled, perspective-correct depth and texture coordinates

    private sealed class Raster {
        private readonly Projector _p;
        private readonly float[] _depth;
        private readonly ProjectorShadowBudget _budget;
        private readonly double _near, _far;
        internal int Count;

        internal Raster(Projector projector, float[] depth, ProjectorShadowBudget budget) {
            _p = projector; _depth = depth; _budget = budget;
            _near = projector.Near + NearOffset; _far = projector.Near + projector.Size;
        }

        private readonly record struct Vertex(Vec3 Position, double U, double V);

        // A vertex in shadow-map space: texel coordinates, 1/w, and the texture coordinates over w (perspective-correct).
        private readonly record struct Projected(double X, double Y, double InverseW, double UOverW, double VOverW);

        internal void Add(ShadowCaster caster) {
            // Back faces (seen from the projector) do not cast, as in the viewer's shadow pass (GL_CULL_FACE).
            var normal = Cross(caster.B - caster.A, caster.C - caster.A);
            if (!(normal.Dot(_p.Origin - caster.A) > 0)) return;
            // Clip against the near plane (w = near); far is tested per texel.
            Span<Vertex> input = stackalloc Vertex[3] {
                new(caster.A, caster.UvA.U, caster.UvA.V), new(caster.B, caster.UvB.U, caster.UvB.V), new(caster.C, caster.UvC.U, caster.UvC.V) };
            Span<Vertex> clipped = stackalloc Vertex[4];
            int count = 0;
            for (int i = 0; i < 3; ++i) {
                var current = input[i]; var next = input[(i + 1) % 3];
                double dc = W(current.Position) - _near, dn = W(next.Position) - _near;
                if (!double.IsFinite(dc) || !double.IsFinite(dn)) return;
                if (dc >= 0) clipped[count++] = current;
                if ((dc >= 0) != (dn >= 0)) {
                    double s = dc / (dc - dn);
                    clipped[count++] = new Vertex(current.Position + (next.Position - current.Position) * s,
                        current.U + (next.U - current.U) * s, current.V + (next.V - current.V) * s);
                }
            }
            if (count < 3) return;
            Span<Projected> projected = stackalloc Projected[4];
            for (int i = 0; i < count; ++i) projected[i] = Project(clipped[i]);
            for (int i = 1; i + 1 < count; ++i) Triangle(projected[0], projected[i], projected[i + 1], caster.Sampler);
        }

        private double W(Vec3 position) => (position - _p.Origin).Dot(_p.Forward);

        private Projected Project(Vertex vertex) {
            var q = vertex.Position - _p.Origin;
            double w = q.Dot(_p.Forward);
            double x = (0.5 * _p.XScale * q.Dot(_p.Right) / w + 0.5) * Resolution;
            double y = (0.5 * _p.YScale * q.Dot(_p.Up) / w + 0.5) * Resolution;
            return new Projected(x, y, 1 / w, vertex.U / w, vertex.V / w);
        }

        private void Triangle(Projected a, Projected b, Projected c, FaceTextureSampler sampler) {
            double area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
            if (!double.IsFinite(area) || area == 0) return;
            int left = (int)Math.Max(0, Math.Ceiling(Math.Min(a.X, Math.Min(b.X, c.X)) - 0.5));
            int right = (int)Math.Min(Resolution - 1, Math.Floor(Math.Max(a.X, Math.Max(b.X, c.X)) - 0.5));
            int top = (int)Math.Max(0, Math.Ceiling(Math.Min(a.Y, Math.Min(b.Y, c.Y)) - 0.5));
            int bottom = (int)Math.Min(Resolution - 1, Math.Floor(Math.Max(a.Y, Math.Max(b.Y, c.Y)) - 0.5));
            if (left > right || top > bottom) return;
            _budget?.Spend(0, (long)(right - left + 1) * (bottom - top + 1));
            ++Count;
            double inverse = 1 / area;
            TextureMip mip = null;
            if (sampler != null) {
                // The level the texture's footprint in the shadow map calls for, from the affine derivatives (as the picture picks its own).
                double ua = a.UOverW / a.InverseW, ub = b.UOverW / b.InverseW, uc = c.UOverW / c.InverseW;
                double va = a.VOverW / a.InverseW, vb = b.VOverW / b.InverseW, vc = c.VOverW / c.InverseW;
                double x1 = b.X - a.X, x2 = c.X - a.X, y1 = b.Y - a.Y, y2 = c.Y - a.Y;
                double du1 = ub - ua, du2 = uc - ua, dv1 = vb - va, dv2 = vc - va;
                mip = sampler.SelectLevel((du1 * y2 - du2 * y1) * inverse, (du2 * x1 - du1 * x2) * inverse,
                    (dv1 * y2 - dv2 * y1) * inverse, (dv2 * x1 - dv1 * x2) * inverse);
            }
            for (int y = top; y <= bottom; ++y) {
                double py = y + 0.5;
                for (int x = left; x <= right; ++x) {
                    double px = x + 0.5;
                    double l0 = ((b.X - px) * (c.Y - py) - (b.Y - py) * (c.X - px)) * inverse;
                    double l1 = ((c.X - px) * (a.Y - py) - (c.Y - py) * (a.X - px)) * inverse;
                    double l2 = 1 - l0 - l1;
                    if (l0 < 0 || l1 < 0 || l2 < 0) continue;
                    double inverseW = l0 * a.InverseW + l1 * b.InverseW + l2 * c.InverseW;
                    if (!(inverseW > 0)) continue;
                    double w = 1 / inverseW;
                    if (w > _far) continue;
                    int index = y * Resolution + x;
                    if (!(w < _depth[index])) continue;
                    if (sampler != null) {
                        // Only visibly opaque texels cast, the picture's rule for what blocks (ADR 0035): combined alpha 255.
                        double u = (l0 * a.UOverW + l1 * b.UOverW + l2 * c.UOverW) * w;
                        double v = (l0 * a.VOverW + l1 * b.VOverW + l2 * c.VOverW) * w;
                        if (sampler.Sample(mip, u, v).Alpha != 255) continue;
                    }
                    _depth[index] = (float)w;
                }
            }
        }

    }
}

/// <summary>
/// Collects, during the geometry pass, the triangles that may shadow each kept projector of a render (ADR 0047, P2): every triangle the
/// picture draws (front-facing from above or not, since a wall or an underside can block a projector's light), with its face sampler,
/// for each projector that sees it (<see cref="ProjectorShadowMap.Sees"/>: facing it and inside its frustum), among those whose light sphere
/// reaches the prim's bounds. Only those are charged to the budget. Then builds one shadow map per projector and frees the lists.
/// One per render, used sequentially; the shadow maps it returns are immutable.
/// </summary>
internal sealed class ProjectorCasters {
    private readonly SceneLights _lights;
    private readonly int[] _lightIndex;
    private readonly List<ShadowCaster>[] _lists;
    private readonly ProjectorShadowBudget _budget;

    private ProjectorCasters(SceneLights lights, ProjectorShadowBudget budget) {
        _lights = lights; _budget = budget;
        var indices = new List<int>();
        for (int i = 0; i < lights.Lights.Count; ++i) if (lights.Lights[i].Projector != null) indices.Add(i);
        _lightIndex = indices.ToArray();
        _lists = new List<ShadowCaster>[_lightIndex.Length];
        for (int i = 0; i < _lists.Length; ++i) _lists[i] = new List<ShadowCaster>();
        _budget.Projectors = _lightIndex.Length;
    }

    /// <summary>The budget this collector charges (its counts are the render's figures once the maps are built).</summary>
    internal ProjectorShadowBudget Budget => _budget;
    /// <summary>The most memory lists of <paramref name="triangles"/> casters in all take up to their next growth, for <see cref="MemoryGate"/> (ADR 0091).</summary>
    internal static long MemoryFor(long triangles) =>
        triangles <= 0 ? 0 : 3L * (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)triangles) * System.Runtime.CompilerServices.Unsafe.SizeOf<ShadowCaster>();
    /// <summary>The number of projectors collected for.</summary>
    internal int Projectors => _lightIndex.Length;

    /// <summary>A collector for the projectors of <paramref name="lights"/>, or null when there are none (nothing is collected).</summary>
    internal static ProjectorCasters For(SceneLights lights, ProjectorShadowBudget budget) {
        if (lights == null || !lights.Lights.Any(light => light.Projector != null)) return null;
        return new ProjectorCasters(lights, budget ?? new ProjectorShadowBudget());
    }

    /// <summary>The projectors (indices into this collector) whose light sphere reaches a prim with these bounds, or null when none does.</summary>
    internal int[] Reaching(Vec3 min, Vec3 max) {
        List<int> found = null;
        for (int i = 0; i < _lightIndex.Length; ++i) {
            var p = _lights.Lights[_lightIndex[i]].Projector;
            double dx = Math.Max(Math.Max(min.X - p.Centre.X, p.Centre.X - max.X), 0);
            double dy = Math.Max(Math.Max(min.Y - p.Centre.Y, p.Centre.Y - max.Y), 0);
            double dz = Math.Max(Math.Max(min.Z - p.Centre.Z, p.Centre.Z - max.Z), 0);
            if (dx * dx + dy * dy + dz * dz <= p.Size * p.Size) (found ??= new List<int>()).Add(i);
        }
        return found?.ToArray();
    }

    /// <summary>
    /// Of the projectors <paramref name="reaching"/> a prim, those that see the triangle (a, b, c) (<see cref="ProjectorShadowMap.Sees"/>), or
    /// null when none does: then the triangle matters to no shadow, and a face that only casts need not even be textured.
    /// </summary>
    internal int[] Seeing(int[] reaching, Vec3 a, Vec3 b, Vec3 c) {
        if (reaching == null || !a.IsFinite || !b.IsFinite || !c.IsFinite) return null;
        List<int> found = null;
        foreach (int i in reaching)
            if (ProjectorShadowMap.Sees(_lights.Lights[_lightIndex[i]].Projector, a, b, c)) (found ??= new List<int>()).Add(i);
        return found?.ToArray();
    }

    /// <summary>Adds one drawn triangle of <paramref name="prim"/> to the lists of the projectors <paramref name="seeing"/> it, charging the
    /// budget once for each of them.</summary>
    internal void Add(int[] seeing, Guid prim, Vec3 a, Vec3 b, Vec3 c, FaceTextureSampler sampler,
            TextureCoordinate uvA, TextureCoordinate uvB, TextureCoordinate uvC) {
        if (seeing == null || seeing.Length == 0) return;
        if (!a.IsFinite || !b.IsFinite || !c.IsFinite || !uvA.IsFinite || !uvB.IsFinite || !uvC.IsFinite) return;
        _budget.Spend(seeing.Length, 0);
        var caster = new ShadowCaster(prim, a, b, c, sampler, uvA, uvB, uvC);
        foreach (int i in seeing) _lists[i].Add(caster);
    }

    /// <summary>
    /// Builds every projector's shadow map, one after the other (each is independent, so the result does not depend on order or threads),
    /// releasing each caster list once its map is built, and returns the lights with their maps.
    /// </summary>
    internal SceneLights Build(Func<double, double, double> terrainHeight, Func<Projector, double> terrainTop, CancellationToken cancellationToken) {
        var maps = new ProjectorShadowMap[_lights.Lights.Count];
        for (int i = 0; i < _lightIndex.Length; ++i) {
            cancellationToken.ThrowIfCancellationRequested();
            var projector = _lights.Lights[_lightIndex[i]].Projector;
            maps[_lightIndex[i]] = ProjectorShadowMap.Build(projector, _lists[i], terrainHeight, _budget, cancellationToken, terrainTop?.Invoke(projector));
            _lists[i] = null;
        }
        return _lights.WithProjectorShadows(index => maps[index]);
    }
}
