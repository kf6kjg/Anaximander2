using System;

namespace Anaximander.Eep;

/// <summary>
/// A sun shadow that can be asked for what is under the water (ADR 0087): the 2D tile's height-field shadow cannot see through the water, so a
/// submerged receiver is asked at the water's surface where its sun ray enters (<see cref="WaterEntryShadow"/>).
/// </summary>
internal interface IWaterEntryShadow : ISunShadow {
    /// <summary>The share of the direct light blocked, 0 to 1, at a receiver at image pixel (<paramref name="x"/>, <paramref name="y"/>)
    /// <paramref name="depth"/> metres under the water's top (more than <see cref="Underwater.MinDepth"/>).</summary>
    double BedOcclusion(int x, int y, double depth);
}

/// <summary>
/// The 2D tile's shadow for what lies under the water (ADR 0087; the 2D counterpart of the traced <c>DrapeSun</c>). The tile's height field is
/// clamped up to the water, so it holds what stands above the surface and nothing below it. A submerged receiver <c>d</c> metres under the top is reached by
/// the sun along the bent ray (<see cref="Underwater"/>): up under water along the direction <c>l_r</c> to the plane of the top, which it crosses
/// <c>d l_r.xy / l_r.z</c> metres toward the sun, then on through the air. The air leg is the height field's own question, asked at the water's height at that
/// entry pixel; the share of the <see cref="SunSpread"/>'s rays that reach the sun is the receiver's (the waves' softening, as in the 3D bake), a single flat
/// refracted ray where the spread is null. An entry pixel where terrain or a prim stands above the water (<c>covered</c>, the field before it is clamped) blocks the
/// ray: it enters inside the solid (the receiver's own pixel never does: its terrain sample is under the water, whatever its centre's height). The under-water leg is not walked: the field clamps the terrain and the prims below the water, so in 2D neither
/// shades what lies under it (ADR 0087, recorded). Everything that is not submerged is the inner shadow's, untouched.
/// </summary>
internal sealed class WaterEntryShadow(ISunShadow inner, Vec3 toLight, int width, int height, double waterHeight, Func<int, int, SunSpread> spreadAt, bool[] covered = null) : IWaterEntryShadow {
    public double Occlusion(int x, int y, double receiver) => inner.Occlusion(x, y, receiver);

    public bool TracesFromBed => inner.TracesFromBed;

    public double BedOcclusion(int x, int y, double depth) {
        if (!(depth > 0) || Underwater.Refract(toLight) is not { } flat) return inner.Occlusion(x, y, waterHeight);
        double east = (x + 0.5) * (256d / width), north = (height - y - 0.5) * (256d / height);
        var spread = spreadAt?.Invoke(x, y);
        int rays = spread?.Count ?? 1;
        double sum = 0;
        for (int i = 0; i < rays; ++i) {
            var under = spread != null ? spread[i] : flat.Direction;
            double scale = depth / under.Z;
            int column = Math.Clamp((int)Math.Floor((east + under.X * scale) * (width / 256d)), 0, width - 1);
            int row = Math.Clamp((int)Math.Floor(height - (north + under.Y * scale) * (height / 256d)), 0, height - 1);
            sum += covered != null && (column != x || row != y) && covered[row * width + column] ? 1 : inner.Occlusion(column, row, waterHeight);
        }
        return sum / rays;
    }
}
