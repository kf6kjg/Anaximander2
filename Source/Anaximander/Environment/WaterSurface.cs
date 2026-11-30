using System;
using System.Collections.Generic;
using System.Threading;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// A water normal map as the viewer's water shader samples it (E7, ADR 0050): the finest level the texture cache keeps (at most 32 texels on the
/// longest axis, ADR 0027), each channel read as <c>c / 255 * 2 - 1</c>, bilinear with wrapping in both directions (the GL defaults of a fetched
/// texture), <c>u</c> from the image's left edge and <c>t</c> from its bottom edge as GL addresses a viewer image. Immutable.
/// </summary>
internal sealed class WaterNormalMap {
    /// <summary>The viewer's default image: every channel <c>0x7f</c> (<c>llviewertexture.cpp</c> 395-418), bound for a texture that has no data
    /// (<c>llrender.cpp</c> 227-256, <c>LLViewerTexture::bindDefaultImage</c> 930-944). Read as a normal it is (-1/255, -1/255, -1/255) for every
    /// layer: it leans down, so the shader sees almost no glitter and much more reflection.</summary>
    internal const byte GreyLevel = 0x7f;
    internal static readonly WaterNormalMap Grey = new(1, 1, new[] { Channel(GreyLevel) }, new[] { Channel(GreyLevel) }, new[] { Channel(GreyLevel) }, isGrey: true);

    private readonly int _width, _height;
    private readonly float[] _x, _y, _z;
    internal bool IsGrey { get; }
    internal int Width => _width;
    internal int Height => _height;

    private WaterNormalMap(int width, int height, float[] x, float[] y, float[] z, bool isGrey = false) {
        _width = width; _height = height; _x = x; _y = y; _z = z; IsGrey = isGrey;
    }

    private static float Channel(byte value) => value / 255f * 2 - 1;

    private string _fingerprint;
    /// <summary>A digest of the map's size and texels ("grey" for the viewer's default image): what the void ocean's cache is keyed on.</summary>
    internal string Fingerprint => _fingerprint ??= IsGrey ? "grey" : Digest();
    private string Digest() {
        var bytes = new byte[8 + _x.Length * 12];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), _width); BitConverter.TryWriteBytes(bytes.AsSpan(4), _height);
        Buffer.BlockCopy(_x, 0, bytes, 8, _x.Length * 4); Buffer.BlockCopy(_y, 0, bytes, 8 + _x.Length * 4, _y.Length * 4);
        Buffer.BlockCopy(_z, 0, bytes, 8 + _x.Length * 8, _z.Length * 4);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    /// <summary>The finest kept level of a cached texture (its alpha is not read: the shader reads <c>.xyz</c>).</summary>
    internal static WaterNormalMap From(Texture texture) {
        ArgumentNullException.ThrowIfNull(texture);
        var level = texture.Levels[^1];
        int count = level.Width * level.Height;
        var x = new float[count]; var y = new float[count]; var z = new float[count];
        var pixels = level.Pixels;
        for (int i = 0; i < count; ++i) {
            x[i] = Channel(pixels[i * 4]); y[i] = Channel(pixels[i * 4 + 1]); z[i] = Channel(pixels[i * 4 + 2]);
        }
        return new WaterNormalMap(level.Width, level.Height, x, y, z);
    }

    /// <summary>A map from raw RGB bytes, rows from the top of the image (tests).</summary>
    internal static WaterNormalMap FromRgb(int width, int height, ReadOnlySpan<byte> rgb) {
        if (width < 1 || height < 1 || rgb.Length != width * height * 3) throw new ArgumentException("Invalid normal map size.");
        int count = width * height;
        var x = new float[count]; var y = new float[count]; var z = new float[count];
        for (int i = 0; i < count; ++i) { x[i] = Channel(rgb[i * 3]); y[i] = Channel(rgb[i * 3 + 1]); z[i] = Channel(rgb[i * 3 + 2]); }
        return new WaterNormalMap(width, height, x, y, z);
    }

    /// <summary>The bilinear, wrapped sample at texture coordinates (<paramref name="u"/>, <paramref name="t"/>), already mapped to -1..1.</summary>
    internal Vec3 Sample(double u, double t) {
        double fu = u - Math.Floor(u), ft = t - Math.Floor(t);
        // Our rows run from the top of the image, the viewer's t from the bottom.
        double px = fu * _width - 0.5, py = (1 - ft) * _height - 0.5;
        double x0f = Math.Floor(px), y0f = Math.Floor(py);
        double fx = px - x0f, fy = py - y0f;
        int x0 = Wrap((int)x0f, _width), y0 = Wrap((int)y0f, _height);
        int x1 = x0 + 1 == _width ? 0 : x0 + 1, y1 = y0 + 1 == _height ? 0 : y0 + 1;
        int a = y0 * _width + x0, b = y0 * _width + x1, c = y1 * _width + x0, d = y1 * _width + x1;
        double wa = (1 - fx) * (1 - fy), wb = fx * (1 - fy), wc = (1 - fx) * fy, wd = fx * fy;
        return new Vec3(_x[a] * wa + _x[b] * wb + _x[c] * wc + _x[d] * wd, _y[a] * wa + _y[b] * wb + _y[c] * wc + _y[d] * wd,
            _z[a] * wa + _z[b] * wb + _z[c] * wc + _z[d] * wd);
    }

    private static int Wrap(int index, int size) { int r = index % size; return r < 0 ? r + size : r; }
}

/// <summary>
/// E7: the viewer's water surface for one frame, at a fixed phase, for a camera straight above every point (ADR 0050). A pure, immutable,
/// thread-safe function of the frame's water and sky values and its normal maps; the per-pixel pass is <see cref="WaterSurfacePass"/>.
/// Read in Firestorm 26.5.0 (<c>e5a7184a</c>), not copied: <c>class1/environment/waterV.glsl</c>, <c>class3/environment/waterF.glsl</c>,
/// <c>class1/deferred/deferredUtil.glsl</c> (<c>pbrPunctual</c>, <c>calcDiffuseSpecular</c>), <c>class1/deferred/skyF.glsl</c>,
/// <c>lldrawpoolwater.cpp</c>.
/// <list type="bullet">
/// <item><b>Waves</b> (<c>waterV.glsl</c> 89-104): the position <c>v</c> gets <c>v.x += (cos(0.08 v.x) + sin(0.02 v.y)) * 6</c>, then one normal map
/// is read at <c>v * 0.04</c>, <c>v * (0.45, 0.9)</c> and <c>v * (0.1, 0.2)</c>. The drift terms are <c>direction * time * k</c>; at the map's
/// fixed phase <c>time = 0</c> they vanish, so the wave directions do not move anything. Each read is <c>texture * 2 - 1</c>, and a day-cycle blend
/// mixes two maps by the blend factor (<c>waterF.glsl</c> 142-160). <c>v</c> is the global grid position in metres (a deviation: the viewer's is
/// its agent frame). The viewer evaluates the warp per vertex of 32 m quads (<c>llvowater.cpp</c> 140-203) and interpolates it; the map
/// evaluates it at every sample.</item>
/// <item><b>Fresnel</b> (<c>calculateFresnelFactors</c>, 162-179) with the view from the eye to the water, straight down:
/// <c>df3 = max(0, (v.w1, v.(w2 + w3)/2, v.w3) * fresnel_scale + fresnel_offset)^2</c>, <c>df2 = max(0, (sum df3, v.wavef * fresnel_scale +
/// fresnel_offset))</c>, <c>wavef = (w1 + 0.4 w2 + 0.6 w3) / 2</c> (208).</item>
/// <item><b>Colour</b> (327, 345): <c>mix(refracted, radiance * df2.y, min(1, df2.x)) + punctual</c>, clamped to 0..1.</item>
/// <item><b>Refraction</b> (221, 244): the picture under the water offset on screen by <c>wavef.xy * 3 * scale_above * 2 / max(sqrt(distance), 1)</c>,
/// not offset where the shifted point is above the water (275-278); the map's nominal camera turns that into metres (<see cref="RefractionMetres"/>).</item>
/// <item><b>Reflection</b> (226-228, 299; <c>reflectionProbeF.glsl</c> 742-750): the sky in the direction reflected about
/// <c>normalize(wavef * normal_scale</c> with <c>z</c> doubled<c>)</c>; the map uses the viewer's legacy sky colour (<see cref="SkyRadiance"/>), not a
/// probe, so no scene is reflected and the probe's roughness blur is not modelled.</item>
/// <item><b>Glitter</b> (289-323): <c>pbrPunctual</c> with metallic 1 and perceptual roughness <c>max(blur_multiplier, 0) * 2</c> (the uniform is
/// doubled, <c>lldrawpoolwater.cpp</c> 268; floored at 8/255 inside <c>pbrPunctual</c>), base colour <c>srgb_to_linear(specular)</c> where
/// <c>specular</c> is the light body's colour divided by its length and multiplied by <c>1.5 + 6 (L.x^2 + L.y^2)</c> (<c>lldrawpoolwater.cpp</c>
/// 174-187, 255), on <c>normalize(wavef)</c> (straight down the viewer does not flatten it toward up: <c>vdu</c> is 1), times <c>sunlit</c>, the
/// sun shadow and the haze transmittance (<c>atten</c>); the map applies <c>atten.r</c> in its haze pass, as for every pixel.</item>
/// </list>
/// </summary>
internal sealed class WaterSurface {
    /// <summary>The wave layers' scales per metre and the warp (<c>waterV.glsl</c> 91, 101-104).</summary>
    internal const double BigScale = 0.04, SmallScaleX = 0.45, SmallScaleY = 0.9, MediumScaleX = 0.1, MediumScaleY = 0.2;
    internal const double WarpX = 0.08, WarpY = 0.02, WarpAmplitude = 6;
    /// <summary>The nominal camera (ADR 0050): E3's height above every point (<see cref="Haze.NominalCameraHeight"/>), the viewer's default
    /// vertical field of view (<c>CameraAngle</c> 1.047197551 rad, <c>settings.xml</c> 3076-3086; <c>DEFAULT_FIELD_OF_VIEW</c> 60 degrees,
    /// <c>llcamera.h</c> 36) and a square view.</summary>
    internal const double CameraHeight = Haze.NominalCameraHeight, FieldOfView = 1.047197551;
    /// <summary>The floor of the perceptual roughness inside <c>pbrPunctual</c> and the punctual clamp (<c>deferredUtil.glsl</c> 468; <c>waterF.glsl</c> 323).</summary>
    internal const double MinRoughness = 8.0 / 255.0, PunctualClamp = 10;

    private readonly WaterNormalMap _map, _next;
    private readonly WaveLattice _lattice;
    private readonly double _blend;
    private readonly double _fresnelScale, _fresnelOffset;
    private readonly Vec3 _normalScale;
    private readonly double _refraction;
    private readonly Vec3 _light, _half, _sunlit, _f0;
    private readonly double _r90, _alpha, _vDotH;
    /// <summary>The Schlick term <c>F = F0 + (R90 - F0) (1 - v.h)^5</c>: the view and the light are fixed, so it is the same for every normal.</summary>
    private readonly Vec3 _fresnel;
    private readonly SkyRadiance _sky;

    internal EnvironmentFrame Frame { get; }
    internal WaterNormalMap NormalMap => _map;
    /// <summary>Metres the refracted picture moves per unit of <c>wavef.xy</c> (<see cref="RefractionMetres"/>).</summary>
    internal double RefractionScale => _refraction;
    /// <summary>The glitter's base colour (linear) and grazing reflectance, the light's direction and the light's linear colour (<c>sunlit</c>).</summary>
    internal Vec3 SpecularColor => _f0;
    internal Vec3 Sunlit => _sunlit;

    /// <param name="map">The frame's normal map, <see cref="WaterNormalMap.Grey"/> when the viewer would bind its default image.</param>
    /// <param name="next">The blend's next map, or null (or the same object) when there is one map: the factor is then 0, as in the viewer.</param>
    /// <param name="lattice">The wave layers' scales and the warp: the viewer's (<see cref="WaveLattice.Viewer"/>, the default) or the far ocean
    /// tile's periodic one (<see cref="WaveLattice.Periodic"/>, ADR 0051).</param>
    internal WaterSurface(EnvironmentFrame frame, WaterNormalMap map, WaterNormalMap next = null, WaveLattice lattice = null) {
        ArgumentNullException.ThrowIfNull(frame);
        Frame = frame;
        _lattice = lattice ?? WaveLattice.Viewer;
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _next = next ?? map;
        _blend = ReferenceEquals(_map, _next) ? 0 : Math.Clamp(frame.WaterWaves.NormalBlend, 0, 1);
        var waves = frame.WaterWaves;
        _fresnelScale = waves.FresnelScale; _fresnelOffset = waves.FresnelOffset; _normalScale = waves.NormalScale;
        _refraction = RefractionMetres(waves.ScaleAbove);
        var sky = new SkyLight(frame);
        _light = frame.LightDirection;
        _sunlit = sky.WaterSunlit; // classic mode does not linearize it (waterF.glsl 217, 256; ADR 0049 amendment)
        var half = _light + Up;
        _half = half.Length > 1e-12 ? half.Normalized() : Up; // no body up: the light points straight down (and there is no light)
        _vDotH = Math.Clamp(_half.Z, 0, 1);
        _f0 = SpecularBase(frame);
        double reflectance = Math.Max(_f0.X, Math.Max(_f0.Y, _f0.Z));
        _r90 = Math.Clamp(reflectance * 25, 0, 1);
        double schlick = Math.Pow(Math.Clamp(1 - _vDotH, 0, 1), 5);
        _fresnel = _f0 + (new Vec3(_r90, _r90, _r90) - _f0) * schlick;
        double roughness = Math.Max(Math.Max(waves.BlurMultiplier, 0) * 2, MinRoughness);
        _alpha = roughness * roughness;
        _sky = new SkyRadiance(frame);
    }

    internal static readonly Vec3 Up = new(0, 0, 1);

    /// <summary>A placeholder map for <see cref="FlatOver"/>, which never samples it (its normals are exactly straight up).</summary>
    internal static WaterNormalMap Flat => FlatMap.Value;
    private static readonly Lazy<WaterNormalMap> FlatMap = new(() => WaterNormalMap.FromRgb(1, 1, new byte[] { 128, 128, 255 }));

    /// <summary>The viewer's specular uniform for the water (<c>lldrawpoolwater.cpp</c> 174-187): the light body's colour (the sunlight colour,
    /// which is also the moon's, ADR 0049) divided by its length and multiplied by <c>1.5 + 6 (L.x^2 + L.y^2)</c>, then <c>srgb_to_linear</c>.
    /// Black when neither body is up.</summary>
    internal static Vec3 SpecularBase(EnvironmentFrame frame) {
        if (!frame.SunUp && !frame.MoonUp) return default;
        var color = frame.SunlightColor;
        double length = color.Length;
        if (!(length > 0)) return default;
        var l = frame.LightDirection;
        double scale = (1.5 + 6 * (l.X * l.X + l.Y * l.Y)) / length;
        return (color * scale).Map(WaterFog.SrgbToLinear);
    }

    /// <summary>Metres on the ground per unit of <c>wavef.xy</c> for a camera <see cref="CameraHeight"/> above the point: the screen offset
    /// <c>6 * scale_above / sqrt(H)</c> (of the screen's height) times the height of the view on the ground, <c>2 H tan(fov / 2)</c>.</summary>
    internal static double RefractionMetres(double scaleAbove) =>
        6 * scaleAbove / Math.Max(Math.Sqrt(CameraHeight), 1) * 2 * CameraHeight * Math.Tan(FieldOfView / 2);

    /// <summary>The wave position after the viewer's sweep warp (<c>waterV.glsl</c> 91).</summary>
    internal static (double X, double Y) WarpedPosition(double x, double y) =>
        (x + (Math.Cos(x * WarpX) + Math.Sin(y * WarpY)) * WarpAmplitude, y);

    /// <summary>The three layers' normals (not normalized, as the shader reads them) at global grid position (<paramref name="x"/>, <paramref name="y"/>) metres.</summary>
    internal (Vec3 W1, Vec3 W2, Vec3 W3) Normals(double x, double y) {
        var l = _lattice;
        var (vx, vy) = l.Warp(x, y);
        var w1 = _map.Sample(vx * l.BigX, vy * l.BigY);
        var w2 = _map.Sample(vx * l.SmallX, vy * l.SmallY);
        var w3 = _map.Sample(vx * l.MediumX, vy * l.MediumY);
        if (_blend > 0) {
            w1 = Vec3.Lerp(w1, _next.Sample(vx * l.BigX, vy * l.BigY), _blend);
            w2 = Vec3.Lerp(w2, _next.Sample(vx * l.SmallX, vy * l.SmallY), _blend);
            w3 = Vec3.Lerp(w3, _next.Sample(vx * l.MediumX, vy * l.MediumY), _blend);
        }
        return (w1, w2, w3);
    }

    /// <summary><c>wavef = (w1 + 0.4 w2 + 0.6 w3) / 2</c> (<c>waterF.glsl</c> 208).</summary>
    internal static Vec3 Combine(Vec3 w1, Vec3 w2, Vec3 w3) => (w1 + w2 * 0.4 + w3 * 0.6) * 0.5;

    /// <summary>The viewer's <c>df2</c> for a view straight down, <c>(0, 0, -1)</c> (<c>waterF.glsl</c> 162-179).</summary>
    internal static (double X, double Y) Fresnel(Vec3 w1, Vec3 w2, Vec3 w3, Vec3 wavef, double scale, double offset) {
        static double Term(double viewDot, double scale, double offset) { double d = Math.Max(0, viewDot * scale + offset); return d * d; }
        double a = Term(-w1.Z, scale, offset), b = Term(-(w2.Z + w3.Z) * 0.5, scale, offset), c = Term(-w3.Z, scale, offset);
        return (Math.Max(0, a + b + c), Math.Max(0, -wavef.Z * scale + offset));
    }

    internal (double X, double Y) Fresnel(Vec3 w1, Vec3 w2, Vec3 w3, Vec3 wavef) => Fresnel(w1, w2, w3, wavef, _fresnelScale, _fresnelOffset);

    /// <summary>The refracted picture's offset in metres (east, north) for a wave vector.</summary>
    internal (double East, double North) RefractionOffset(Vec3 wavef) => (wavef.X * _refraction, wavef.Y * _refraction);

    /// <summary>
    /// The viewer's <c>pbrPunctual</c> specular term for metallic 1 seen from straight above, times <c>NdotL</c> and clamped to 0..10
    /// (<c>deferredUtil.glsl</c> 457-520; <c>waterF.glsl</c> 321-323), per unit of incoming light: <paramref name="normal"/> is the unit wave normal.
    /// </summary>
    internal Vec3 Punctual(Vec3 normal) {
        double nDotL = Math.Clamp(normal.Dot(_light), 0.001, 1);
        double nDotV = Math.Clamp(Math.Abs(normal.Z), 0.001, 1);
        double nDotH = Math.Clamp(normal.Dot(_half), 0, 1);
        double r = _alpha, r2 = r * r;
        double g = 2 * nDotL / (nDotL + Math.Sqrt(r2 + (1 - r2) * nDotL * nDotL)) * (2 * nDotV / (nDotV + Math.Sqrt(r2 + (1 - r2) * nDotV * nDotV)));
        double f = (nDotH * r2 - nDotH) * nDotH + 1;
        double d = r2 / (Math.PI * f * f);
        double common = g * d / (4 * nDotL * nDotV) * nDotL;
        return new Vec3(Math.Clamp(_fresnel.X * common, 0, PunctualClamp), Math.Clamp(_fresnel.Y * common, 0, PunctualClamp),
            Math.Clamp(_fresnel.Z * common, 0, PunctualClamp));
    }

    /// <summary>The glitter for a wave vector (normalized here; a vector of no length counts as straight up), in linear light, fully lit.</summary>
    internal Vec3 Glitter(Vec3 wavef) {
        double length = wavef.Length;
        var normal = length > 1e-12 && double.IsFinite(length) ? wavef * (1 / length) : Up;
        return Punctual(normal) * _sunlit;
    }

    /// <summary>The sky's radiance (linear) seen in the reflection of a straight-down view about the IBL normal of <paramref name="wavef"/>.</summary>
    internal Vec3 Reflection(Vec3 wavef) {
        var n = new Vec3(wavef.X * _normalScale.X, wavef.Y * _normalScale.Y, wavef.Z * _normalScale.Z * 2);
        double length = n.Length;
        n = length > 1e-12 && double.IsFinite(length) ? n * (1 / length) : Up;
        return _sky.Reflected(n);
    }

    /// <summary>
    /// One sample of the surface: the viewer's colour for a refracted (linear) colour already looked up, before the haze; <paramref name="lit"/> is
    /// the sun's unshadowed share (E4). Clamped to 0..1 as the shader's output is.
    /// </summary>
    internal Vec3 Shade(Vec3 refracted, Vec3 w1, Vec3 w2, Vec3 w3, Vec3 wavef, double lit) {
        var (dx, dy) = Fresnel(w1, w2, w3, wavef);
        double k = Math.Min(1, dx);
        var reflection = Reflection(wavef) * dy;
        var color = refracted + (reflection - refracted) * k + Glitter(wavef) * lit;
        return color.Clamp(0, 1);
    }

    /// <summary>
    /// Flat water over a colour (sRGB bytes): every layer straight up, no refraction offset, the sun unshadowed. The viewer's terms for a
    /// flat surface seen straight down, used for the void ocean (ADR 0050). The result is the pre-haze sRGB colour.
    /// </summary>
    internal static SKColor FlatOver(SKColor below, EnvironmentFrame frame) {
        var surface = new WaterSurface(frame, Flat);
        var up = Up;
        var refracted = new Vec3(WaterFog.SrgbToLinear(below.Red / 255d), WaterFog.SrgbToLinear(below.Green / 255d), WaterFog.SrgbToLinear(below.Blue / 255d));
        var c = surface.Shade(refracted, up, up, up, Combine(up, up, up), 1);
        return new SKColor(Encode(c.X), Encode(c.Y), Encode(c.Z), below.Alpha);
    }

    internal static byte Encode(double linear) => DisplayTransform.ToByte(WaterFog.LinearToSrgb(Math.Clamp(double.IsNaN(linear) ? 0 : linear, 0, 1)));
}

/// <summary>
/// The viewer's legacy sky colour in a direction (Firestorm 26.5.0 <c>class1/deferred/skyF.glsl</c> 107-208, read, not copied), as the water's
/// reflection probe captures it: the colour doubled and clamped to 0..5, then <c>srgb_to_linear</c> times <c>sky_hdr_scale</c> 1
/// (<c>softenLightF.glsl</c> 195-204; probe ambiance 0, ADR 0049). The dome's 50 m offset is left out; rainbow and halo are 0 (the frame carries
/// no moisture or ice); the glow is the frame's own, as in E3; on the HDR path the radiance is multiplied by <c>sky_hdr_scale</c> (<c>softenLightF.glsl</c> 195-204). Reflected directions of upward normals come from a 65 x 65 table, bilinear.
/// </summary>
internal sealed class SkyRadiance {
    private const int Grid = 65;
    private readonly EnvironmentFrame _frame;
    private readonly Vec3 _lightNorm;
    private readonly Vec3[] _table = new Vec3[Grid * Grid];
    private readonly double _hdrScale;

    internal SkyRadiance(EnvironmentFrame frame) {
        _frame = frame;
        _hdrScale = new SkyLight(frame).HdrScale;
        var l = frame.LightDirection;
        _lightNorm = new Vec3(l.X, l.Y, Math.Max(l.Z, -0.1)); // LLEnvironment::getClampedLightNorm (llenvironment.cpp 1724-1732)
        for (int j = 0; j < Grid; ++j)
            for (int i = 0; i < Grid; ++i) _table[j * Grid + i] = ReflectedExact(Normal(Cell(i), Cell(j)));
    }

    private static double Cell(int index) => index * 2.0 / (Grid - 1) - 1;
    private static Vec3 Normal(double x, double y) {
        double r2 = x * x + y * y;
        if (r2 > 1) { double s = 1 / Math.Sqrt(r2); x *= s; y *= s; r2 = 1; }
        return new Vec3(x, y, Math.Sqrt(Math.Max(0, 1 - r2)));
    }

    /// <summary>The reflection of a straight-down view about a unit normal.</summary>
    internal static Vec3 Reflect(Vec3 n) => new(2 * n.Z * n.X, 2 * n.Z * n.Y, 2 * n.Z * n.Z - 1);

    internal Vec3 ReflectedExact(Vec3 normal) => Linear(Reflect(normal));

    /// <summary>The sky in the reflection about a unit normal: from the table when the normal points up, exactly otherwise.</summary>
    internal Vec3 Reflected(Vec3 normal) {
        if (normal.Z <= 0) return ReflectedExact(normal);
        double fx = (normal.X + 1) * (Grid - 1) / 2, fy = (normal.Y + 1) * (Grid - 1) / 2;
        fx = Math.Clamp(fx, 0, Grid - 1); fy = Math.Clamp(fy, 0, Grid - 1);
        int x0 = Math.Min((int)fx, Grid - 2), y0 = Math.Min((int)fy, Grid - 2);
        double tx = fx - x0, ty = fy - y0;
        var a = _table[y0 * Grid + x0]; var b = _table[y0 * Grid + x0 + 1];
        var c = _table[(y0 + 1) * Grid + x0]; var d = _table[(y0 + 1) * Grid + x0 + 1];
        return Vec3.Lerp(Vec3.Lerp(a, b, tx), Vec3.Lerp(c, d, tx), ty);
    }

    /// <summary>The linear radiance of the sky in a unit direction (region axes, z up).</summary>
    internal Vec3 Linear(Vec3 direction) => Color(direction).Map(c => WaterFog.SrgbToLinear(c) * _hdrScale);

    /// <summary>skyF's colour (after the doubling and clamp) in a unit direction.</summary>
    internal Vec3 Color(Vec3 d) {
        var f = _frame;
        double up = Math.Abs(d.Z) < 1e-6 ? (d.Z < 0 ? -1e-6 : 1e-6) : d.Z;
        double length = up > 0 ? f.MaxY / up : 32000 / -up;
        double dotLight = d.Dot(_lightNorm);
        var sunlight = f.SunUp ? f.SunlightColor : f.SunlightColor * 0.7;
        var lightAtten = (f.BlueDensity + new Vec3(1, 1, 1) * (f.HazeDensity * 0.25)) * (f.DensityMultiplier * f.MaxY);
        var combined = new Vec3(Math.Max(Math.Abs(f.BlueDensity.X) + Math.Abs(f.HazeDensity), 1e-6),
            Math.Max(Math.Abs(f.BlueDensity.Y) + Math.Abs(f.HazeDensity), 1e-6), Math.Max(Math.Abs(f.BlueDensity.Z) + Math.Abs(f.HazeDensity), 1e-6));
        var blueWeight = new Vec3(f.BlueDensity.X / combined.X, f.BlueDensity.Y / combined.Y, f.BlueDensity.Z / combined.Z);
        var hazeWeight = new Vec3(f.HazeDensity / combined.X, f.HazeDensity / combined.Y, f.HazeDensity / combined.Z);
        double offAxis = 1 / Math.Max(1e-6, Math.Max(0, d.Z) + _lightNorm.Z);
        sunlight = new Vec3(sunlight.X * Math.Exp(-lightAtten.X * offAxis), sunlight.Y * Math.Exp(-lightAtten.Y * offAxis), sunlight.Z * Math.Exp(-lightAtten.Z * offAxis));
        double densityDistance = length * f.DensityMultiplier;
        var haze = combined.Map(c => Math.Exp(-c * densityDistance));
        double glowFactor = f.SunUp ? 1 : f.MoonUp ? f.MoonBrightness * 0.25 : 0;
        double glow = Math.Pow(Math.Max(1 - dotLight, 0.001) * f.Glow.X, f.Glow.Z);
        glow = glowFactor < 1 ? 0 : glowFactor * (glow + 0.25);
        var ambient = f.Ambient;
        Vec3 Mix(Vec3 sun, Vec3 amb) => f.BlueHorizon * blueWeight * (sun + amb) + hazeWeight * f.HazeHorizon * (sun * glow + amb);
        var top = Mix(sunlight, ambient);
        var color = top - top * haze;
        var ambientBelow = ambient + new Vec3(Math.Max(0, 1 - ambient.X), Math.Max(0, 1 - ambient.Y), Math.Max(0, 1 - ambient.Z)) * (f.CloudShadow * 0.5);
        var below = Mix(sunlight * Math.Max(0, 1 - f.CloudShadow), ambientBelow);
        var thinner = haze.Map(Math.Sqrt);
        color += (below - color) * thinner.Map(c => 1 - Math.Sqrt(c));
        return (color * 2).Clamp(0, 5);
    }
}

/// <summary>
/// What the picture tells the water surface pass (ADR 0050): for every pixel whether the water surface is its top opaque surface (terrain or an
/// opaque fragment under the water), and the translucent fragments above the water at such pixels, bottom first, to be composited over the
/// shaded surface. Filled by the terrain grade and the rasterizer; one per render.
/// </summary>
internal sealed class WaterSurfaceMask {
    internal bool[] Water { get; }
    internal Dictionary<int, SKColor[]> Above { get; } = new();
    internal int Width { get; }
    internal int Height { get; }
    internal WaterSurfaceMask(int width, int height) { Width = width; Height = height; Water = new bool[checked(width * height)]; }
    internal bool Any => Array.IndexOf(Water, true) >= 0;
}

/// <summary>
/// E7's per-pixel pass (ADR 0050): every pixel whose top surface is the water is replaced by the footprint average of the viewer's water colour,
/// then any translucent fragment above the water is composited over it again; the haze and display step follow as for every pixel.
/// <para>
/// <b>Footprint.</b> A pixel of <c>s</c> metres takes <c>n x n</c> samples, <c>n = clamp(ceil(<see cref="SamplesPerMetre"/> s), 1,
/// <see cref="MaxSamplesPerAxis"/>)</c>: one stratified, jittered sample per cell (one at the centre when <c>n</c> is 1). The jitter is a hash of the
/// pixel's global index and the sample's, so every render of a pixel is the same whatever order or thread draws it. The shaded colours (linear,
/// each clamped to 0..1 as the shader's output is) are averaged, not the normals, so a glint shrinks to its share of the pixel as pixels grow.
/// </para>
/// <para>
/// <b>Refraction.</b> Each sample looks up the picture under the water (the pixel colours this pass found, before any is replaced) at its own point
/// moved by the wobble; a moved point whose pixel is not water (a prim or shore above the water), lies outside the tile or shows another frame
/// is not moved (the viewer's depth test, <c>waterF.glsl</c> 275-278; its clamp to the screen, 246; and the map's hard seams, ADR 0036).
/// </para>
/// </summary>
internal static class WaterSurfacePass {
    internal const double SamplesPerMetre = 4;
    internal const int MaxSamplesPerAxis = 8;

    /// <summary>Samples along each axis of a pixel of <paramref name="metres"/>.</summary>
    internal static int SamplesPerAxis(double metres) => Math.Clamp((int)Math.Ceiling(SamplesPerMetre * metres - 1e-9), 1, MaxSamplesPerAxis);

    /// <summary>The jitter (0..1) of sample <paramref name="index"/> of the pixel at global index (<paramref name="px"/>, <paramref name="py"/>) along <paramref name="axis"/>.</summary>
    internal static double Jitter(long px, long py, int index, int axis) {
        ulong z = unchecked((ulong)px * 0x9E3779B97F4A7C15UL ^ (ulong)py * 0xC2B2AE3D27D4EB4FUL ^ (ulong)(index * 2 + axis) * 0x165667B19E3779F9UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        z ^= z >> 31;
        return (z >> 11) * (1.0 / (1UL << 53));
    }

    /// <summary>Where sample (<paramref name="i"/>, <paramref name="j"/>) of an <paramref name="n"/> x <paramref name="n"/> footprint lies in its pixel
    /// (0..1 east, 0..1 south): the centre of its cell when <paramref name="n"/> is 1, else jittered within its cell by <see cref="Jitter"/>.</summary>
    internal static (double X, double Y) SampleOffset(int n, int i, int j, long px, long py) {
        if (n == 1) return (0.5, 0.5);
        int k = j * n + i;
        return ((i + Jitter(px, py, k, 0)) / n, (j + Jitter(px, py, k, 1)) / n);
    }

    /// <summary>
    /// The footprint average of one pixel over a refracted colour that is the same everywhere (no picture to move): the pixel's south-west corner
    /// at global (<paramref name="west"/>, <paramref name="south"/>) metres, <paramref name="size"/> metres wide, global pixel index
    /// (<paramref name="px"/>, <paramref name="py"/>), <paramref name="n"/> samples per axis. The same samples and arithmetic as <see cref="Apply"/>.
    /// </summary>
    internal static Vec3 FootprintMean(WaterSurface surface, double west, double south, double size, long px, long py, int n, Vec3 refracted, double lit) {
        Vec3 sum = default;
        for (int j = 0; j < n; ++j)
            for (int i = 0; i < n; ++i) {
                var (sx, sy) = SampleOffset(n, i, j, px, py);
                var (w1, w2, w3) = surface.Normals(west + sx * size, south + (1 - sy) * size);
                sum += surface.Shade(refracted, w1, w2, w3, WaterSurface.Combine(w1, w2, w3), lit);
            }
        return sum * (1d / (n * n));
    }

    private static readonly double[] SrgbToLinear = BuildTable();
    private static double[] BuildTable() { var t = new double[256]; for (int i = 0; i < 256; ++i) t[i] = WaterFog.SrgbToLinear(i / 255d); return t; }
    private static Vec3 Linear(SKColor c) => new(SrgbToLinear[c.Red], SrgbToLinear[c.Green], SrgbToLinear[c.Blue]);

    /// <summary>
    /// Shades every water pixel of <paramref name="bitmap"/> (row 0 north) in place. <paramref name="regionX"/> and <paramref name="regionY"/> are
    /// the region's grid coordinates (its south-west corner is at 256 times them, metres). <paramref name="scratch"/> holds at least width x
    /// height colours and is overwritten (the refraction source).
    /// </summary>
    internal static void Apply(SKBitmap bitmap, WaterSurfaceMask mask, PixelEnvironment environment, double regionX, double regionY,
            double waterHeight, SKColor[] scratch, CancellationToken cancellationToken) {
        int width = bitmap.Width, height = bitmap.Height;
        if (mask.Width != width || mask.Height != height || scratch.Length < width * height) throw new ArgumentException("Mismatched water surface buffers.");
        // An opaque 32-bit BGRA tile (DirectBitmap's) is read and written directly; anything else, and any pixel that is not opaque, through Skia.
        bool direct = bitmap.ColorType == SKColorType.Bgra8888 && bitmap.RowBytes == width * 4;
        Span<byte> all = direct ? bitmap.GetPixelSpan() : default;
        for (int y = 0; y < height; ++y) {
            cancellationToken.ThrowIfCancellationRequested();
            var row = direct ? all.Slice(y * width * 4, width * 4) : default;
            for (int x = 0; x < width; ++x)
                scratch[y * width + x] = direct && row[x * 4 + 3] == 255 ? new SKColor(row[x * 4 + 2], row[x * 4 + 1], row[x * 4], 255) : bitmap.GetPixel(x, y);
        }
        double metresX = 256d / width, metresY = 256d / height;
        int n = SamplesPerAxis(Math.Max(metresX, metresY));
        double originX = regionX * 256, originY = regionY * 256;
        long globalColumn = (long)Math.Round(regionX) * width, globalRow = (long)Math.Round(regionY) * height;
        var water = mask.Water;
        for (int y = 0; y < height; ++y) {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < width; ++x) {
                int index = y * width + x;
                if (!water[index]) continue;
                var surface = environment.SurfaceAt(x, y);
                if (surface == null) {
                    // No surface for this frame: E1 alone, with the layers above the water composited back as the rasterizer would have.
                    if (mask.Above.TryGetValue(index, out var kept)) {
                        var plain = scratch[index];
                        foreach (var layer in kept) plain = SourceOver(layer, plain);
                        bitmap.SetPixel(x, y, plain);
                    }
                    continue;
                }
                var shadow = environment.ShadowAt(x, y);
                double lit = shadow == null ? 1 : 1 - shadow.Occlusion(x, y, waterHeight);
                int frame = environment.IndexAt(x, y);
                var own = scratch[index];
                var ownLinear = Linear(own);
                long px = globalColumn + x, py = globalRow + (height - 1 - y);
                Vec3 sum = default;
                for (int j = 0; j < n; ++j)
                    for (int i = 0; i < n; ++i) {
                        var (sx, sy) = SampleOffset(n, i, j, px, py);
                        // Image x grows east, image y grows south; the sample's region position in metres.
                        double localX = (x + sx) * metresX, localY = (height - y - sy) * metresY;
                        var (w1, w2, w3) = surface.Normals(originX + localX, originY + localY);
                        var wavef = WaterSurface.Combine(w1, w2, w3);
                        var (east, north) = surface.RefractionOffset(wavef);
                        double mx = x + sx + east / metresX, my = y + sy - north / metresY;
                        var refracted = ownLinear;
                        if (mx >= 0 && my >= 0 && mx < width && my < height) {
                            int mxi = (int)mx, myi = (int)my, moved = myi * width + mxi;
                            if (water[moved] && environment.IndexAt(mxi, myi) == frame) refracted = Linear(scratch[moved]);
                        }
                        sum += surface.Shade(refracted, w1, w2, w3, wavef, lit);
                    }
                var mean = sum * (1d / (n * n));
                var color = new SKColor(WaterSurface.Encode(mean.X), WaterSurface.Encode(mean.Y), WaterSurface.Encode(mean.Z), own.Alpha);
                if (mask.Above.TryGetValue(index, out var layers))
                    foreach (var layer in layers) color = SourceOver(layer, color);
                if (direct && color.Alpha == 255) {
                    var pixel = all.Slice(index * 4, 4);
                    pixel[0] = color.Blue; pixel[1] = color.Green; pixel[2] = color.Red; pixel[3] = 255;
                }
                else bitmap.SetPixel(x, y, color);
            }
        }
    }

    /// <summary>The rasterizer's own 8-bit source-over (<c>SurfaceRasterizer</c>), so the layers above the water composite exactly as before.</summary>
    internal static SKColor SourceOver(SKColor source, SKColor destination) {
        int a = source.Alpha;
        int inverse = 255 - a;
        return new SKColor(
            (byte)((source.Red * a + destination.Red * inverse + 127) / 255),
            (byte)((source.Green * a + destination.Green * inverse + 127) / 255),
            (byte)((source.Blue * a + destination.Blue * inverse + 127) / 255));
    }
}
