using System;

namespace Anaximander.Eep;

/// <summary>
/// The sun's leg through the water's surface (ADR 0087): where the direct light goes under a flat water top. Pure functions of the
/// sun's direction, written from the formulas (Snell's law and the unpolarized Fresnel transmittance), in doubles.
/// <list type="bullet">
/// <item><b>The bend.</b> From the air direction <c>l</c> (zenith angle <c>θi</c>) the direction to the sun under water is <c>l_r</c>, by Snell's
/// law at the flat surface: <c>sin θr = sin θi / n</c>, the same azimuth. From air there is no total internal reflection.</item>
/// <item><b>The beam.</b> A beam entering the water carries the transmittance <c>T_F(θi)</c> and widens, so its irradiance across the beam is
/// <c>S T_F cos θi / cos θr</c>; the surface's own <c>n . l_r</c> then gives a horizontal bed <c>S T_F cos θi</c>, the flux crossing the
/// surface (the energy identity). <see cref="SunInWater.Beam"/> is the factor <c>T_F cos θi / cos θr</c> that goes where the light model's
/// <c>n . l</c> was.</item>
/// <item><b>Receivers.</b> A receiver is submerged when its point lies below its own region's water height. The region's water height is the
/// plane every bent ray is cut at; a ray that leaves the region through a pane is not bent again (recorded in ADR 0087).</item>
/// <item><b>The legs through the water</b>. The light is dimmed per channel by Beer-Lambert with the extinction
/// <c>K_c</c> of the receiver's frame's own water fog (<see cref="Extinction"/>, rule B): the sun's along its bent path <c>L_s = d / cos θr</c>
/// (<see cref="SunLeg"/>), the sky's by the diffuse transmittance of the surface <see cref="SkyTransmittance"/> and over <see cref="SkyPath"/> times the
/// depth <c>d</c> (<see cref="SkyLeg"/>).</item>
/// </list>
/// <see cref="WaterView.Ior"/> is the one index of refraction of the bake and the page: the page's constant is <c>IOR</c> in
/// <c>eng/map-demo/view3d-water.js</c> (a unit test reads that file, so the two cannot drift apart).
/// </summary>
internal static class Underwater {
    /// <summary>
    /// The version of the submerged light, written into a wet region's reuse key (and only a wet one's: <see cref="IsWet"/>), so a change that alters
    /// what lights a submerged receiver re-bakes the wet regions once and leaves every dry region's key, files and bytes alone (ADR 0087).
    /// </summary>
    internal const int Version = 6;

    /// <summary>
    /// The share of a lit point's linear luminance that the sun's term adds: <c>f = 1 - Y(without) / Y(with)</c> from the
    /// point graded twice, with its sun term and with the sun fully blocked, on whatever light path graded it (classic, HDR or PBR, specular included;
    /// no linearity is assumed). Stored as a byte (rounded, 0..255); 0 where the point is black. The 3D page multiplies the sun's share of the bed's
    /// light by its caustic gain, so the bed's mean light is unchanged (ADR 0087). A derived render value, no environment field.
    /// </summary>
    internal static byte SunShare(Vec3 withSun, Vec3 withoutSun) {
        static double Y(Vec3 c) => SkyLight.LuminanceWeights.X * c.X + SkyLight.LuminanceWeights.Y * c.Y + SkyLight.LuminanceWeights.Z * c.Z;
        double with = Y(withSun), without = Y(withoutSun);
        if (!(with > 0) || !double.IsFinite(with) || !double.IsFinite(without)) return 0;
        double share = Math.Clamp(1 - without / with, 0, 1);
        return (byte)Math.Round(share * 255, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The least depth below the water's top (metres) at which a receiver counts as under it (ADR 0087). The drape's bilinear heights of a
    /// flat region at exactly the water height can fall a few 1e-15 below it, and such a texel is not under water: one threshold, used by the 3D
    /// drape, the 2D tile and the shadow tracer alike.
    /// </summary>
    internal const double MinDepth = 1e-6;

    /// <summary>The depth of <paramref name="receiver"/> under <paramref name="waterHeight"/> (metres), or 0 when it is not submerged by more than <see cref="MinDepth"/>
    /// (or either is not a number).</summary>
    internal static double DepthBelow(double waterHeight, double receiver) {
        double depth = waterHeight - receiver;
        return depth > MinDepth && double.IsFinite(depth) ? depth : 0;
    }

    /// <summary>Whether <paramref name="receiver"/> lies under <paramref name="waterHeight"/> by more than <see cref="MinDepth"/>.</summary>
    internal static bool IsSubmerged(double waterHeight, double receiver) => DepthBelow(waterHeight, receiver) > 0;

    /// <summary>The index of refraction of the water, shared with the page and the pane's interface (<see cref="WaterView.Ior"/>).</summary>
    internal const double Ior = WaterView.Ior;

    /// <summary>
    /// The share of a uniform sky's light that crosses a flat surface: the unpolarized Fresnel transmittance averaged over the sky's
    /// hemisphere with the weight <c>cos θ</c>, <c>2 ∫ T_F(θ) cos θ sin θ dθ</c> = 0.93359 at <c>n</c> 1.333 (a unit test integrates it).
    /// </summary>
    internal const double SkyTransmittance = 0.934;

    /// <summary>
    /// The sky's light's mean path under water per metre of depth: the mean of <c>1 / cos θr</c> over the light that reaches a
    /// horizontal bed from a uniform sky, weighted by its irradiance (<c>T_F cos θi</c>), = 1.19303 at <c>n</c> 1.333 (a unit test integrates it;
    /// "1.19" is this to two places). It is the thin-water limit; at an optical depth of 0.5 the best single factor is 1.188.
    /// </summary>
    internal const double SkyPath = 1.193;

    /// <summary>The floor of a fog channel in linear light (rule B): a black channel would make the extinction infinite.</summary>
    internal const double FogFloor = 1 / 255d;

    /// <summary>
    /// The water's extinction per metre, per channel, from a frame's own water fog (rule B): <c>σ = kd ln(1 / 0.98)</c>, the viewer's
    /// grey extinction (<c>D = 0.98^(l kd)</c>, <see cref="WaterFog"/>), and <c>K_c = σ (1 + ln(c_max / c_c))</c> with <c>c</c> the fog colour in
    /// linear light (the viewer's <c>srgb_to_linear</c>), each channel floored at <see cref="FogFloor"/>. The clearest channel then loses light at the
    /// viewer's own rate, and after one fog length (<c>1 / σ</c>) white light has taken the fog colour's hue. A derived value: no fog field ships.
    /// </summary>
    internal static Vec3 Extinction(Vec3 fogColor, double density) {
        double sigma = Math.Max(double.IsFinite(density) ? density : 0, 0) * Math.Log(1 / WaterFog.Falloff);
        static double Linear(double c) => Math.Max(WaterFog.SrgbToLinear(Math.Clamp(double.IsFinite(c) ? c : 0, 0, 1)), FogFloor);
        double r = Linear(fogColor.X), g = Linear(fogColor.Y), b = Linear(fogColor.Z), max = Math.Max(r, Math.Max(g, b));
        return new Vec3(sigma * (1 + Math.Log(max / r)), sigma * (1 + Math.Log(max / g)), sigma * (1 + Math.Log(max / b)));
    }

    /// <summary>The extinction of a frame's water (<see cref="Extinction(Vec3, double)"/>).</summary>
    internal static Vec3 Extinction(EnvironmentFrame frame) => Extinction(frame.WaterFogColor, frame.WaterFogDensity);

    /// <summary>Beer-Lambert per channel over <paramref name="path"/> metres of water with the extinction <paramref name="extinction"/>.</summary>
    internal static Vec3 Transmit(Vec3 extinction, double path) {
        double l = Math.Max(double.IsFinite(path) ? path : 0, 0);
        return new Vec3(Math.Exp(-extinction.X * l), Math.Exp(-extinction.Y * l), Math.Exp(-extinction.Z * l));
    }

    /// <summary>
    /// The sun's leg: the share of each channel of the direct light that reaches a receiver <paramref name="depth"/> metres under the top,
    /// along the bent path <c>L_s = d / cos θr</c>. The surface's own loss is the beam's (<see cref="SunInWater.Beam"/>), not this.
    /// </summary>
    internal static Vec3 SunLeg(Vec3 extinction, double depth, in SunInWater sun) => Transmit(extinction, depth / sun.Direction.Z);

    /// <summary>The sky's leg: <c>0.934 T_c(1.193 d)</c>, the share of each channel of the sky's light that reaches a receiver
    /// <paramref name="depth"/> metres under the top.</summary>
    internal static Vec3 SkyLeg(Vec3 extinction, double depth) => Transmit(extinction, SkyPath * depth) * SkyTransmittance;

    /// <summary>The sun under water for one air direction: the bent direction and the beam's factor.</summary>
    /// <param name="Direction">The unit vector toward the sun under water (<c>l_r</c>); its z is positive.</param>
    /// <param name="Beam">The beam factor <c>T_F cos θi / cos θr</c> (0 to 1: <c>cos θi</c> is below <c>cos θr</c>).</param>
    /// <param name="Transmittance">The unpolarized Fresnel transmittance <c>T_F</c> of the surface for this sun.</param>
    internal readonly record struct SunInWater(Vec3 Direction, double Beam, double Transmittance) {
        /// <summary>
        /// The facing the light model puts where <c>clamp(n . l, 0, 1)</c> was for a submerged receiver with unit normal <paramref name="normal"/>:
        /// <c>max(n . l_r, 0)</c> times the beam factor, 0 to 1.
        /// </summary>
        internal double Facing(Vec3 normal) {
            double facing = normal.Dot(Direction);
            if (!(facing > 0)) return 0;
            return Math.Min(facing * Beam, 1);
        }
    }

    /// <summary>
    /// The sun under a flat water top for the unit air direction <paramref name="toLight"/>, or null when the light body is not above the horizon
    /// (or the direction is not a number): nothing reaches the water from there, and the straight light model stands.
    /// </summary>
    internal static SunInWater? Refract(Vec3 toLight) {
        if (!toLight.IsFinite || !(toLight.Z > 0)) return null;
        double length = toLight.Length;
        if (!(length > 0)) return null;
        double cosI = toLight.Z / length;
        double sinI = Math.Sqrt(Math.Max(1 - cosI * cosI, 0));
        double sinR = sinI / Ior, cosR = Math.Sqrt(Math.Max(1 - sinR * sinR, 0));
        // The same azimuth: the horizontal part shrinks by 1 / n, the vertical part is cos θr.
        double horizontal = sinI > 1e-15 ? sinR / sinI : 0;
        var direction = new Vec3(toLight.X / length * horizontal, toLight.Y / length * horizontal, cosR);
        double transmittance = Transmittance(cosI);
        return new SunInWater(direction, transmittance * cosI / cosR, transmittance);
    }

    /// <summary>The unpolarized Fresnel transmittance of the air-water interface at the cosine <paramref name="cosine"/> between the ray and the
    /// normal: one minus <see cref="WaterView.Fresnel"/> (the page's reflectance for the surface and the panes).</summary>
    internal static double Transmittance(double cosine) => 1 - WaterView.Fresnel(cosine);

    /// <summary>
    /// Whether a region has water over any of its terrain: the lowest of its 256 x 256 terrain samples lies under <paramref name="waterHeight"/>.
    /// Only such a region enters any submerged branch of the bake and writes <see cref="Version"/> into its key, so a dry region's keys, files and
    /// bytes are what they were before ADR 0087 (the drape's bilinear heights never fall below the lowest sample).
    /// </summary>
    internal static bool IsWet(Func<double, double, double> terrainAt, double waterHeight) {
        if (!double.IsFinite(waterHeight)) return false;
        for (int y = 0; y < 256; ++y)
            for (int x = 0; x < 256; ++x) {
                double h = terrainAt(x, y);
                if (double.IsFinite(h) && h < waterHeight) return true;
            }
        return false;
    }
}
