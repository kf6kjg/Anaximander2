using System;
using System.Linq;
using System.Threading;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// E2: what lights a surface in a frame, in the viewer's own absolute terms (ADR 0049). A pure function of the frame, written so that a
/// browser shader can implement the same arithmetic and the server render stays its reference (ADRs 0047 to 0051). Linear
/// light throughout. Every frame, Halcyon's default included, is lit by its own values: nothing is normalized to the default sky.
/// <para>
/// Followed from Firestorm 26.5.0 (<c>e5a7184a</c>), read, not copied, for a legacy (non-PBR) diffuse surface in the deferred renderer with a sky
/// whose <c>reflection_probe_ambiance</c> is 0, which is the value every sky of Halcyon's default day stores (ADR 0049):
/// </para>
/// <list type="bullet">
/// <item><b>The light body's colour.</b> The sunlight colour scaled down so that its largest channel is at most 1, then clamped to 0..1
/// (<c>pipeline.cpp</c> 6426-6440). The moon lights with the same colour (<c>LLSettingsSky::getMoonlightColor</c> returns the sunlight
/// colour, <c>llsettingssky.cpp</c> 1686-1689); the deferred shaders never read <c>moon_brightness</c>. Neither body up: no light (6443-6449).</item>
/// <item><b>Sunlit</b>: that colour times <c>exp(-light_atten / max(1e-6, L.z))</c> with <c>light_atten = (blue_density + 0.25 haze_density)
/// density_multiplier max_y</c> (<c>atmosphericsFuncs.glsl</c> 66, 75-76), converted with <c>srgb_to_linear</c> and multiplied by
/// <c>RenderHDRSkySunlightScale</c> (1.0, <c>settings.xml</c> 13370; <c>atmosphericsFuncs.glsl</c> 154-163).</item>
/// <item><b>Amblit</b>: <c>pow(ambient + (1 - ambient) cloud_shadow 0.5, 0.9) * 0.57</c> times <c>1 - (0.5 min(|n . L|, 1))^2</c>, converted
/// with <c>srgb_to_linear</c>, reduced to its luminance (0.2126, 0.7152, 0.0722) and multiplied by <c>RenderSkyAmbientScale</c> (1.0,
/// <c>settings.xml</c> 13381) (<c>atmosphericsFuncs.glsl</c> 110-125, 137-164). With the probe ambiance 0 the reflection probes give back
/// exactly this amblit (<c>reflectionProbeF.glsl</c> 569-571, <c>llreflectionmapmanager.cpp</c> 1142, 1220).</item>
/// <item><b>The surface</b>: <c>albedo * (amblit + min(clamp(n . L, 0, 1), lit fraction) * sunlit)</c> plus the local lights
/// (<c>class3/deferred/softenLightF.glsl</c> 157, 208-240 and 279-283 outside classic mode; <c>pointLightF.glsl</c>, <c>multiPointLightF.glsl</c>
/// and <c>spotLightF.glsl</c> add linear light, unscaled outside classic mode).</item>
/// </list>
/// What happens to the result on its way to the screen (no exposure, no tonemap, the sky's legacy gamma) is <see cref="DisplayTransform"/>.
/// <para>
/// <b>Other skies</b> (ADR 0049 amendment, <see cref="LightingPath"/>). A sky <b>without</b> <c>reflection_probe_ambiance</c> takes the viewer's
/// classic mode (<c>llsettingsvo.cpp</c> 810): the ambient stays coloured and in its sRGB-like scale (no <c>srgb_to_linear</c>, no luminance,
/// <c>atmosphericsFuncs.glsl</c> 154-159), the sunlit colour is neither linearized nor anything but scaled by 1.35 (<c>softenLightF.glsl</c>
/// 159-160), the legacy branch is <c>srgb_to_linear(amblit * 0.9 + linear_to_srgb(min(pow(da, 1.2), scol)) * sunlit * 0.7)</c> (226-233),
/// times the albedo and the classic <c>final_scale</c> 1.1 (279-283); local lights are scaled by 0.9 (<c>pointLightF.glsl</c> 153-156,
/// <c>multiPointLightF.glsl</c> 173-176, <c>spotLightF.glsl</c> 271-275). A sky with the key above 0 takes the HDR path: its surfaces
/// are lit as here (the reflection-probe ambient that the viewer mixes in by the ambiance, <c>reflectionProbeF.glsl</c> 569-571, needs a
/// probe capture of the scene and is not modelled), and its haze, sky and display differ (<see cref="Haze"/>, <see cref="DisplayTransform"/>).
/// </para>
/// </summary>
internal sealed class SkyLight {
    /// <summary>The viewer's floor of <c>L.z</c> in <c>1 / L.z</c> (<c>atmosphericsFuncs.glsl</c> 75).</summary>
    internal const double MinLightZ = 1e-6;
    /// <summary>The shader's ambient exponent and scale (<c>atmosphericsFuncs.glsl</c> 125: <c>pow(tmpAmbient, 0.9) * 0.57</c>).</summary>
    internal const double AmbientExponent = 0.9, AmbientScale = 0.57;
    /// <summary>The viewer's defaults of <c>RenderHDRSkySunlightScale</c> and <c>RenderSkyAmbientScale</c> (<c>settings.xml</c> 13370, 13381).</summary>
    internal const double SunlightSetting = 1.0, AmbientSetting = 1.0;
    /// <summary>The luminance weights the shader reduces the ambient to (<c>atmosphericsFuncs.glsl</c> 157).</summary>
    internal static readonly Vec3 LuminanceWeights = new(0.2126, 0.7152, 0.0722);

    /// <summary>The cloud-adjusted ambient, <c>ambient + (1 - ambient) * cloud_shadow * 0.5</c> (the haze uses it as it is).</summary>
    internal Vec3 Ambient { get; }
    /// <summary>The light body's colour as the deferred shaders receive it: largest channel at most 1, black when neither body is up.</summary>
    internal Vec3 LightColor { get; }
    /// <summary>The light body's colour after the atmosphere, <c>sunlit</c> before its conversion to linear light (the haze uses this one).</summary>
    internal Vec3 BodyColor { get; }
    /// <summary>Linear irradiance of the light body on a surface facing it; zero when no body is up.</summary>
    internal Vec3 Direct { get; }
    /// <summary>Unit vector towards the lighting body.</summary>
    internal Vec3 Direction { get; }
    internal EnvironmentFrame Frame { get; }
    /// <summary>The light body's direction under a flat water top (ADR 0087, <see cref="Underwater.Refract"/>), or null when no body is above the
    /// horizon: what a submerged receiver's sun term uses.</summary>
    internal Underwater.SunInWater? SunUnderWater { get; }
    /// <summary>The frame's water's extinction per metre and channel (ADR 0087, rule B: <see cref="Underwater.Extinction(EnvironmentFrame)"/>).</summary>
    internal Vec3 WaterExtinction { get; }
    /// <summary>The viewer path of the frame's sky.</summary>
    internal LightingPath Path { get; }
    /// <summary>The viewer's <c>sky_hdr_scale</c>: <c>sqrt(gamma) * 2</c> on the HDR path (<c>llsettingsvo.cpp</c> 831-834), else 1 (856).</summary>
    internal double HdrScale { get; }
    /// <summary>The scale of local (prim) lights: 0.9 in classic mode, else 1.</summary>
    internal double LightScale => Path == LightingPath.Classic ? 0.9 : 1;
    /// <summary>The water shader's <c>sunlit</c> (<c>waterF.glsl</c> 217, 256): <see cref="Direct"/>, but in classic mode not linearized
    /// (<c>atmosphericsFuncs.glsl</c> 154-163).</summary>
    internal Vec3 WaterSunlit => Path == LightingPath.Classic ? BodyColor * SunlightSetting : Direct;
    /// <summary>Classic mode's sunlit multiplier and combine weights (<c>softenLightF.glsl</c> 159-160, 226-233) and its final scale (279-283).</summary>
    internal const double ClassicSunlit = 1.35, ClassicAmbientWeight = 0.9, ClassicSunWeight = 0.7, ClassicSunExponent = 1.2, ClassicFinalScale = 1.1;
    private readonly Vec3 _ambientBase;

    internal SkyLight(EnvironmentFrame frame) {
        Frame = frame;
        Path = frame.Path;
        HdrScale = Path == LightingPath.Hdr ? Math.Sqrt(Math.Max(frame.Gamma, 0)) * 2 : 1;
        Direction = frame.LightDirection;
        SunUnderWater = Underwater.Refract(Direction);
        WaterExtinction = Underwater.Extinction(frame);
        var ambient = frame.Ambient;
        Ambient = ambient + (new Vec3(1, 1, 1) - ambient) * (frame.CloudShadow * 0.5);
        _ambientBase = Ambient.Map(a => Math.Pow(Math.Max(a, 0), AmbientExponent) * AmbientScale);
        LightColor = frame.SunUp || frame.MoonUp ? BodyLightColor(frame.SunlightColor) : default;
        var atten = (frame.BlueDensity + new Vec3(1, 1, 1) * (frame.HazeDensity * 0.25)) * (frame.DensityMultiplier * frame.MaxY);
        double factor = 1 / Math.Max(Direction.Z, MinLightZ);
        BodyColor = LightColor * new Vec3(Math.Exp(-atten.X * factor), Math.Exp(-atten.Y * factor), Math.Exp(-atten.Z * factor));
        Direct = BodyColor.Map(c => WaterFog.SrgbToLinear(c) * SunlightSetting);
    }

    /// <summary>The viewer's light colour for the deferred shaders: scaled so the largest channel is at most 1, then clamped to 0..1.</summary>
    internal static Vec3 BodyLightColor(Vec3 sunlight) {
        double max = Math.Max(sunlight.X, Math.Max(sunlight.Y, sunlight.Z));
        if (max > 1) sunlight *= 1 / max;
        return sunlight.Clamp(0, 1);
    }

    /// <summary>The viewer's <c>ambientLighting</c>: a touch less ambient light on surfaces that face the light body or away from it.</summary>
    internal double AmbientFacing(Vec3 normal) {
        double facing = Math.Min(Math.Abs(normal.Dot(Direction)), 1) * 0.5;
        return double.IsFinite(facing) ? 1 - facing * facing : 1;
    }

    /// <summary>Linear ambient irradiance on a surface with the given unit normal: grey, the luminance of the viewer's amblit.</summary>
    internal double AmbientIrradiance(Vec3 normal) {
        double facing = AmbientFacing(normal);
        return (LuminanceWeights.X * WaterFog.SrgbToLinear(_ambientBase.X * facing)
            + LuminanceWeights.Y * WaterFog.SrgbToLinear(_ambientBase.Y * facing)
            + LuminanceWeights.Z * WaterFog.SrgbToLinear(_ambientBase.Z * facing)) * AmbientSetting;
    }

    /// <summary>Classic mode's <c>amblit</c> on a surface with the given unit normal: coloured and not linearized,
    /// <c>pow(tmpAmbient, 0.9) * 0.57 * ambientLighting</c> times <c>RenderSkyAmbientScale</c> (<c>atmosphericsFuncs.glsl</c> 125, 137-164).</summary>
    internal Vec3 ClassicAmblit(Vec3 normal) => _ambientBase * (AmbientFacing(normal) * AmbientSetting);

    /// <summary>Linear irradiance from the sky on an unshadowed surface with the given unit normal.</summary>
    internal Vec3 Irradiance(Vec3 normal) => Irradiance(normal, 0);

    /// <summary>
    /// Irradiance on a surface that the light body reaches only by the fraction <c>1 - shadow</c> (E4, ADR 0035). As in the viewer, the direct
    /// term is <c>min(n . L, 1 - shadow)</c> times the sunlit colour (<c>softenLightF.glsl</c> 236: <c>min(da, scol)</c>); the ambient is the sky's
    /// and is not shadowed. <c>shadow</c> is 0 (lit) to 1. A receiver <paramref name="depth"/> metres under its region's water (ADR 0087; 0 or less:
    /// not submerged) takes the substitutions of ADR 0087 on every path: the direct term's <c>da</c> is the refracted light's,
    /// <c>max(n . l_r, 0) T_F cos θi / cos θr</c>, in the same place; the sunlit colour is dimmed per channel by the sun's leg and the
    /// ambient by the sky's (<see cref="Underwater.SunLeg"/>, <see cref="Underwater.SkyLeg"/>), on the colours, never inside <c>min()</c>.
    /// A body not above the horizon sends no direct light under water.
    /// </summary>
    internal Vec3 Irradiance(Vec3 normal, double shadow, double depth = 0) {
        double lit = 1 - Math.Clamp(double.IsNaN(shadow) ? 0 : shadow, 0, 1);
        if (depth > 0) {
            var sky = Underwater.SkyLeg(WaterExtinction, depth);
            Vec3 sun = default;
            double bent = 0;
            if (SunUnderWater is { } water) { bent = water.Facing(normal); sun = Underwater.SunLeg(WaterExtinction, depth, water); }
            if (double.IsNaN(bent)) bent = 0;
            if (Path == LightingPath.Classic) return ClassicIrradiance(normal, bent, lit, sun, sky);
            double amblit = AmbientIrradiance(normal);
            return new Vec3(amblit, amblit, amblit) * sky + Direct * sun * Math.Min(bent, lit);
        }
        double facing = Math.Clamp(normal.Dot(Direction), 0, 1);
        if (double.IsNaN(facing)) facing = 0;
        if (Path == LightingPath.Classic) return ClassicIrradiance(normal, facing, lit);
        double ambient = AmbientIrradiance(normal);
        return new Vec3(ambient, ambient, ambient) + Direct * Math.Min(facing, lit);
    }

    /// <summary>
    /// Classic mode's per-channel factor of the linear albedo: <c>1.1 * srgb_to_linear(amblit * 0.9 + linear_to_srgb(min(da^1.2, lit)) * sunlit
    /// * 1.35 * 0.7)</c>, with <c>amblit</c> the coloured <c>pow(tmpAmbient, 0.9) * 0.57 * ambientLighting</c> and <c>sunlit</c> the attenuated
    /// light colour, neither linearized. Under water (ADR 0087) <c>amblit</c> takes the sky's leg <paramref name="skyLeg"/> and
    /// <c>sunlit</c> the sun's <paramref name="sunLeg"/>, per channel on those colours, inside the sRGB mixing as the viewer's terms are.
    /// </summary>
    private Vec3 ClassicIrradiance(Vec3 normal, double facing, double lit) {
        double ambientFacing = AmbientFacing(normal);
        double sun = WaterFog.LinearToSrgb(Math.Clamp(Math.Min(Math.Pow(facing, ClassicSunExponent), lit), 0, 1));
        double Channel(double ambientBase, double body) =>
            ClassicFinalScale * WaterFog.SrgbToLinear(ambientBase * ambientFacing * AmbientSetting * ClassicAmbientWeight
                + sun * body * SunlightSetting * ClassicSunlit * ClassicSunWeight);
        return new Vec3(Channel(_ambientBase.X, BodyColor.X), Channel(_ambientBase.Y, BodyColor.Y), Channel(_ambientBase.Z, BodyColor.Z));
    }

    private Vec3 ClassicIrradiance(Vec3 normal, double facing, double lit, Vec3 sunLeg, Vec3 skyLeg) {
        var amblit = _ambientBase * skyLeg;
        var sunlit = BodyColor * sunLeg;
        double ambientFacing = AmbientFacing(normal);
        double sun = WaterFog.LinearToSrgb(Math.Clamp(Math.Min(Math.Pow(facing, ClassicSunExponent), lit), 0, 1));
        double Channel(double ambientBase, double body) =>
            ClassicFinalScale * WaterFog.SrgbToLinear(ambientBase * ambientFacing * AmbientSetting * ClassicAmbientWeight
                + sun * body * SunlightSetting * ClassicSunlit * ClassicSunWeight);
        return new Vec3(Channel(amblit.X, sunlit.X), Channel(amblit.Y, sunlit.Y), Channel(amblit.Z, sunlit.Z));
    }

    /// <summary>The light body is above the horizon and has colour, so a structure or a hill can shade a surface from it.</summary>
    internal bool CanCastShadows => Direction.Z > 0 && (Frame.SunUp || Frame.MoonUp) && (Direct.X > 0 || Direct.Y > 0 || Direct.Z > 0);
}

/// <summary>
/// A point of a visible surface as the shading functions see it. Region axes, metres; <see cref="Normal"/> is a unit vector.
/// <see cref="Shadow"/> is the fraction (0 lit, 1 shadowed) of the direct light that structures or terrain between the point and the light
/// body take away (<see cref="HeightShadow"/>); it is part of the point because it is a property of the surface's surroundings, not of the frame.
/// <see cref="Depth"/> is how far the point lies under its own region's water (ADR 0087; 0 or less: not under it, the default): a submerged point's
/// direct light is the sun's refracted one, and the sun's and the sky's light are dimmed along their legs through the water (<see cref="Underwater"/>).
/// </summary>
internal readonly record struct SurfacePoint(double X, double Y, double Z, Vec3 Normal, bool Emissive, double Shadow = 0, double Depth = 0) {
    internal static readonly Vec3 Up = new(0, 0, 1);
    /// <summary>The point lies under its region's water (<see cref="Depth"/> above 0).</summary>
    internal bool Submerged => Depth > 0;
    internal static SurfacePoint Flat(double x, double y, double z, bool emissive = false) => new(x, y, z, Up, emissive);
}

/// <summary>
/// E2 as a per-surface function: <c>shade(surface colour, surface point, frame, lights) -> colour</c> (ADR 0049).
/// <list type="bullet">
/// <item><b>Absolute light.</b> The 8-bit sRGB colour is converted to linear light (the viewer's <c>srgb_to_linear</c>), multiplied per
/// channel by the irradiance <c>sky(n, shadow) + lights</c> (<see cref="SkyLight"/>, <see cref="SceneLights"/>), clamped to 0..1 and
/// converted back with <c>linear_to_srgb</c>. No gain, no reference frame: the default sky lights flat ground by its own sun and ambient
/// like any other sky.</item>
/// <item><b>Shadow</b> (E4): the direct term is <c>min(n . L, 1 - s)</c>, never the sky's ambient light and never a prim light.</item>
/// <item><b>Emissive</b> surfaces (a fullbright or glowing face) are returned unchanged: no darkening, no hillshade, no lights, no shadow. A
/// fullbright face is what the viewer draws (unlit, its texture colour in linear light); for glow see ADR 0049.</item>
/// <item>The sky's gamma is not applied here: the viewer applies it once, to the finished picture (<see cref="DisplayTransform"/>, run by the
/// final <see cref="Haze"/> stage).</item>
/// <item>Alpha is kept.</item>
/// </list>
/// Immutable after construction; one instance serves any number of threads.
/// </summary>
internal sealed class LightGrade {
    private readonly SkyLight _sky;
    private readonly SceneLights _lights;
    private static readonly double[] ToLinear = BuildToLinear();

    internal SkyLight Sky => _sky;
    internal SceneLights Lights => _lights;

    private PbrShade _pbr;
    /// <summary>
    /// The PBR shading of the same frame and lights (ADR 0083), yaw-averaged when this grade is: built on first use, so a picture
    /// without a PBR fragment never pays for it. Thread-safe.
    /// </summary>
    internal PbrShade Pbr => LazyInitializer.EnsureInitialized(ref _pbr, () => new PbrShade(_sky.Frame, _lights, _yawAveraged));

    /// <summary>
    /// A PBR fragment (ADR 0083) seen straight down (the 2D tile's and a sprite's camera), lit in linear light and not
    /// clamped: its 8-bit sRGB base colour (the sampler's <c>texel * factor</c>) read back to linear light, the face's other factors, the
    /// fragment's normal, its lit share and position. Fullbright and glow do not apply.
    /// </summary>
    internal Vec3 ShadePbrLinear(SKColor surface, PbrFaceShading face, in SurfacePoint point) {
        var sample = face.Sample(new Vec3(ToLinear[surface.Red], ToLinear[surface.Green], ToLinear[surface.Blue]), point.Normal);
        double lit = 1 - Math.Clamp(double.IsNaN(point.Shadow) ? 0 : point.Shadow, 0, 1);
        return Pbr.ShadeLinear(sample, SurfacePoint.Up, lit, new Vec3(point.X, point.Y, point.Z), face.Pass, depth: point.Depth);
    }

    /// <summary>As <see cref="ShadePbrLinear(SKColor, PbrFaceShading, in SurfacePoint)"/> for a fragment of a face with data textures:
    /// the fragment's own occlusion, metallic, roughness, emissive and shading normal replace the face's factors.</summary>
    internal Vec3 ShadePbrLinear(SKColor surface, PbrFaceShading face, in PbrFragmentData data, in SurfacePoint point) {
        var sample = face.Sample(new Vec3(ToLinear[surface.Red], ToLinear[surface.Green], ToLinear[surface.Blue]), data);
        double lit = 1 - Math.Clamp(double.IsNaN(point.Shadow) ? 0 : point.Shadow, 0, 1);
        return Pbr.ShadeLinear(sample, SurfacePoint.Up, lit, new Vec3(point.X, point.Y, point.Z), face.Pass, depth: point.Depth);
    }

    /// <summary>As <see cref="ShadePbrLinear(SKColor, PbrFaceShading, in PbrFragmentData, in SurfacePoint)"/>, clamped and encoded; alpha is kept.</summary>
    internal SKColor ShadePbr(SKColor surface, PbrFaceShading face, in PbrFragmentData data, in SurfacePoint point) {
        var linear = ShadePbrLinear(surface, face, data, point);
        return new SKColor(Encode(linear.X), Encode(linear.Y), Encode(linear.Z), surface.Alpha);
    }

    /// <summary>As <see cref="ShadePbrLinear"/>, clamped to 0..1 and encoded as <see cref="Shade"/> encodes; alpha is kept.</summary>
    internal SKColor ShadePbr(SKColor surface, PbrFaceShading face, in SurfacePoint point) {
        var linear = ShadePbrLinear(surface, face, point);
        return new SKColor(Encode(linear.X), Encode(linear.Y), Encode(linear.Z), surface.Alpha);
    }

    /// <summary>
    /// A PBR terrain pixel (ADR 0086): the mixed material <paramref name="sample"/> (its normal already the hillshade normal perturbed by the mixed normal
    /// map) seen straight down, lit in linear light and not clamped, by the deferred pass (terrain is opaque). The 2D tile and the 3D drape share it.
    /// The sky's reflection is read from the 65 x 65 reflected-sky table, not evaluated: terrain only.
    /// </summary>
    internal Vec3 ShadePbrTerrainLinear(in PbrSample sample, in SurfacePoint point) {
        double lit = 1 - Math.Clamp(double.IsNaN(point.Shadow) ? 0 : point.Shadow, 0, 1);
        return Pbr.ShadeLinear(sample, SurfacePoint.Up, lit, new Vec3(point.X, point.Y, point.Z), PbrLightPass.Deferred, skyTable: true, depth: point.Depth);
    }

    /// <summary>As <see cref="ShadePbrTerrainLinear"/>, clamped and encoded as <see cref="Shade"/> encodes, with <paramref name="alpha"/>.</summary>
    internal SKColor ShadePbrTerrain(in PbrSample sample, in SurfacePoint point, byte alpha) {
        var linear = ShadePbrTerrainLinear(sample, point);
        return new SKColor(Encode(linear.X), Encode(linear.Y), Encode(linear.Z), alpha);
    }

    /// <summary>
    /// A PBR texel of the 3D structure bake (ADR 0083), seen head-on (<paramref name="view"/>, the baked face's own
    /// unit normal, so a flat roof is lit as its 2D pixel is; null: <paramref name="normal"/>) and lit with <paramref name="normal"/>, the same or the surface's smooth one (ADR 0099), and graded as <see cref="ShadePbr(SKColor, PbrFaceShading, in SurfacePoint)"/>
    /// grades one: <paramref name="rgb"/> (0xRRGGBB) is the transfer's base colour, <paramref name="shadow"/> the sun's blocked share (0 lit, 1 shadowed).
    /// For a face with data textures the fragment's normal-map tilt (its normal against the source triangle's) turns <paramref name="normal"/>, so a
    /// curved or smoothed texel keeps its own geometry. Returns 0xRRGGBB, not displayed (the caller applies its frame's display step).
    /// A texel <paramref name="depth"/> metres under its region's water (ADR 0087; 0: not under it) is lit by the refracted sun through the water.
    /// </summary>
    internal int ShadePbrTexel(int rgb, in PbrTexel texel, Vec3 point, Vec3 normal, double shadow, double depth = 0, Vec3? view = null) {
        var linear = ShadePbrTexelLinear(rgb, texel, point, normal, shadow, depth, view);
        return Encode(linear.X) << 16 | Encode(linear.Y) << 8 | Encode(linear.Z);
    }

    /// <summary>As <see cref="ShadePbrTexel"/>, in linear light and not clamped: the texel graded with its sun share <paramref name="shadow"/> and, with 1, without the
    /// sun's direct term (the sun share of a submerged texel, ADR 0087, <see cref="Underwater.SunShare"/>).</summary>
    internal Vec3 ShadePbrTexelLinear(int rgb, in PbrTexel texel, Vec3 point, Vec3 normal, double shadow, double depth = 0, Vec3? view = null) {
        var face = texel.Face;
        var baseLinear = new Vec3(ToLinear[(rgb >> 16) & 255], ToLinear[(rgb >> 8) & 255], ToLinear[rgb & 255]);
        PbrSample sample;
        if (texel.HasData) sample = face.Sample(baseLinear, texel.Data with { Normal = Geometry.SmoothNormals.Carry(texel.Data.Normal, texel.SourceNormal, normal) });
        else sample = face.Sample(baseLinear, normal);
        double lit = 1 - Math.Clamp(double.IsNaN(shadow) ? 0 : shadow, 0, 1);
        return Pbr.ShadeLinear(sample, view ?? normal, lit, point, face.Pass, depth: depth);
    }

    private static byte Encode(double linear) => DisplayTransform.ToByte(WaterFog.LinearToSrgb(Math.Clamp(double.IsNaN(linear) ? 0 : linear, 0, 1)));

    internal LightGrade(EnvironmentFrame frame, SceneLights lights) : this(frame, lights, yawAveraged: false) { }

    /// <param name="yawAveraged">
    /// Light a surface that turns about the vertical (a live sprite, ADR 0057): the sky's irradiance is averaged over
    /// <see cref="YawSamples"/> evenly spaced headings of the normal, so the picture is right whichever way the object faces. A face
    /// pointing straight up is unchanged; scene lights, which have positions in the region, are not used.
    /// </param>
    internal LightGrade(EnvironmentFrame frame, SceneLights lights, bool yawAveraged) {
        _sky = new SkyLight(frame);
        _lights = yawAveraged ? SceneLights.None : lights ?? SceneLights.None;
        _yawAveraged = yawAveraged;
    }

    /// <summary>Headings averaged by a yaw-averaged grade.</summary>
    internal const int YawSamples = 32;
    private readonly bool _yawAveraged;
    private static readonly (double Cos, double Sin)[] Yaws = Enumerable.Range(0, YawSamples)
        .Select(i => (Math.Cos(2 * Math.PI * i / YawSamples), Math.Sin(2 * Math.PI * i / YawSamples))).ToArray();

    private Vec3 YawAveragedIrradiance(Vec3 normal, double shadow, double depth) {
        var sum = new Vec3(0, 0, 0);
        foreach (var (cos, sin) in Yaws)
            sum += _sky.Irradiance(new Vec3(normal.X * cos - normal.Y * sin, normal.X * sin + normal.Y * cos, normal.Z), shadow, depth);
        return sum * (1d / YawSamples);
    }

    private static double[] BuildToLinear() {
        var table = new double[256];
        for (int i = 0; i < 256; ++i) table[i] = WaterFog.SrgbToLinear(i / 255d);
        return table;
    }

    /// <summary>The per-channel linear irradiance at a surface point (see the class remarks); not clamped.</summary>
    internal Vec3 Irradiance(in SurfacePoint point) => _yawAveraged ? YawAveragedIrradiance(point.Normal, point.Shadow, point.Depth) :
        _sky.Irradiance(point.Normal, point.Shadow, point.Depth) + _lights.Irradiance(point.X, point.Y, point.Z, point.Normal) * _sky.LightScale;

    /// <summary>E4 can change a pixel for this grade: a light body above the horizon shines. Every frame casts when it does, the default's
    /// included (ADR 0043, which replaces the neutral-frame skip of ADR 0035).</summary>
    internal bool CastsShadows => _sky.CanCastShadows;

    /// <summary>
    /// The lit surface in linear light, not clamped (ADR 0049 amendment, L4): what the viewer hands to its water fog. An emissive surface is
    /// its own colour in linear light.
    /// </summary>
    internal Vec3 ShadeLinear(SKColor surface, in SurfacePoint point) {
        var albedo = new Vec3(ToLinear[surface.Red], ToLinear[surface.Green], ToLinear[surface.Blue]);
        if (point.Emissive) return albedo;
        var lit = albedo * Irradiance(point);
        return new Vec3(double.IsNaN(lit.X) ? 0 : lit.X, double.IsNaN(lit.Y) ? 0 : lit.Y, double.IsNaN(lit.Z) ? 0 : lit.Z);
    }

    internal SKColor Shade(SKColor surface, in SurfacePoint point) {
        if (point.Emissive) return surface;
        var irradiance = Irradiance(point);
        return new SKColor(Channel(surface.Red, irradiance.X), Channel(surface.Green, irradiance.Y), Channel(surface.Blue, irradiance.Z), surface.Alpha);
    }

    /// <summary>
    /// A surface under a given irradiance (the per-channel factor <see cref="Irradiance"/> returns, plus any light the caller adds in the same units),
    /// converted as <see cref="Shade"/> converts: the plants' light grids (ADR 0082) add the local lights a yaw-averaged grade leaves out.
    /// </summary>
    internal static SKColor ShadeUnder(SKColor surface, Vec3 irradiance) =>
        new(Channel(surface.Red, irradiance.X), Channel(surface.Green, irradiance.Y), Channel(surface.Blue, irradiance.Z), surface.Alpha);

    private static byte Channel(byte surface, double irradiance) {
        double linear = ToLinear[surface] * irradiance;
        if (double.IsNaN(linear)) linear = 0;
        return DisplayTransform.ToByte(WaterFog.LinearToSrgb(Math.Clamp(linear, 0, 1)));
    }
}
