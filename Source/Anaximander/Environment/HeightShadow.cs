using System;
using System.Threading;

namespace Anaximander.Eep;

/// <summary>
/// E4: shadows cast in the light's direction over a height field, as a pure, deterministic function of the field and the frame's light
/// direction (ADR 0035). The field is the tile's top surface: for every pixel centre the height in metres of the highest visibly opaque
/// thing there (terrain or an opaque prim fragment, clamped up to the water surface by the caller), laid out like the tile image: row 0 is
/// the northern edge, column 0 the western edge, one pixel is <c>256 / width</c> metres east and <c>256 / height</c> metres south.
/// <para>
/// <b>Definition.</b> Let <c>L</c> be the unit vector toward the light body (the sun if up, else the moon if up), <c>d</c> its horizontal unit
/// direction (east, north) and <c>s = tan(elevation)</c>. A pixel <c>q</c> at horizontal distance <c>t</c> from a pixel <c>p</c> along
/// <c>d</c> casts onto <c>p</c> the height <c>h(q) - t * s</c>, because the ray from <c>p</c> to the light has risen <c>t * s</c> by then.
/// The <i>shadow plane</i> at <c>p</c> is the largest such value over the pixels <c>q</c> met by walking from <c>p</c> toward the light
/// for at most <see cref="DefaultMaxReachMetres"/> metres, and <c>p</c> itself is excluded. A receiver at height <c>z</c> on <c>p</c> is
/// shadowed exactly when the plane is above <c>z</c>: <see cref="Occlusion(double, double)"/> maps the difference to 0..1 with a smoothstep of
/// <see cref="EdgeSoftnessMetres"/>, so a shadow tip and a terrain terminator fade deterministically instead of aliasing.
/// A browser shader may implement the same definition by marching a bounded number of steps per pixel; this class is the reference.
/// </para>
/// <para>
/// <b>Sub-pixel correction.</b> A digital ray passes up to half a pixel beside a pixel's centre, which would stripe a sloping terminator, so
/// each pixel's plane is interpolated once, by that offset, toward the neighbouring ray's plane at the same distance from the light (never
/// along a ray, so nothing is smeared; a pixel or neighbour with no caster is left alone, so a shadow's edge is not moved).
/// </para>
/// <para>
/// <b>Cost.</b> The walk is a digital line (every pixel belongs to exactly one ray, rays being indexed by their intercept) and the plane
/// obeys the recurrence <c>C(p) = max(h(p), C(p_up) - step * s)</c>, so one running maximum per ray replaces a march per pixel: time
/// O(width * height), extra memory O(width + height), independent of the sun's elevation and of the number of structures, for any pixel
/// scale (the largest configurable is 4096). No pixel is visited twice, nothing is allocated per pixel and no random number or clock is used.
/// </para>
/// <para>
/// <b>Edges.</b> No light, a body at or below the horizon, a vertical light (no horizontal direction) or a non-finite direction give no
/// shadows at all (<see cref="IsNone"/>); a light grazing the horizon is clamped to <see cref="MinTangent"/>, so shadows are long
/// but finite (bounded by the reach and the tile). Non-finite heights cast and receive nothing. Heights are limited to +-1e6 m.
/// Nothing outside the tile is known, so a shadow never comes from beyond its edge (a neighbour region's structures are not modelled).
/// The reach is applied to the running maximum's age, so once the dominant source of a ray is out of reach it is dropped even if a lower,
/// nearer one is not: a shadow is never longer than the definition, and can only be shorter on rays longer than the reach (the diagonals of a
/// full-width tile, at the default reach of one region width).
/// </para>
/// Immutable after <see cref="Cast"/>; any number of threads may query it.
/// </summary>
internal sealed class HeightShadow : ISunShadow {
    /// <summary>The longest shadow, in metres along the light's horizontal direction: a region's width (nothing beyond the tile is known).
    /// A constant, not configuration (ADR 0035).</summary>
    internal const double DefaultMaxReachMetres = 256;
    /// <summary>Metres over which the shadow plane going above a receiver fades from lit to shadowed.</summary>
    internal const double EdgeSoftnessMetres = 0.3;
    /// <summary>The smallest <c>tan(elevation)</c> used: a light closer to the horizon behaves as one 0.06 degrees up.</summary>
    internal const double MinTangent = 1e-3;
    /// <summary>The plane height meaning "nothing casts here".</summary>
    internal const float NoCaster = -1e9f;
    private const double MinHorizontal = 1e-6;
    private const float MaxHeight = 1e6f;

    /// <summary>The result for a light that casts no shadow: every receiver is lit.</summary>
    internal static readonly HeightShadow None = new(0, 0, null);

    private readonly float[] _plane;

    internal int Width { get; }
    internal int Height { get; }
    /// <summary>No pixel is ever shadowed.</summary>
    internal bool IsNone => _plane == null;

    private HeightShadow(int width, int height, float[] plane) { Width = width; Height = height; _plane = plane; }

    /// <summary>
    /// The unit horizontal direction toward the light (east, north) and <c>tan(elevation)</c>, or false when the light casts no shadow.
    /// </summary>
    internal static bool TryGetLightGeometry(Vec3 toLight, out double east, out double north, out double tangent) {
        east = north = tangent = 0;
        if (!toLight.IsFinite || toLight.Z <= 0) return false;
        double horizontal = Math.Sqrt(toLight.X * toLight.X + toLight.Y * toLight.Y);
        if (!double.IsFinite(horizontal) || !(horizontal >= MinHorizontal)) return false;
        east = toLight.X / horizontal; north = toLight.Y / horizontal;
        tangent = Math.Max(toLight.Z / horizontal, MinTangent);
        return double.IsFinite(tangent);
    }

    /// <summary>
    /// The shadow plane of a height field. <paramref name="heights"/> is <c>width * height</c> values (see the class remarks);
    /// with <paramref name="consume"/> the array is overwritten and becomes the result's storage (the renderer's choice, to hold one
    /// array at 4096 x 4096), otherwise it is copied and left unchanged. The sweep checks <paramref name="cancellationToken"/> once per step
    /// (a column or row of the tile) and throws <see cref="OperationCanceledException"/>; nothing is returned then, and a consumed array is
    /// left half-written, so the caller must drop it.
    /// </summary>
    internal static HeightShadow Cast(float[] heights, int width, int height, Vec3 toLight, double maxReachMetres = DefaultMaxReachMetres,
            bool consume = false, double regionMetres = 256, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(heights);
        if (width < 1 || height < 1 || heights.LongLength != (long)width * height) throw new ArgumentException("The field must hold width * height values.", nameof(heights));
        if (!(regionMetres > 0) || !double.IsFinite(regionMetres)) throw new ArgumentOutOfRangeException(nameof(regionMetres));
        if (!TryGetLightGeometry(toLight, out double east, out double north, out double tangent) || !(maxReachMetres > 0)) return None;
        var plane = consume ? heights : (float[])heights.Clone();
        Sweep(plane, plane, null, width, height, regionMetres / width, regionMetres / height, east, north, tangent, Math.Min(maxReachMetres, 1e9), cancellationToken);
        return new HeightShadow(width, height, plane);
    }

    /// <summary>
    /// The renderer's way to hold several directions in one array (ADR 0035): sweeps <paramref name="heights"/>, which is left unchanged,
    /// for one light direction and writes the shadow plane of exactly the pixels <paramref name="owns"/> accepts into
    /// <paramref name="planes"/>, leaving every other pixel as it was. Directions are swept one after the other into the same array, so
    /// the memory is the height field plus this one plane however many directions there are, and each pixel holds the plane of the
    /// direction that owns it (pixels are owned by the frame they show, and a frame has one light). Returns false, and writes nothing,
    /// when the light casts no shadow. The planes are those <see cref="Cast"/> gives for the same field and light.
    /// <paramref name="planes"/> becomes a result through <see cref="Wrap"/> once every direction has been swept.
    /// </summary>
    internal static bool CastInto(float[] heights, float[] planes, int width, int height, Vec3 toLight, Func<int, int, bool> owns,
            double maxReachMetres = DefaultMaxReachMetres, double regionMetres = 256, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(heights);
        ArgumentNullException.ThrowIfNull(planes);
        ArgumentNullException.ThrowIfNull(owns);
        if (width < 1 || height < 1 || heights.LongLength != (long)width * height || planes.LongLength != heights.LongLength || ReferenceEquals(heights, planes))
            throw new ArgumentException("The field and the planes must be separate arrays of width * height values.", nameof(planes));
        if (!(regionMetres > 0) || !double.IsFinite(regionMetres)) throw new ArgumentOutOfRangeException(nameof(regionMetres));
        if (!TryGetLightGeometry(toLight, out double east, out double north, out double tangent) || !(maxReachMetres > 0)) return false;
        Sweep(heights, planes, owns, width, height, regionMetres / width, regionMetres / height, east, north, tangent, Math.Min(maxReachMetres, 1e9), cancellationToken);
        return true;
    }

    /// <summary>A new plane array for <see cref="CastInto"/>: every pixel casts nothing until a sweep writes it.</summary>
    internal static float[] NewPlanes(int width, int height) {
        var planes = new float[checked(width * height)];
        Array.Fill(planes, NoCaster);
        return planes;
    }

    /// <summary>The queryable result over planes filled by <see cref="CastInto"/>; the array belongs to it from now on and must not change.</summary>
    internal static HeightShadow Wrap(float[] planes, int width, int height) {
        ArgumentNullException.ThrowIfNull(planes);
        if (width < 1 || height < 1 || planes.LongLength != (long)width * height) throw new ArgumentException("The planes must hold width * height values.", nameof(planes));
        return new HeightShadow(width, height, planes);
    }

    /// <summary>
    /// The shadowing of a receiver standing on the field's own surface (a pixel's own height), per pixel, 0 (lit) to 1 (shadowed): the
    /// "mask" of the field, for tests and for any caller that has no separate receiver heights. Does not change <paramref name="heights"/>.
    /// </summary>
    internal static float[] Mask(float[] heights, int width, int height, Vec3 toLight, double maxReachMetres = DefaultMaxReachMetres, double regionMetres = 256) {
        var shadow = Cast(heights, width, height, toLight, maxReachMetres, consume: false, regionMetres);
        var mask = new float[heights.Length];
        if (shadow.IsNone) return mask;
        for (int i = 0; i < mask.Length; ++i) mask[i] = (float)Occlusion(shadow._plane[i], heights[i]);
        return mask;
    }

    /// <summary>Shadowing (0 lit, 1 fully shadowed) of a receiver at height <paramref name="receiver"/> on pixel (x, y) (row 0 is north).
    /// Outside the tile, or for a non-finite height, 0.</summary>
    public double Occlusion(int x, int y, double receiver) {
        if (_plane == null || (uint)x >= (uint)Width || (uint)y >= (uint)Height || !double.IsFinite(receiver)) return 0;
        return Occlusion(_plane[y * Width + x], receiver);
    }

    /// <summary>The shadow plane's height at a pixel (<see cref="NoCaster"/> or less when nothing shades it).</summary>
    internal float PlaneAt(int x, int y) => _plane == null || (uint)x >= (uint)Width || (uint)y >= (uint)Height ? NoCaster : _plane[y * Width + x];

    /// <summary>0 when the plane is at or below the receiver, 1 when it is at least <see cref="EdgeSoftnessMetres"/> above, a smoothstep between.</summary>
    internal static double Occlusion(double plane, double receiver) {
        double t = (plane - receiver) / EdgeSoftnessMetres;
        if (!(t > 0)) return 0;
        if (t >= 1) return 1;
        return t * t * (3 - 2 * t);
    }

    private static float Sanitize(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, -MaxHeight, MaxHeight) : NoCaster;

    // Walks every ray from the light's side of the tile to the far side. The step axis is the one the light's horizontal direction is
    // longer along, so one step moves one pixel along it and `slope` (|slope| <= 1) pixels along the other. A pixel's ray is its
    // intercept `bin = line + round(slope * n)`, n being its distance in steps from the light's edge: that is a bijection of the pixels of
    // one step onto the bins, so every pixel is on exactly one ray and each ray holds one pixel per step. The recurrence per ray is
    // C = max(h, C_previous - drop); the plane written for the pixel is C_previous - drop, the pixel's own height excluded.
    //
    // Sub-pixel correction. The digital ray of a pixel passes `e = slope * n - round(slope * n)` pixels (|e| <= 0.5) beside the pixel's
    // centre, which on a sloping surface shows as stripes along the shadow's terminator. The plane of the ray that would pass through the
    // centre lies between this pixel's and its neighbour's on the side the ray is off to, so the plane is interpolated toward that neighbour
    // by |e|, once and not along the ray (the running maxima themselves are never blended, so no shadow is smeared along its length). A
    // pixel or neighbour with no caster is left alone: a shadow's own edge is not softened or moved by it.
    // `field` is read and `output` written; they may be the same array (each pixel is read before its step's planes are written back).
    // With `owns`, only the pixels it accepts (image column, row) are written. The token is checked once per step.
    private static void Sweep(float[] field, float[] output, Func<int, int, bool> owns, int width, int height, double pitchX, double pitchY,
            double east, double north, double tangent, double reach, CancellationToken cancellationToken) {
        // Pixel-space direction toward the light: east is +column, north is -row.
        double px = east / pitchX, py = -north / pitchY;
        bool alongColumns = Math.Abs(px) >= Math.Abs(py);
        int steps = alongColumns ? width : height, lines = alongColumns ? height : width;
        int stepStride = alongColumns ? 1 : width, lineStride = alongColumns ? width : 1;
        double major = alongColumns ? px : py, minor = alongColumns ? py : px;
        int toward = major > 0 ? 1 : -1;
        double slope = minor / Math.Abs(major);
        double pitchMajor = alongColumns ? pitchX : pitchY, pitchMinor = alongColumns ? pitchY : pitchX;
        double stepLength = Math.Sqrt(pitchMajor * pitchMajor + slope * pitchMinor * slope * pitchMinor);
        double drop = stepLength * tangent;
        long maxSteps = (long)Math.Min(reach / stepLength, int.MaxValue);
        bool capped = maxSteps < steps;

        // Intercepts reach from -round(slope * (steps - 1)) below the lines to above them; offset keeps them non-negative.
        int shift = (int)Math.Floor(Math.Abs(slope) * (steps - 1) + 0.5) + 1;
        var carry = new double[lines + 2 * shift + 1];
        var origin = capped ? new int[carry.Length] : null;
        var planes = new double[lines];
        Array.Fill(carry, (double)NoCaster);
        const double Valid = NoCaster / 2.0;

        for (int n = 0; n < steps; ++n) {
            cancellationToken.ThrowIfCancellationRequested();
            int s = toward > 0 ? steps - 1 - n : n;
            int rounded = (int)Math.Floor(slope * n + 0.5);
            int bin0 = rounded + shift;
            int start = s * stepStride;
            for (int line = 0; line < lines; ++line) {
                int bin = line + bin0;
                double h = Sanitize(field[start + line * lineStride]);
                double plane = carry[bin] - drop;
                if (capped && n - origin[bin] > maxSteps) plane = NoCaster;
                if (plane < NoCaster) plane = NoCaster;
                planes[line] = plane;
                if (h >= plane) { carry[bin] = h; if (capped) origin[bin] = n; }
                else carry[bin] = plane;
            }
            double offCentre = slope * n - rounded;     // The digital ray's distance from the pixel centre, in lines.
            int neighbour = offCentre > 0 ? 1 : -1;
            double weight = Math.Abs(offCentre);
            for (int line = 0; line < lines; ++line) {
                double plane = planes[line];
                int other = line + neighbour;
                if (weight > 0 && plane > Valid && (uint)other < (uint)lines && planes[other] > Valid)
                    plane += weight * (planes[other] - plane);
                if (owns == null || (alongColumns ? owns(s, line) : owns(line, s))) output[start + line * lineStride] = (float)plane;
            }
        }
    }
}
