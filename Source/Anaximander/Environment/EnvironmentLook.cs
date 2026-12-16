using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// The environment's effect on one tile (E1 water, E2 light, E3 haze) as one immutable, thread-safe value built from a frame and the
/// tile's lights. <see cref="Compose"/> is the reference for the whole chain; the renderer runs the same stages at the places the
/// pixels exist (ADR 0034).
/// <para>
/// <b>Order, per pixel:</b> surface colour, then E2 light grade, then E1 water fog if the surface is under water, then E3 haze. This is
/// the viewer's order, not the order the stages were built in: the viewer lights a surface first and fogs the lit colour
/// (Firestorm 26.5.0 <c>waterFogF.glsl</c> <c>applySkyAndWaterFog</c> receives the already-lit colour), and the water fog colour is
/// never itself dimmed by the sun, so water in a night region keeps the fog colour its author chose instead of being darkened twice.
/// The haze lies between the camera and everything, the water surface included, so it is last. Fullbright and glowing surfaces skip
/// E2 only; fog (water and haze) covers them, as in the viewer. Each stage is 8-bit sRGB in and out, so every intermediate is a
/// colour a pixel can hold. The last stage also carries the viewer's display step (<see cref="DisplayTransform"/>: no exposure, no tonemap,
/// the sky's legacy gamma). Every stage runs for every frame, the default's included, with the frame's own values (ADR 0049).
/// </para>
/// </summary>
internal sealed class EnvironmentLook {
    internal EnvironmentFrame Frame { get; }
    internal LightGrade Light { get; }
    internal Haze Haze { get; }
    /// <summary>The display step alone, for the 3D drape; the 2D tile takes it inside <see cref="Haze"/>.</summary>
    internal DisplayStep Display => _display ??= new DisplayStep(Frame);
    private DisplayStep _display;

    /// <param name="yawAveraged">Light for a surface that turns about the vertical (a live sprite, ADR 0057).</param>
    internal EnvironmentLook(EnvironmentFrame frame, SceneLights lights, bool yawAveraged = false) {
        Frame = frame;
        Light = new LightGrade(frame, lights, yawAveraged);
        Haze = new Haze(frame);
    }

    /// <summary>The void ocean (outside every region) under a frame: bottomless water (<see cref="WaterFog.Deep"/>) under a flat water surface
    /// (<see cref="WaterSurface.FlatOver"/>: the viewer's fresnel, sky reflection and glitter for flat water seen straight down), hazed and displayed
    /// as any pixel of that frame is (ADR 0049, 0050). The one void ocean tile serves every empty grid position, so it has no position for waves
    /// to follow and stays one colour; region water keeps its wavelets.</summary>
    internal static SKColor VoidOcean(EnvironmentFrame frame) => new Haze(frame).Apply(WaterSurface.FlatOver(WaterFog.Deep(frame), frame));

    /// <summary>E2, E1 and E3 for one surface. <paramref name="waterDepth"/> is the water above it in metres, or null for a dry surface.</summary>
    /// <remarks>Under water the lit colour reaches the fog in linear light, unclamped (ADR 0049 amendment, L4); the fogged colour is then stored as
    /// bytes for the haze, as the renderer stores it.</remarks>
    internal SKColor Compose(SKColor surface, double? waterDepth, in SurfacePoint point) {
        if (waterDepth is double depth) return Haze.Apply(WaterFog.Encode(WaterFog.ShadeLinear(Light.ShadeLinear(surface, point), depth, Frame), surface.Alpha));
        return Haze.Apply(Light.Shade(surface, point));
    }
}
