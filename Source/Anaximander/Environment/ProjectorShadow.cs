using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Anaximander.Eep;

/// <summary>
/// One triangle that may cast into a projector's shadow map (ADR 0047, Brief 04 stage P2): region metres, wound counterclockwise seen
/// from outside (the side its normal points to), with the face sampler and the texture coordinates the picture uses, so the caster's
/// texels are judged exactly as the picture judges them. A null <see cref="Sampler"/> is opaque (terrain). <see cref="Prim"/> lets the
/// projector skip its own prim, as the viewer does.
/// </summary>
internal readonly record struct ShadowCaster(Guid Prim, Vec3 A, Vec3 B, Vec3 C, FaceTextureSampler Sampler,
    TextureCoordinate UvA, TextureCoordinate UvB, TextureCoordinate UvC);

/// <summary>
/// The per-tile bound on projector shadow work (ADR 0047): caster triangles submitted to all of a render's shadow maps, and the shadow
/// texels their bounding boxes cover. Exceeding either fails the tile with <see cref="ProjectorShadowBudgetException"/>, as the
/// rasterizer's own budget does (ADR 0026); a shadow is never silently dropped. Not thread-safe: one per render, used sequentially.
/// </summary>
internal sealed class ProjectorShadowBudget {
    /// <summary>Prim caster triangles per tile, summed over every shadow map they are collected for (provisional; the rasterizer's own
    /// triangle budget). The terrain's casters are not counted here: at most 61 x 61 x 2 per projector by construction.</summary>
    internal const long DefaultMaxTriangles = 262_144;
    /// <summary>Shadow-map texel tests per tile, summed over every shadow map: the rasterizer's own pixel-test budget (provisional).</summary>
    internal const long DefaultMaxTexelTests = 268_435_456;

    internal long MaxTriangles { get; }
    internal long MaxTexelTests { get; }
    internal long Triangles { get; private set; }
    internal long TexelTests { get; private set; }

    internal ProjectorShadowBudget(long maxTriangles = DefaultMaxTriangles, long maxTexelTests = DefaultMaxTexelTests) {
        MaxTriangles = maxTriangles; MaxTexelTests = maxTexelTests;
    }

    internal void Spend(long triangles, long texelTests) {
        Triangles += triangles; TexelTests += texelTests;
        if (Triangles > MaxTriangles || TexelTests > MaxTexelTests)
            throw new ProjectorShadowBudgetException(Triangles, MaxTriangles, TexelTests, MaxTexelTests);
    }
}

/// <summary>The region's projector shadows exceed the per-tile budget: the tile fails, like the rasterizer budget (ADR 0026, ADR 0047).</summary>
internal sealed class ProjectorShadowBudgetException : InvalidOperationException {
    internal ProjectorShadowBudgetException(long triangles, long maxTriangles, long texelTests, long maxTexelTests)
        : base($"The region exceeds the projector shadow budget ({triangles} of at most {maxTriangles} caster triangles, " +
            $"{texelTests} of at most {maxTexelTests} shadow-map texel tests); the tile is not rendered.") { }
}

/// <summary>
/// A projector's shadow map (ADR 0047, Brief 04 stage P2): a perspective depth raster from the projector over the render's own triangles and
/// the terrain, as the viewer renders one for a shadowed spot light (Firestorm 26.5.0 <c>pipeline.cpp</c> <c>generateSunShadow</c>: the
/// projector's own view and perspective, near <c>dist + 0.01</c>, far <c>dist + 1.5 radius</c>; <c>renderShadow</c>: back faces culled, the
/// projector's own prim left out). Each texel holds the distance along the axis (from the frustum origin) of the nearest caster.
/// <para>
/// <see cref="Visibility"/> is the fraction of the diffuse light that reaches a receiver: 1 lit, 0 shadowed. The receiver is moved
/// <see cref="NormalOffset"/> along its normal (the viewer's <c>RenderSpotShadowOffset</c> default), then compared with the four nearest
/// texels with a constant and a slope-scaled bias and the comparisons blended bilinearly (the 2 x 2 filtering a GL shadow sampler does
/// per tap; the viewer's 5-tap jittered PCF at screen resolution is not reproduced).
/// </para>
/// Immutable once built; safe to share across threads. Memory: <see cref="Resolution"/> squared floats (256 KiB).
/// </summary>
internal sealed class ProjectorShadowMap {
    /// <summary>Texels per side (provisional): 256 x 256 x 4 bytes = 256 KiB per projector, 32 MiB at the 128-light cap.</summary>
    internal const int Resolution = 256;
    /// <summary>The shadow map's near plane lies this far beyond the light's (the viewer's <c>near_clip = dist + 0.01</c>).</summary>
    internal const double NearOffset = 0.01;
    /// <summary>Receivers move this far along their normal before the lookup (the viewer's <c>RenderSpotShadowOffset</c> default, 0.04 m).</summary>
    internal const double NormalOffset = 0.04;
    /// <summary>Constant depth bias in metres (provisional).</summary>
    internal const double ConstantBias = 0.02;
    /// <summary>Slope-scaled bias in shadow texels (provisional): covers the receiver's depth change across the filter's reach.</summary>
    internal const double SlopeBias = 1.5;
    /// <summary>The steepest slope the bias follows (a receiver within 0.6 degrees of grazing); only a numeric guard.</summary>
    internal const double MaxSlope = 100;
    /// <summary>Spacing of the terrain caster grid in metres: the terrain's own sample spacing.</summary>
    internal const double TerrainStep = 1;

    private readonly Projector _projector;
    private readonly float[] _depth;
    private readonly double _near, _far, _xScale, _yScale, _texelPerMetre;

    /// <summary>The caster triangles rasterized into this map (after culling and clipping).</summary>
    internal int Casters { get; }
    internal double Near => _near;
    internal double Far => _far;

    private ProjectorShadowMap(Projector projector, float[] depth, int casters) {
        _projector = projector; _depth = depth; Casters = casters;
        _near = projector.Near + NearOffset;
        _far = projector.Near + projector.Size;
        _xScale = projector.XScale; _yScale = projector.YScale;
        // Texels per metre of the frustum's cross-section at unit depth, on the coarser axis.
        _texelPerMetre = Resolution * 0.5 * Math.Min(Math.Abs(_xScale), Math.Abs(_yScale));
    }

    /// <summary>The stored depth (metres along the axis) of a texel, or +infinity where nothing casts. Column <paramref name="x"/> follows
    /// <c>u</c>, row <paramref name="y"/> follows the viewer's <c>t</c> (row 0 at <c>t = 0</c>).</summary>
    internal float DepthAt(int x, int y) => _depth[y * Resolution + x];

    /// <summary>
    /// Builds the map of <paramref name="projector"/> from the render's <paramref name="casters"/> and, when given, the terrain
    /// (<paramref name="terrainHeight"/>: the height of the terrain surface the picture lights at a region point, which casts as the viewer's
    /// terrain draw pool does), charging <paramref name="budget"/>. The projector's own prim (<see cref="Projector.Owner"/>) does not cast.
    /// The order of the casters does not change the result: each texel keeps the minimum depth.
    /// </summary>
    internal static ProjectorShadowMap Build(Projector projector, IReadOnlyList<ShadowCaster> casters, Func<double, double, double> terrainHeight,
            ProjectorShadowBudget budget, CancellationToken cancellationToken) {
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
        if (terrainHeight != null) {
            raster.ChargeTriangles = false;
            // The terrain surface on a whole-metre grid under the light's sphere (inside the region), two triangles a cell, counterclockwise
            // from above, so the side facing up casts. The heights are those the picture lights, so terrain does not shadow itself.
            double reach = projector.Size;
            int x0 = (int)Math.Clamp(Math.Floor(projector.Centre.X - reach), 0, 256), x1 = (int)Math.Clamp(Math.Ceiling(projector.Centre.X + reach), 0, 256);
            int y0 = (int)Math.Clamp(Math.Floor(projector.Centre.Y - reach), 0, 256), y1 = (int)Math.Clamp(Math.Ceiling(projector.Centre.Y + reach), 0, 256);
            for (int y = y0; y < y1; ++y) {
                cancellationToken.ThrowIfCancellationRequested();
                for (int x = x0; x < x1; ++x) {
                    Vec3 Corner(int cx, int cy) {
                        double h = terrainHeight(cx, cy);
                        return new Vec3(cx, cy, double.IsFinite(h) ? h : 0);
                    }
                    Vec3 a = Corner(x, y), b = Corner(x + 1, y), c = Corner(x + 1, y + 1), d = Corner(x, y + 1);
                    raster.Add(new ShadowCaster(Guid.Empty, a, b, c, null, default, default, default));
                    raster.Add(new ShadowCaster(Guid.Empty, a, c, d, null, default, default, default));
                }
            }
        }
        return new ProjectorShadowMap(projector, depth, raster.Count);
    }

    /// <summary>
    /// The fraction of the projector's diffuse light that reaches a receiver at <paramref name="point"/> with unit <paramref name="normal"/>:
    /// 1 when nothing casts between it and the projector, 0 in full shadow, between at a shadow's edge. A receiver outside the map, or
    /// nearer than its near plane, is lit.
    /// </summary>
    internal double Visibility(Vec3 point, Vec3 normal) {
        var p = point + normal * NormalOffset;
        var q = p - _projector.Origin;
        double w = q.Dot(_projector.Forward);
        if (!(w > _near)) return 1;
        double fx = (0.5 * _xScale * q.Dot(_projector.Right) / w + 0.5) * Resolution - 0.5;
        double fy = (0.5 * _yScale * q.Dot(_projector.Up) / w + 0.5) * Resolution - 0.5;
        if (!(fx > -1 && fx < Resolution && fy > -1 && fy < Resolution)) return 1;
        // Slope-scaled bias: the receiver's depth changes by tan(theta) per metre across a texel, theta between its normal and the ray.
        var toOrigin = (_projector.Origin - point).Normalized();
        double cos = Math.Clamp(Math.Abs(normal.Dot(toOrigin)), 1e-6, 1);
        double slope = Math.Min(Math.Sqrt(1 - cos * cos) / cos, MaxSlope);
        double bias = ConstantBias + SlopeBias * slope * w / _texelPerMetre;
        double reference = w - bias;
        int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
        double ax = fx - x0, ay = fy - y0;
        double Lit(int x, int y) {
            x = Math.Clamp(x, 0, Resolution - 1); y = Math.Clamp(y, 0, Resolution - 1);
            return reference <= _depth[y * Resolution + x] ? 1 : 0;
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
        /// <summary>Prim casters were charged when they were collected; this charges only casters added here (tests without a collector).</summary>
        internal bool ChargeTriangles = true;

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

        private static Vec3 Cross(Vec3 u, Vec3 v) => new(u.Y * v.Z - u.Z * v.Y, u.Z * v.X - u.X * v.Z, u.X * v.Y - u.Y * v.X);
    }
}

/// <summary>
/// Collects, during the geometry pass, the triangles that may shadow each kept projector of a render (ADR 0047, P2): every triangle the
/// picture draws (front-facing from above or not, since a wall or an underside can block a projector's light), with its face sampler,
/// for each projector whose light sphere reaches the prim's bounds. Then builds one shadow map per projector and frees the lists.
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
    }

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

    /// <summary>Adds one drawn triangle of <paramref name="prim"/> to the lists of the projectors <paramref name="reaching"/> it, charging the budget.</summary>
    internal void Add(int[] reaching, Guid prim, Vec3 a, Vec3 b, Vec3 c, FaceTextureSampler sampler,
            TextureCoordinate uvA, TextureCoordinate uvB, TextureCoordinate uvC) {
        if (reaching == null || reaching.Length == 0) return;
        if (!a.IsFinite || !b.IsFinite || !c.IsFinite || !uvA.IsFinite || !uvB.IsFinite || !uvC.IsFinite) return;
        _budget.Spend(reaching.Length, 0);
        var caster = new ShadowCaster(prim, a, b, c, sampler, uvA, uvB, uvC);
        foreach (int i in reaching) _lists[i].Add(caster);
    }

    /// <summary>
    /// Builds every projector's shadow map, one after the other (each is independent, so the result does not depend on order or threads),
    /// releasing each caster list once its map is built, and returns the lights with their maps.
    /// </summary>
    internal SceneLights Build(Func<double, double, double> terrainHeight, CancellationToken cancellationToken) {
        var maps = new ProjectorShadowMap[_lights.Lights.Count];
        for (int i = 0; i < _lightIndex.Length; ++i) {
            cancellationToken.ThrowIfCancellationRequested();
            maps[_lightIndex[i]] = ProjectorShadowMap.Build(_lights.Lights[_lightIndex[i]].Projector, _lists[i], terrainHeight, _budget, cancellationToken);
            _lists[i] = null;
        }
        return _lights.WithProjectorShadows(index => maps[index]);
    }
}
