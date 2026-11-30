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
/// colour a pixel can hold. The light grade runs for every frame, the default's included (ADR 0043); the haze stage returns its input
/// unchanged when the frame's haze is the default's, which is the identity by construction.
/// </para>
/// </summary>
internal sealed class EnvironmentLook {
    internal EnvironmentFrame Frame { get; }
    internal LightGrade Light { get; }
    internal Haze Haze { get; }

    internal EnvironmentLook(EnvironmentFrame frame, SceneLights lights) {
        Frame = frame;
        Light = new LightGrade(frame, lights);
        Haze = new Haze(frame);
    }

    /// <summary>E2, E1 and E3 for one surface. <paramref name="waterDepth"/> is the water above it in metres, or null for a dry surface.</summary>
    internal SKColor Compose(SKColor surface, double? waterDepth, in SurfacePoint point) {
        var lit = Light.Shade(surface, point);
        return Haze.Apply(waterDepth is double depth ? WaterFog.Shade(lit, depth, Frame) : lit);
    }
}
