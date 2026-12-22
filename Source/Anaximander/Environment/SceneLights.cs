using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.Geometry;

namespace Anaximander.Eep;

/// <summary>
/// One prim light placed in region space (x east, y north, z up, metres) in the viewer's deferred-renderer terms: <see cref="Color"/>
/// is the linear colour times the intensity, <see cref="Size"/> the light radius the viewer draws (1.5 times the parameter, as
/// <c>pipeline.cpp</c> does) and <see cref="Falloff"/> its falloff as the shader receives it (0.5 times the parameter, the viewer's
/// <c>DEFERRED_LIGHT_FALLOFF</c>). The parameter's cutoff is not used: the viewer stores it but its shaders never read it.
/// A <see cref="Projector"/> makes it a textured frustum light within the same sphere (ADR 0047); null is an ordinary point light.
/// </summary>
internal readonly record struct SceneLight(double X, double Y, double Z, Vec3 Color, double Size, double Falloff, Projector Projector = null) {
    internal const double SizeScale = 1.5, FalloffScale = 0.5;

    internal static SceneLight From(double x, double y, double z, PrimLightParams light) {
        var color = new Vec3(light.Red, light.Green, light.Blue) * light.Intensity;
        return new SceneLight(x, y, z, color, light.Radius * SizeScale, light.Falloff * FalloffScale);
    }

    internal bool IsUsable => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z) && Color.IsFinite
        && double.IsFinite(Size) && double.IsFinite(Falloff) && Size > 0 && Falloff >= 0
        && (Color.X > 0 || Color.Y > 0 || Color.Z > 0) && Color.X >= 0 && Color.Y >= 0 && Color.Z >= 0;

    /// <summary>
    /// Rank key when more lights exist than may be kept: peak colour times the lit area. A projector ranks as the point light it would be
    /// (ADR 0047): it is as bright where it shines, which lights are kept is the same as before projectors were drawn, and its texture is
    /// never consulted, so the ranking cannot depend on whether an asset could be read.
    /// </summary>
    internal double Power => Math.Max(Color.X, Math.Max(Color.Y, Color.Z)) * Size * Size;

    /// <summary>
    /// The viewer's legacy distance attenuation for a point <paramref name="distance"/> metres away: 0 beyond <see cref="Size"/>,
    /// else <c>2 * (1 - clamp((d/size + falloff) / (1 + falloff), 0, 1))^2</c> (<c>deferredUtil.glsl</c> <c>calcLegacyDistanceAttenuation</c>).
    /// </summary>
    internal double Attenuation(double distance) {
        double ratio = distance / Size;
        if (!(ratio <= 1)) return 0;
        double atten = 1 - Math.Clamp((ratio + Falloff) / (1 + Falloff), 0, 1);
        return atten * atten * 2;
    }

    internal static int Compare(SceneLight a, SceneLight b) {
        int c = a.X.CompareTo(b.X);
        if (c == 0) c = a.Y.CompareTo(b.Y);
        if (c == 0) c = a.Z.CompareTo(b.Z);
        if (c == 0) c = a.Color.X.CompareTo(b.Color.X);
        if (c == 0) c = a.Color.Y.CompareTo(b.Color.Y);
        if (c == 0) c = a.Color.Z.CompareTo(b.Color.Z);
        if (c == 0) c = a.Size.CompareTo(b.Size);
        if (c == 0) c = a.Falloff.CompareTo(b.Falloff);
        if (c == 0) c = Projector.Compare(a.Projector, b.Projector);
        return c;
    }
}

/// <summary>
/// The bounded, canonically ordered set of lights of one region render, with a coarse grid so a pixel only visits lights that can
/// reach it. At most <see cref="MaxLights"/> lights are kept: those with the greatest <see cref="SceneLight.Power"/> (ties broken by
/// the canonical position/colour order), so which lights survive and the order they are summed in never depend on the order the
/// prims were read; with a cell size asked for (ADR 0091) every one is kept. Each light reaches at most <c>1.5 * 20 = 30</c> m, so a tile's light work is bounded by the cap and that radius.
/// Immutable, hence safe to share across threads.
/// </summary>
internal sealed class SceneLights {
    /// <summary>The most lights one region render uses (brightest first when there are more).</summary>
    internal const int MaxLights = 128;
    internal const double RegionSize = 256, CellSize = 16;
    private const int Cells = (int)(RegionSize / CellSize);

    internal static readonly SceneLights None = new(Array.Empty<SceneLight>());

    private readonly SceneLight[] _lights;
    private readonly int[][] _cells;

    /// <summary>The kept lights in canonical (summation) order.</summary>
    internal IReadOnlyList<SceneLight> Lights => _lights;
    internal int Count => _lights.Length;
    /// <summary>Lights offered that were unusable, out of reach of the region or beyond the cap.</summary>
    internal int Dropped { get; }
    /// <summary>More lights reached the region than <see cref="MaxLights"/>, so what is kept depends on whether a cell size is asked for (ADR 0091).</summary>
    internal bool PassedCap { get; private init; }

    /// <summary>The distinct texture ids of the kept projectors, in order.</summary>
    internal IReadOnlyList<Guid> ProjectorTextureIds =>
        _lights.Where(light => light.Projector != null).Select(light => light.Projector.TextureId).Distinct().OrderBy(id => id).ToArray();

    /// <summary>The same lights with each projector's image bound (ADR 0047). The kept set and the order are unchanged.</summary>
    internal SceneLights WithProjectorTextures(Func<Guid, ProjectorTexture> texture) {
        if (!_lights.Any(light => light.Projector != null)) return this;
        var bound = _lights.Select(light => light.Projector is Projector projector
            ? light with { Projector = projector.WithTexture(texture(projector.TextureId) ?? ProjectorTexture.Grey) } : light).ToArray();
        return new SceneLights(bound, Dropped) { PassedCap = PassedCap };
    }

    /// <summary>The same lights with each projector's shadow map, by index into <see cref="Lights"/> (ADR 0047, P2). Set and order are unchanged.</summary>
    internal SceneLights WithProjectorShadows(Func<int, IProjectorShadow> shadow) {
        if (!_lights.Any(light => light.Projector != null)) return this;
        var bound = _lights.Select((light, index) => light.Projector is Projector projector
            ? light with { Projector = projector.WithShadow(shadow(index)) } : light).ToArray();
        return new SceneLights(bound, Dropped) { PassedCap = PassedCap };
    }

    private SceneLights(SceneLight[] lights, int dropped = 0) {
        _lights = lights;
        Dropped = dropped;
        var lists = new List<int>[Cells * Cells];
        for (int i = 0; i < lights.Length; ++i) {
            var light = lights[i];
            int x0 = Cell(light.X - light.Size), x1 = Cell(light.X + light.Size), y0 = Cell(light.Y - light.Size), y1 = Cell(light.Y + light.Size);
            for (int y = y0; y <= y1; ++y)
                for (int x = x0; x <= x1; ++x) (lists[y * Cells + x] ??= new List<int>()).Add(i);
        }
        _cells = lists.Select(list => list?.ToArray() ?? Array.Empty<int>()).ToArray();
    }

    private static int Cell(double metres) => (int)Math.Clamp(Math.Floor(metres / CellSize), 0, Cells - 1);

    /// <summary>The indices into <see cref="Lights"/>, in canonical order, of the lights that can reach a point at (<paramref name="x"/>,
    /// <paramref name="y"/>): the coarse cell's list, so the caller still tests each light's sphere.</summary>
    internal ReadOnlySpan<int> Near(double x, double y) => _lights.Length == 0 ? ReadOnlySpan<int>.Empty : _cells[Cell(y) * Cells + Cell(x)];

    /// <param name="unlimited">Keep every light that reaches the region (ADR 0091), not the brightest <see cref="MaxLights"/>.</param>
    internal static SceneLights Create(IEnumerable<SceneLight> offered, bool unlimited = false) {
        var usable = new List<SceneLight>();
        int offeredCount = 0;
        foreach (var light in offered) {
            ++offeredCount;
            // A light that cannot reach the region's square adds nothing and must not take a slot.
            if (light.IsUsable && light.X + light.Size > 0 && light.X - light.Size < RegionSize
                && light.Y + light.Size > 0 && light.Y - light.Size < RegionSize) usable.Add(light);
        }
        if (usable.Count == 0) return offeredCount == 0 ? None : new SceneLights(Array.Empty<SceneLight>(), offeredCount);
        var kept = usable.OrderByDescending(light => light.Power).ThenBy(light => light, Comparer<SceneLight>.Create(SceneLight.Compare))
            .Take(unlimited ? usable.Count : MaxLights).OrderBy(light => light, Comparer<SceneLight>.Create(SceneLight.Compare)).ToArray();
        return new SceneLights(kept, offeredCount - kept.Length) { PassedCap = usable.Count > MaxLights };
    }

    /// <summary>
    /// Irradiance the lights add at a surface point with a unit <paramref name="normal"/>: the sum over lights, in canonical order, of
    /// colour x attenuation(distance) x max(n . direction to the light, 0) for a point light, and colour x the projector's factor
    /// (<see cref="Projector.Factor"/>) for a projector. Linear light, in the same units as <see cref="SkyLight"/>.
    /// </summary>
    internal Vec3 Irradiance(double x, double y, double z, Vec3 normal) {
        if (_lights.Length == 0) return default;
        double r = 0, g = 0, b = 0;
        int cell = Cell(y) * Cells + Cell(x);
        foreach (int index in _cells[cell]) {
            var light = _lights[index];
            double dx = light.X - x, dy = light.Y - y, dz = light.Z - z;
            double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            double atten = light.Attenuation(distance);
            if (atten <= 0) continue;
            if (light.Projector is Projector projector) {
                var factor = projector.Factor(new Vec3(x, y, z), normal, new Vec3(light.X, light.Y, light.Z), atten);
                r += light.Color.X * factor.X; g += light.Color.Y * factor.Y; b += light.Color.Z * factor.Z;
                continue;
            }
            // A point at the light's own position is lit head-on.
            double facing = distance < 1e-9 ? 1 : Math.Max((normal.X * dx + normal.Y * dy + normal.Z * dz) / distance, 0);
            double scale = atten * facing;
            r += light.Color.X * scale; g += light.Color.Y * scale; b += light.Color.Z * scale;
        }
        return new Vec3(r, g, b);
    }
}
