using System;
using System.Collections.Immutable;
using Anaximander.Geometry;

namespace Anaximander.Eep;

/// <summary>
/// The image a projector casts, as the light shader samples it (ADR 0047): filtered in the stored (sRGB-encoded) values, trilinear
/// between mip levels, wrapping at the edges, at a level of detail counted the viewer's way, <c>log2(width)</c> levels from the full
/// image (Firestorm 26.5.0 <c>pipeline.cpp</c> <c>setupSpotLight</c>: <c>lod_range = log2(img-&gt;getWidth())</c>).
/// <para>
/// The colours come from the texture cache's mip chain (<see cref="Texture.Levels"/>, at most 32 texels on the longest axis), so no new
/// processed content exists. The chain does not keep the source size; a chain whose longest axis is the full 32 texels is taken to come
/// from an image <see cref="AssumedLargestAxis"/> texels on its longest axis, so the blur grows with the focus distance as it would for
/// such an image (finer levels than 32 texels are not kept and the 32-texel level stands in for them). A smaller chain is the whole image.
/// </para>
/// <para>
/// A texture that is missing, does not decode or is not a texture projects <see cref="Grey"/>: the viewer binds its generated default
/// image (<c>LLViewerTextureManager::init</c>: 128 x 128, every channel <c>0x7f</c>, opaque) for a texture without image data of its own.
/// It is a constant here; no asset or code is copied.
/// </para>
/// Immutable; safe to share across threads.
/// </summary>
internal sealed class ProjectorTexture {
    /// <summary>The viewer's default image: every channel 0x7f, opaque, 128 pixels wide.</summary>
    internal const byte GreyLevel = 0x7f;
    internal const int GreyWidth = 128;
    /// <summary>Longest axis assumed for an image whose kept chain is capped at <see cref="TextureMipBuilder.MaximumAxis"/> texels.</summary>
    internal const int AssumedLargestAxis = 512;

    internal static readonly ProjectorTexture Grey = new(
        ImmutableArray.Create(new TextureMip(1, 1, ImmutableArray.Create(GreyLevel, GreyLevel, GreyLevel, (byte)255))), GreyWidth, isGrey: true);

    // Index 0 is the 1 x 1 level, the last the finest kept (the order of Texture.Levels).
    private readonly ImmutableArray<TextureMip> _levels;
    // Viewer levels between the full image and the finest kept level: log2(viewer width / finest kept width).
    private readonly double _skipped;

    /// <summary>The width the viewer would report for the image, in pixels.</summary>
    internal double ViewerWidth { get; }
    /// <summary>The viewer's <c>proj_lod</c>: <c>log2</c> of <see cref="ViewerWidth"/>.</summary>
    internal double MipCount { get; }
    internal bool IsGrey { get; }

    private ProjectorTexture(ImmutableArray<TextureMip> levels, double viewerWidth, bool isGrey = false) {
        _levels = levels;
        ViewerWidth = viewerWidth;
        MipCount = Math.Log2(viewerWidth);
        _skipped = Math.Log2(viewerWidth / levels[^1].Width);
        IsGrey = isGrey;
    }

    internal static ProjectorTexture From(Texture texture) {
        ArgumentNullException.ThrowIfNull(texture);
        var top = texture.Levels[^1];
        bool capped = Math.Max(top.Width, top.Height) >= TextureMipBuilder.MaximumAxis;
        double width = capped ? top.Width * ((double)AssumedLargestAxis / TextureMipBuilder.MaximumAxis) : top.Width;
        return new ProjectorTexture(texture.Levels, width);
    }

    /// <summary>
    /// The filtered texel at viewer texture coordinates (<paramref name="u"/> from the left edge, <paramref name="t"/> from the bottom edge,
    /// as GL addresses a viewer image, whose decoded rows run bottom up) and viewer level of detail <paramref name="lod"/> (0 the full image):
    /// the stored sRGB-encoded colour, 0..1 per channel, and the alpha, 0..1.
    /// </summary>
    internal (Vec3 Srgb, double Alpha) Sample(double u, double t, double lod) {
        double depth = Math.Clamp(lod - _skipped, 0, _levels.Length - 1);
        if (double.IsNaN(depth)) depth = 0;
        int k = (int)Math.Floor(depth);
        double blend = depth - k;
        var (rgb, alpha) = Bilinear(_levels[_levels.Length - 1 - k], u, t);
        if (blend > 0 && k + 1 < _levels.Length) {
            var (coarse, coarseAlpha) = Bilinear(_levels[_levels.Length - 2 - k], u, t);
            rgb = Vec3.Lerp(rgb, coarse, blend);
            alpha += (coarseAlpha - alpha) * blend;
        }
        return (rgb, alpha);
    }

    private static (Vec3 Srgb, double Alpha) Bilinear(TextureMip level, double u, double t) {
        // Our rows run from the top of the image, the viewer's T from the bottom.
        double x = u * level.Width - 0.5, y = (1 - t) * level.Height - 0.5;
        double fx = x - Math.Floor(x), fy = y - Math.Floor(y);
        int x0 = Wrap(Math.Floor(x), level.Width), y0 = Wrap(Math.Floor(y), level.Height);
        int x1 = (x0 + 1) % level.Width, y1 = (y0 + 1) % level.Height;
        var pixels = level.Pixels;
        double r = 0, g = 0, b = 0, a = 0;
        void Add(int px, int py, double weight) {
            if (weight == 0) return;
            int offset = (py * level.Width + px) * 4;
            r += pixels[offset] * weight; g += pixels[offset + 1] * weight; b += pixels[offset + 2] * weight; a += pixels[offset + 3] * weight;
        }
        Add(x0, y0, (1 - fx) * (1 - fy));
        Add(x1, y0, fx * (1 - fy));
        Add(x0, y1, (1 - fx) * fy);
        Add(x1, y1, fx * fy);
        return (new Vec3(r / 255, g / 255, b / 255), a / 255);
    }

    private static int Wrap(double index, int size) {
        double wrapped = index - Math.Floor(index / size) * size;
        return Math.Clamp((int)wrapped, 0, size - 1);
    }
}

/// <summary>
/// The frustum of a projector light (ExtraParams 0x20 with a 0x40 whose texture is not null) and its share of the light, as the viewer's
/// deferred renderer computes them (Firestorm 26.5.0 <c>pipeline.cpp</c> <c>LLPipeline::setupSpotLight</c>, the legacy branch of
/// <c>class3/deferred/spotLightF.glsl</c> and its helpers in <c>class1/deferred/deferredUtil.glsl</c>; read, not copied; ADR 0047).
/// <list type="bullet">
/// <item><b>Frustum.</b> The axis <see cref="Forward"/> is the prim's local -Z turned by its render rotation; <see cref="Right"/> and
/// <see cref="Up"/> are its local +X and +Y. The near plane is the prim's -Z face; the perspective origin sits behind it at
/// <c>near = (scale.y / 2) / tan(fov / 2)</c>; the vertical FOV is <c>fov</c> and the aspect <c>scale.x / scale.y</c>; the far plane is
/// <c>1.5 radius + near - scale.z</c> from the origin. The shader tests a point against the near side and the four side planes (in the
/// projective form below) and the light's sphere; the far plane only sets the blur's range.</item>
/// <item><b>Diffuse:</b> colour x texel x <c>n.l</c> toward the frustum origin x the point light's legacy attenuation (distance from the
/// prim's centre). The texel is converted to linear light, blurred from sharp at the focus distance to the coarsest level at the far
/// plane, and faded toward the frustum border as it blurs. P2 multiplies this term, and only this one, by the projector's shadow.</item>
/// <item><b>Ambiance</b> (legacy path): <c>ambiance x (2 + 0.5 n.l + 0.5 (n.l)^2)</c> x attenuation, at most <c>1 - n.l x attenuation</c>,
/// x colour x the coarsest texel faded radially from the frustum centre, weighted by <c>max(n . -l, 0)</c>: it reaches surfaces facing
/// away from the origin.</item>
/// </list>
/// Immutable; safe to share across threads.
/// </summary>
internal sealed record Projector {
    /// <summary>The shader's lower bound on <c>n.l</c> (<c>calcHalfVectors</c>).</summary>
    internal const double MinFacing = 0.000001;

    internal Guid TextureId { get; init; }
    internal double Fov { get; init; }
    internal double Focus { get; init; }
    internal double Ambiance { get; init; }
    internal Vec3 Origin { get; init; }
    internal Vec3 Right { get; init; }
    internal Vec3 Up { get; init; }
    internal Vec3 Forward { get; init; }
    internal double Near { get; init; }
    internal double Far { get; init; }
    internal double Aspect { get; init; }
    /// <summary>Far minus near: the distance over which the blur grows (<c>proj_range</c>).</summary>
    internal double Range => Far - Near;
    /// <summary>The image, or null before it is bound: the viewer's grey stands in, as it does for a texture still loading.</summary>
    internal ProjectorTexture Texture { get; init; }
    /// <summary>The prim's centre (the light's position) and the light's reach, 1.5 x its radius.</summary>
    internal Vec3 Centre { get; init; }
    internal double Size { get; init; }
    /// <summary>The prim that carries the projector: its own triangles never cast into its shadow map (the viewer's SL-11353).</summary>
    internal Guid Owner { get; init; }
    /// <summary>The projector's shadow map, or null before it is built (or for a test without one): then nothing shades it (ADR 0047, P2).</summary>
    internal ProjectorShadowMap Shadow { get; init; }
    /// <summary>The perspective's horizontal and vertical scale, <c>1 / (aspect tan(fov/2))</c> and <c>1 / tan(fov/2)</c>.</summary>
    internal double XScale => _xScale;
    internal double YScale => _yScale;

    private double _xScale, _yScale, _depthA, _depthB;

    private Projector() { }

    /// <summary>
    /// The projector of a prim at <paramref name="centre"/> whose render rotation turns its local X, Y and -Z axes into
    /// <paramref name="right"/>, <paramref name="up"/> and <paramref name="forward"/> (unit vectors), with prim scale
    /// <paramref name="scale"/>, light-image parameters <paramref name="image"/> and drawn light radius <paramref name="size"/>
    /// (1.5 x the parameter). Null when the frustum is not a number anywhere the viewer would compute one (a FOV of 0 puts the origin at
    /// infinity; a non-finite input; far equal to near), which in the viewer lights nothing.
    /// </summary>
    internal static Projector Create(Vec3 centre, Vec3 right, Vec3 up, Vec3 forward, Vec3 scale, LightImageParams image, double size, Guid owner = default) {
        double fov = image.Fov, tanHalf = Math.Tan(fov * 0.5);
        double near = scale.Y * 0.5 / tanHalf;
        var nearPoint = centre + forward * (scale.Z * 0.5);
        var origin = nearPoint - forward * near;
        double far = size + near - scale.Z;
        double aspect = scale.X / scale.Y;
        double xScale = 1 / (aspect * tanHalf), yScale = 1 / tanHalf;
        double depthA = -(far + near) / (far - near), depthB = -2 * far * near / (far - near);
        if (!(double.IsFinite(near) && double.IsFinite(far) && double.IsFinite(aspect) && double.IsFinite(xScale) && double.IsFinite(yScale)
            && double.IsFinite(depthA) && double.IsFinite(depthB) && origin.IsFinite && right.IsFinite && up.IsFinite && forward.IsFinite
            && double.IsFinite(image.Focus) && double.IsFinite(image.Ambiance)) || far == near)
            return null;
        return new Projector {
            TextureId = image.Texture, Fov = fov, Focus = image.Focus, Ambiance = image.Ambiance, Centre = centre, Size = size, Owner = owner,
            Origin = origin, Right = right, Up = up, Forward = forward, Near = near, Far = far, Aspect = aspect,
            _xScale = xScale, _yScale = yScale, _depthA = depthA, _depthB = depthB,
        };
    }

    internal Projector WithTexture(ProjectorTexture texture) => this with { Texture = texture };
    internal Projector WithShadow(ProjectorShadowMap shadow) => this with { Shadow = shadow };

    /// <summary>
    /// The projective texture coordinate of a point (<c>proj_tc</c>: the viewer's projector matrix, which maps the frustum to 0..1 on each
    /// axis), or false when the shader rejects the point: in front of the near plane (or behind the origin), or outside the side planes.
    /// </summary>
    internal bool TryProject(Vec3 point, out double u, out double t) {
        var q = point - Origin;
        double xe = q.Dot(Right), ye = q.Dot(Up), w = q.Dot(Forward);
        // GL perspective (looking down light-space -Z, so w = -z), then the bias to 0..1: clip z' = 0.5 (A z + B) + 0.5 w with z = -w.
        double clipZ = 0.5 * (_depthA * -w + _depthB) + 0.5 * w;
        u = 0.5 * _xScale * xe / w + 0.5;
        t = 0.5 * _yScale * ye / w + 0.5;
        if (clipZ < 0) return false; // clipProjectedLightVars
        double depth = clipZ / w;
        return depth > 0 && u < 1 && t < 1 && u > 0 && t > 0;
    }

    /// <summary>
    /// The light's factor, per channel, at a surface point with unit <paramref name="normal"/>, before the light's colour: the diffuse and
    /// ambiance terms of the legacy branch, never negative (the shader's final <c>max(colour, 0)</c>). <paramref name="centre"/> is the
    /// prim's position and <paramref name="attenuation"/> the legacy distance attenuation there (positive: the caller has already applied
    /// the sphere test). Zero outside the frustum.
    /// </summary>
    internal Vec3 Factor(Vec3 point, Vec3 normal, Vec3 centre, double attenuation) {
        if (!TryProject(point, out double u, out double t)) return default;
        var texture = Texture ?? ProjectorTexture.Grey;
        var toOrigin = Origin - point;
        double length = toOrigin.Length;
        if (!(length > 0)) return default;
        var l = toOrigin * (1 / length);
        double nl = Math.Clamp(normal.Dot(l), MinFacing, 1);
        double lit = nl * attenuation;

        // Diffuse: blur from the focus distance along the axis, measured from the prim's centre (l_dist), to the far plane.
        double blur = Blur((point - centre).Dot(Forward));
        double lod = blur * texture.MipCount;
        var (srgb, alpha) = texture.Sample(u, t, lod);
        double fade = EdgeFade(u, t, blur);
        // The fade scales colour and alpha alike, and the colour is then multiplied by the alpha: the fade counts twice.
        // P2: the shadow takes away the diffuse term only (spotLightF.glsl: dlit * lit * diffuse * shadow); the ambiance is never shadowed.
        double visibility = Shadow?.Visibility(point, normal) ?? 1;
        var diffuse = Linear(srgb) * (alpha * fade * fade * lit * visibility);

        // Ambiance: the coarsest level, faded radially from the frustum centre (again twice), on surfaces facing away from the origin.
        double weight = Math.Max(-normal.Dot(l), 0);
        if (weight > 0 && Ambiance != 0) {
            var (ambientSrgb, ambientAlpha) = texture.Sample(u, t, texture.MipCount);
            double radial = RadialFade(u, t);
            diffuse += Linear(ambientSrgb) * (ambientAlpha * radial * radial * AmbianceAmount(Ambiance, nl, attenuation) * weight);
        }
        return new Vec3(Math.Max(diffuse.X, 0), Math.Max(diffuse.Y, 0), Math.Max(diffuse.Z, 0));
    }

    /// <summary>
    /// The blur, 0 sharp to 1 the coarsest level: <c>clamp((l_dist - focus) / range, 0, 1)</c>, where <paramref name="along"/> (<c>l_dist</c>)
    /// is the point's distance along the axis from the prim's centre (<c>getProjectedLightDiffuseColor</c>). The level of detail is this times
    /// the texture's <see cref="ProjectorTexture.MipCount"/>. A quotient that is not a number (a zero range) counts as the coarsest.
    /// </summary>
    internal double Blur(double along) {
        double blur = Math.Clamp((along - Focus) / Range, 0, 1);
        return double.IsNaN(blur) ? 1 : blur;
    }

    /// <summary>
    /// The diffuse texel's fade toward the frustum border (<c>getTexture2DLodDiffuse</c>): <c>clamp(d / (0.25 det), 0, 1)</c>, where <c>d</c>
    /// is the distance in texture coordinates to the nearest border and <c>det = min(lod / (mips / 2), 1)</c>, which is <c>min(2 blur, 1)</c>
    /// whatever the mip count (for a one-pixel image, where the viewer divides 0 by 0, the map uses that form too). Sharp texels do not fade.
    /// </summary>
    internal static double EdgeFade(double u, double t, double blur) {
        double edge = 0.25 * Math.Min(2 * blur, 1);
        if (!(edge > 0)) return 1;
        double border = Math.Min(0.5 - Math.Abs(u - 0.5), 0.5 - Math.Abs(t - 0.5));
        return Math.Clamp(border / edge, 0, 1);
    }

    /// <summary>The ambiance texel's radial fade from the frustum centre (<c>getTexture2DLodAmbient</c>): <c>clamp((0.25 - r^2) / 0.25, 0, 1)</c>.</summary>
    internal static double RadialFade(double u, double t) {
        double du = u - 0.5, dt = t - 0.5;
        return Math.Clamp((0.25 - (du * du + dt * dt)) / 0.25, 0, 1);
    }

    /// <summary>
    /// The ambiance's strength before the colours (<c>getProjectedLightAmbiance</c>, with the legacy caller's <c>(n.l / 2 + 1/2) ambiance</c>
    /// added first, which its <c>n.l &gt; 0</c> guard always allows because <paramref name="nl"/> is clamped to at least 1e-6): the sum times the
    /// attenuation, at most <c>1 - n.l x attenuation</c>.
    /// </summary>
    internal static double AmbianceAmount(double ambiance, double nl, double attenuation) {
        double amount = (nl * 0.5 + 0.5) * ambiance;
        amount += ambiance;
        amount += (nl * nl * 0.5 + 0.5) * ambiance;
        amount *= attenuation;
        return Math.Min(amount, 1 - nl * attenuation);
    }

    private static Vec3 Linear(Vec3 srgb) => new(WaterFog.SrgbToLinear(srgb.X), WaterFog.SrgbToLinear(srgb.Y), WaterFog.SrgbToLinear(srgb.Z));

    /// <summary>A total order on every input that changes the light, for the canonical summation order.</summary>
    internal static int Compare(Projector a, Projector b) {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;
        int c = a.TextureId.CompareTo(b.TextureId);
        if (c == 0) c = a.Fov.CompareTo(b.Fov);
        if (c == 0) c = a.Focus.CompareTo(b.Focus);
        if (c == 0) c = a.Ambiance.CompareTo(b.Ambiance);
        if (c == 0) c = Compare(a.Origin, b.Origin);
        if (c == 0) c = Compare(a.Forward, b.Forward);
        if (c == 0) c = Compare(a.Right, b.Right);
        if (c == 0) c = Compare(a.Up, b.Up);
        if (c == 0) c = a.Near.CompareTo(b.Near);
        if (c == 0) c = a.Far.CompareTo(b.Far);
        if (c == 0) c = a.Aspect.CompareTo(b.Aspect);
        if (c == 0) c = a.Owner.CompareTo(b.Owner);
        return c;
    }

    private static int Compare(Vec3 a, Vec3 b) {
        int c = a.X.CompareTo(b.X);
        if (c == 0) c = a.Y.CompareTo(b.Y);
        if (c == 0) c = a.Z.CompareTo(b.Z);
        return c;
    }
}
