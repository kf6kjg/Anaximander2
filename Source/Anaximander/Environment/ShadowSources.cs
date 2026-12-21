using System;

namespace Anaximander.Eep;

/// <summary>
/// The sun (or moon) shadow a light grade asks at a pixel of a picture (row 0 north): the 2D tile's height-field plane (<see cref="HeightShadow"/>,
/// ADR 0035), or, for the 3D drape only, a shadow traced through the structure bake's voxel grid and the terrain (ADR 0063). Only the test
/// differs; the grade that uses it is the one renderer's.
/// </summary>
internal interface ISunShadow {
    /// <summary>The share of the direct light taken away at image pixel (<paramref name="x"/>, <paramref name="y"/>) from a receiver at
    /// <paramref name="height"/> metres: 0 lit, 1 shadowed.</summary>
    double Occlusion(int x, int y, double height);

    /// <summary>
    /// Whether a submerged pixel's bed is asked from the bed itself (the traced 3D shadow: the bed and the water surface have separate shares, and
    /// water never blocks light) rather than from the water surface above it (the 2D height field, whose casters are clamped up to the water).
    /// </summary>
    bool TracesFromBed => false;
}

/// <summary>
/// A traced sun shadow that lets another caster (the plants) block each of its rays (ADR 0087): a submerged bed's share is the share of the
/// waves' spread of rays that meet neither the structures nor the other caster.
/// </summary>
internal interface IBentSunShadow : ISunShadow {
    /// <summary>The share of the direct light blocked at pixel (<paramref name="x"/>, <paramref name="y"/>) from <paramref name="height"/> metres, 0 to 1;
    /// <paramref name="alsoBlocked"/> is asked the ray's receiver point and its under-water direction (null for a straight ray).</summary>
    double Occlusion(int x, int y, double height, Func<Vec3, Vec3?, bool> alsoBlocked);
}

/// <summary>
/// What shades a projector's diffuse light (ADR 0047): the 2D tile's perspective depth map (<see cref="ProjectorShadowMap"/>), or a segment
/// traced through the structure bake's voxel grid and the terrain for 3D receivers (ADR 0063).
/// </summary>
internal interface IProjectorShadow {
    /// <summary>The share of the projector's diffuse light that reaches <paramref name="point"/> (unit <paramref name="normal"/>): 0 to 1.</summary>
    double Visibility(Vec3 point, Vec3 normal);
}

/// <summary>
/// The 3D drape's shadows (ADR 0063): the renderer's own drape passes ask these instead of building the 2D height field and projector depth maps.
/// </summary>
internal interface IDrapeShadows {
    /// <summary>The sun (or moon) shadow toward <paramref name="toLight"/> for a picture of <paramref name="width"/> x <paramref name="height"/> pixels.
    /// <paramref name="waterHeight"/> is the region's water height when its submerged receivers are lit by the bent sun (ADR 0087); negative infinity
    /// (the default) traces every receiver straight.</summary>
    /// <param name="spreadAt">The waves' spread of the sun under water at an image pixel (ADR 0087), or null (for the pixel, or everywhere) to
    /// trace the one bent ray: a submerged bed's share is then the share of the spread's rays that are blocked.</param>
    ISunShadow Sun(Vec3 toLight, int width, int height, double waterHeight = double.NegativeInfinity, Func<int, int, SunSpread> spreadAt = null);
    /// <summary>The shadow of one kept projector.</summary>
    IProjectorShadow Projector(Projector projector);
}
