using System;

namespace Anaximander.Eep;

/// <summary>
/// The 3D page's view-dependent water (ADR 0068), as a C# reference: the arithmetic the page's custom shader runs on every water fragment
/// (<c>eng/map-demo/view3d-water.js</c>, its JavaScript mirror checked against golden vectors made here). It is E1 (<see cref="WaterFog"/>) along the
/// view path and E7 (<see cref="WaterSurface"/>) for the actual view instead of a camera straight down, from the shipped, derived values only
/// (<see cref="WaterLook"/>, <see cref="AerialLook"/>, the grid default's sky table).
/// <para>
/// <b>What it computes.</b> For a view <c>v</c> (unit, eye to surface, grid axes) at distance <c>dist</c>, the water's depth <c>d</c> under the surface
/// point, the surface's sun lit share and the three wave normals there:
/// <list type="number">
/// <item>The view path in the water, <c>l = max(d, 0.1) / max(-v.z, 0.02)</c> (a flat bed; no refraction), capped at <see cref="MaxPath"/>; E1's
/// transmittance <c>T = 0.98^(l kd)</c> and in-scatter <c>L</c> with <c>ks = 1 / max(light.x, 0.3)</c> from the look's light.</item>
/// <item>The viewer's fresnel factors from the reflectance table at the cosines <c>v.w1</c>, <c>v.(w2 + w3) / 2</c>, <c>v.w3</c> and <c>v.wavef</c>
/// (<c>k = min(1, df2.x)</c>).</item>
/// <item>The sky reflected about the leaned normal, from the grid default's sky table (bilinear, as the page samples it), its display step undone
/// through the void look's tone table.</item>
/// <item>The glitter: the viewer's <c>pbrPunctual</c> for metallic 1 on <c>normalize(normalize(wavef) + up max(dist, 32) / 32 (1 - vdu))</c>,
/// <c>vdu = clamp(-2 v.z, 0, 1)</c>, clamped to 0..10, times the light colour and the lit share. The three.js page's <see cref="ShadeOverScene"/>
/// reads it on <c>normalize(wavef)</c> instead, with the GGX alpha widened by the slope variance the pixel's mip level averages away
/// (<see cref="GlintAlpha"/>).</item>
/// <item>Linear: <c>(1 - k)(T bed + L fog) + k rad df2.y + glint</c>, clamped, then the look's display step (tone table).</item>
/// </list>
/// </para>
/// <para>
/// <b>Blending.</b> The page cannot read the picture behind the water; it draws the water translucent over the bed (and anything under the surface)
/// that the terrain and structures drew, and CesiumJS blends in display (sRGB-encoded) values. So the shader returns an alpha <c>A</c> and a colour
/// <c>C</c> with <c>A C + (1 - A) b</c> exact at the bed colour <c>b0</c> under the surface point (the property texture's <c>bed</c>, the terrain's own
/// picture there) and of the right slope around it: <c>1 - A</c> is the mean over the channels of the displayed result's derivative by the bed's
/// displayed value at <c>b0</c> (central difference, <see cref="SlopeStep"/>). Anything else seen through the water (the bed farther along the view,
/// a pier) is blended with that slope.
/// </para>
/// </summary>
internal static class WaterView {
    /// <summary>The thickness floor of E1 and the view's vertical floor (a grazing view still has a finite path).</summary>
    internal const double MinThickness = WaterFog.MinThickness, MinDown = 0.02;
    /// <summary>The longest view path in the water, metres.</summary>
    internal const double MaxPath = 4096;
    /// <summary>The depth a property texture code can hold in a tile that states no range: <c>d = 64 (code / 255)^2</c> metres (finer near the surface). A tile
    /// with a deeper bed states its own range (<see cref="DepthRangeFor"/>, <c>depthRange</c> in the file; ADR 0076 amended 2026-12-21).</summary>
    internal const double DepthRange = 64;
    /// <summary>The largest range a tile states, metres: deeper beds hold its last code.</summary>
    internal const double MaxDepthRange = 4096;
    /// <summary>From this code (0..1) a tile that states no range says "64 m or deeper, unknown": it was written before ranges were stated, or is a parent
    /// with such a child. <see cref="UnknownDepth"/> stands for that depth: far under every bed, so the trace never meets it.</summary>
    internal const double UnknownCode = 254.5 / 255, UnknownDepth = 1e4;
    /// <summary>The half step of the blend's central difference, in displayed units.</summary>
    internal const double SlopeStep = 1d / 32;
    /// <summary>Below this alpha the colour is the target itself (nothing of the water to blend).</summary>
    internal const double MinAlpha = 1d / 1024;

    /// <summary>The depth the ocean's water has (ADR 0070): the longest path, so the bed shows nothing and the ocean is bottomless.</summary>
    internal const double OceanDepth = 4096;
    /// <summary>The share of the wave slope the open sea keeps: a ripple of 0 (256 m or more from a coast) keeps this, a ripple of 1 (at a coast) all.
    /// A design choice of this application, not a viewer constant.</summary>
    internal const double FarRipple = 0.35;

    /// <summary>A wave normal with its slope scaled by the ocean's ripple strength (0..1): <see cref="FarRipple"/> of it at 0, all of it at 1.</summary>
    internal static Vec3 Flatten(Vec3 w, double ripple) {
        double keep = FarRipple + (1 - FarRipple) * Math.Clamp(double.IsNaN(ripple) ? 0 : ripple, 0, 1);
        return Unit(new Vec3(w.X * keep, w.Y * keep, w.Z));
    }

    /// <summary>The ocean at one fragment: the same water over a bed of nothing, bottomless, with the waves flattened by <paramref name="ripple"/> (0..1).
    /// The ocean primitive is opaque and shows the returned displayed colour as it is.</summary>
    internal static Vec3 ShadeOcean(Inputs input, double ripple, AerialValues look, WaterValues water, AerialValues voidLook, byte[] sky) =>
        Shade(input with { Depth = OceanDepth, Bed = new Vec3(0, 0, 0), W1 = Flatten(input.W1, ripple), W2 = Flatten(input.W2, ripple), W3 = Flatten(input.W3, ripple) },
            look, water, voidLook, sky).Target;

    internal static double DepthOf(double code01, double range = DepthRange) => range * code01 * code01;
    internal static byte DepthCode(double depth, double range = DepthRange) =>
        (byte)Math.Round(255 * Math.Sqrt(Math.Clamp(double.IsFinite(depth) ? depth : 0, 0, range) / range), MidpointRounding.AwayFromZero);

    /// <summary>The bed's depth a tile's code gives the trace: with a stated <paramref name="range"/> the depth; without one (null) the depth to 64 m, and
    /// <see cref="UnknownDepth"/> where the code is saturated.</summary>
    internal static double BedDepth(double code01, double? range) =>
        range is double stated ? DepthOf(code01, stated) : code01 >= UnknownCode ? UnknownDepth : DepthOf(code01);

    /// <summary>The range of a tile whose deepest bed lies <paramref name="deepest"/> metres under its water: 64 where that holds it, else the depth rounded
    /// up to 1/64 m (so the deepest bed is the last code, and the value is exact in single precision), at most <see cref="MaxDepthRange"/>.</summary>
    internal static double DepthRangeFor(double deepest) =>
        double.IsFinite(deepest) && deepest > DepthRange ? Math.Min(Math.Ceiling(deepest * 64) / 64, MaxDepthRange) : DepthRange;

    /// <summary>The range of a region's tile, from its 256 x 256 height samples (the bilinear bed is never under the lowest). The drape's codes, the file's
    /// stated range and the region's reuse key all read this one value.</summary>
    internal static double DepthRangeOf(Func<double, double, double> terrainAt, double waterHeight) {
        double deepest = 0;
        for (int y = 0; y < 256; ++y)
            for (int x = 0; x < 256; ++x) {
                double h = terrainAt(x, y);
                deepest = Math.Max(deepest, waterHeight - (double.IsFinite(h) ? h : 0));
            }
        return DepthRangeFor(deepest);
    }

    /// <param name="View">Unit, from the eye to the surface point, grid axes (x east, y north, z up).</param>
    /// <param name="Distance">Metres from the eye.</param>
    /// <param name="Depth">Metres of water under the surface point.</param>
    /// <param name="Lit">The sun's unshadowed share at the surface (0..1).</param>
    /// <param name="Bed">The bed's displayed colour under the surface point (0..1 per channel).</param>
    internal readonly record struct Inputs(Vec3 View, double Distance, double Depth, double Lit, Vec3 Bed, Vec3 W1, Vec3 W2, Vec3 W3);

    private static double Smoothstep(double lo, double hi, double x) { double t = Math.Clamp((x - lo) / (hi - lo), 0, 1); return t * t * (3 - 2 * t); }

    /// <summary>
    /// One fragment of the three.js page's water pass (ADR 0076), which reads the colour and depth the opaque pass drew instead of a bed
    /// picture under the surface point.
    /// </summary>
    /// <param name="View">Unit, from the eye to the fragment, grid axes.</param>
    /// <param name="Distance">Metres from the eye.</param>
    /// <param name="Path">Metres of water along the view ray from the fragment to where it ends: what is drawn behind it, or the water's top plane for a
    /// climbing ray (<see cref="PathToTop"/>: it leaves into the air there, with no refraction and no total internal reflection). Not finite where
    /// nothing lies behind within the water (it leaves through an open face into the void, or the water runs on): the water is then infinitely deep
    /// (<see cref="MaxPath"/>) and shows its own deep colour.</param>
    /// <param name="Lit">The sun's unshadowed share at the surface (0..1); a pane has none.</param>
    /// <param name="Behind">The displayed colour the opaque pass drew at the sample of the followed ray (<see cref="RefractedRay"/>), or the sky along the
    /// ray where a climbing ray leaves through the top plane with nothing drawn beyond.</param>
    /// <param name="Pane">An open side face of the water volume (a side pane, ADR 0068's geometry): as if an invisible wall held the water back, a flat
    /// interface with no waves: the Fresnel reflection of the sky, a faint sun specular and the meniscus over the view path's fog (owner
    /// 2026-12-16).</param>
    /// <param name="Normal">A pane's unit face normal, turned to the eye; the view's reverse when zero.</param>
    /// <param name="Meniscus">The meniscus's share at a pane point (<see cref="MeniscusWeight"/>).</param>
    /// <param name="GlintVariance">The slope variance the surface's mip level of the normal map averages away (<see cref="GlintVariance(double, double, double, double)"/>,
    /// ADR 0076): it widens the glitter's lobe (<see cref="GlintAlpha"/>). 0 for none.</param>
    internal readonly record struct SceneInputs(Vec3 View, double Distance, double Path, double Lit, Vec3 Behind, Vec3 W1, Vec3 W2, Vec3 W3, bool Pane = false,
        Vec3 Normal = default, double Meniscus = 0, double GlintVariance = 0);

    /// <summary>The longest table <see cref="LostVariance"/> returns (a map of up to 2^(GlintLevels - 1) texels a side).</summary>
    internal const int GlintLevels = 14;
    /// <summary>The weights of the three wave layers in <c>wavef = (w1 + 0.4 w2 + 0.6 w3) / 2</c>.</summary>
    private static readonly double[] LayerWeights = { 1, 0.4, 0.6 };

    /// <summary>
    /// The slope variance a normal map's mip levels average away (ADR 0076 amended; the page's <c>lostVariance</c>): for a
    /// <paramref name="size"/> x <paramref name="size"/> map (<paramref name="rgb"/> bytes, row-major, three per texel, read as the shader reads them,
    /// <c>c / 255 x 2 - 1</c>), entry L is the mean over the texels of the squared distance of a texel's (x, y) from the mean (x, y) of its 2^L x 2^L block,
    /// the texel of level L that box-filtered mipmaps hold. Level 0 loses nothing. Empty where the size is not a power of two (no widening). The page
    /// measures it from the map it loads, so no value ships for it.
    /// </summary>
    internal static double[] LostVariance(ReadOnlySpan<byte> rgb, int size) {
        if (size < 1 || (size & (size - 1)) != 0 || rgb.Length < size * size * 3) return Array.Empty<double>();
        int levels = System.Numerics.BitOperations.Log2((uint)size);
        if (levels >= GlintLevels) return Array.Empty<double>();
        int n = size * size;
        var x = new double[n]; var y = new double[n];
        for (int i = 0; i < n; ++i) { x[i] = rgb[3 * i] / 255d * 2 - 1; y[i] = rgb[3 * i + 1] / 255d * 2 - 1; }
        var table = new double[levels + 1];
        for (int level = 0; level <= levels; ++level) {
            int b = 1 << level;
            double sum = 0;
            for (int by = 0; by < size; by += b)
                for (int bx = 0; bx < size; bx += b) {
                    double mx = 0, my = 0;
                    for (int j = by; j < by + b; ++j) for (int i = bx; i < bx + b; ++i) { mx += x[j * size + i]; my += y[j * size + i]; }
                    mx /= b * b; my /= b * b;
                    for (int j = by; j < by + b; ++j)
                        for (int i = bx; i < bx + b; ++i) { double dx = x[j * size + i] - mx, dy = y[j * size + i] - my; sum += dx * dx + dy * dy; }
                }
            table[level] = sum / n;
        }
        return table;
    }

    /// <summary>The mip level (log2 of texels per pixel, the longer of the two screen steps, as the GPU picks it) a wave layer of scales
    /// (<paramref name="sx"/>, <paramref name="sy"/>) is read at, for a map <paramref name="size"/> texels a side, at camera-region-local
    /// (<paramref name="x"/>, <paramref name="y"/>) with the warp's phases (<paramref name="phaseX"/>, <paramref name="phaseY"/>) and the position's screen
    /// derivatives <paramref name="gx"/>, <paramref name="gy"/> (metres per pixel); the warp's own derivatives included.</summary>
    internal static double LayerLod(double x, double y, double phaseX, double phaseY, double sx, double sy, (double X, double Y) gx, (double X, double Y) gy, int size) {
        double a = 1 - WaterSurface.WarpX * WaterSurface.WarpAmplitude * Math.Sin(phaseX + WaterSurface.WarpX * x);
        double b = WaterSurface.WarpY * WaterSurface.WarpAmplitude * Math.Cos(phaseY + WaterSurface.WarpY * y);
        double Step((double X, double Y) g) { double u = sx * (a * g.X + b * g.Y), v = sy * g.Y; return Math.Sqrt(u * u + v * v) * size; }
        return Math.Log2(Math.Max(Math.Max(Step(gx), Step(gy)), 1e-30));
    }

    /// <summary>The lost variance at a mip level (linear between the table's levels, as trilinear filtering blends them; 0 for an empty table).</summary>
    internal static double LostAt(double[] table, double lod) {
        if (table.Length == 0) return 0;
        if (table.Length == 1) return table[0];
        double x = Math.Clamp(double.IsNaN(lod) ? 0 : lod, 0, table.Length - 1);
        int k = Math.Min((int)Math.Floor(x), table.Length - 2);
        return table[k] + (table[k + 1] - table[k]) * (x - k);
    }

    /// <summary>The slope variance <c>wavef</c> loses from its three layers' (<paramref name="lost1"/> to <paramref name="lost3"/>, in layer order), their
    /// slope kept by <paramref name="keep"/> (the ocean's coast fade; 1 elsewhere): a quarter of theirs, weighted by the squared layer weights.</summary>
    internal static double GlintVariance(double lost1, double lost2, double lost3, double keep = 1) =>
        keep * keep * 0.25 * (LayerWeights[0] * LayerWeights[0] * lost1 + LayerWeights[1] * LayerWeights[1] * lost2 + LayerWeights[2] * LayerWeights[2] * lost3);

    /// <summary>The glitter's GGX alpha widened by a lost slope variance: <c>sqrt(alpha^2 + variance)</c>, the variance being Beckmann's
    /// <c>m^2</c> (the mean squared slope), which GGX's alpha matches near its peak.</summary>
    internal static double GlintAlpha(double alpha, double variance) =>
        Math.Sqrt(alpha * alpha + Math.Max(double.IsFinite(variance) ? variance : 0, 0));

    /// <summary>The refractive index of the water against air (owner 2026-12-16): Snell's law at the surface and at the panes. A page constant: no
    /// shipped value.</summary>
    internal const double Ior = 1.333;
    /// <summary>The march that finds the bent ray's first true hit in the opaque depth (<see cref="March"/>): its linear steps, the
    /// bisections that refine the first crossing, and the span of the linear steps as a multiple of the first guess.</summary>
    internal const int MarchSteps = 8, RefineSteps = 4;
    internal const double MarchReach = 3;
    /// <summary>A crossing is a true hit when the ray lies at most <c>max(MarchThickness, MarchThicknessShare depth)</c> metres behind the depth read
    /// there and that depth is no nearer than the ray's start (the ray only gains depth, so anything nearer stands in front of all of it); else it
    /// passes behind something standing in front of it.</summary>
    internal const double MarchThickness = 0.5, MarchThicknessShare = 0.03;
    /// <summary>A hit more than <c>max(PlaneTolerance, PlaneToleranceShare depth)</c> metres above the water's top plane is not what a descending ray in
    /// the water meets.</summary>
    internal const double PlaneTolerance = 0.05, PlaneToleranceShare = 1e-3;
    /// <summary>The share of the wave normal's slope the refraction bends at: the waves were tuned for the glints, and at their full
    /// slope the bed, posts and shadows seen through the water swim and break into jagged copies in the owner's views; half the slope keeps the
    /// bend's direction and its strength on flat water.</summary>
    internal const double RefractSlope = 0.5;
    /// <summary>The least view depth the bent ray gains per metre for the march to be taken; below it the unbent ray is followed.</summary>
    internal const double MinForward = 0.05;
    /// <summary>The pane's surface (owner 2026-12-16): its Fresnel reflectance's cap, the sun's specular share, and the meniscus (its strength, and its
    /// width: metres or pixels, whichever is more). Design choices, not viewer constants.</summary>
    internal const double PaneReflectCap = 1, PaneGlint = 0.25, MeniscusStrength = 0.6, MeniscusWidth = 0.03, MeniscusPixels = 1.5;

    /// <summary>The leaned unit normal of the waves: the normal the sky is reflected about and the view ray is bent at.</summary>
    internal static Vec3 SurfaceNormal(Vec3 w1, Vec3 w2, Vec3 w3, WaterValues water) {
        var wavef = WaterSurface.Combine(w1, w2, w3);
        return Unit(new Vec3(wavef.X * water.Lean.X, wavef.Y * water.Lean.Y, wavef.Z));
    }

    /// <summary>Snell's law from the air into the water (<see cref="Ior"/>) at an interface whose unit normal faces the incoming unit ray.</summary>
    internal static Vec3 Refract(Vec3 view, Vec3 normal) {
        double eta = 1 / Ior, c = -view.Dot(normal);
        double k = 1 - eta * eta * (1 - c * c);
        return view * eta + normal * (eta * c - Math.Sqrt(Math.Max(k, 0)));
    }

    /// <summary>The unpolarized Fresnel reflectance of the air-water interface at the cosine between the ray and the normal facing it.</summary>
    internal static double Fresnel(double cosine) {
        double ci = Math.Clamp(double.IsNaN(cosine) ? 0 : cosine, 0, 1), eta = 1 / Ior;
        double ct = Math.Sqrt(Math.Max(1 - eta * eta * (1 - ci * ci), 0));
        double rs = (ci - Ior * ct) / (ci + Ior * ct), rp = (Ior * ci - ct) / (Ior * ci + ct);
        return (rs * rs + rp * rp) / 2;
    }

    /// <summary>The meniscus's share at a pane point <paramref name="below"/> metres under the water's top where a pixel spans
    /// <paramref name="footprint"/> metres: <see cref="MeniscusStrength"/> at the top edge, none from the meniscus's width down.</summary>
    internal static double MeniscusWeight(double below, double footprint) =>
        MeniscusStrength * (1 - Smoothstep(0, Math.Max(MeniscusWidth, MeniscusPixels * footprint), below));

    /// <param name="Dir">The followed ray (unit, grid axes): bent, or the view itself.</param>
    /// <param name="Scene">Metres along it from the fragment to what the opaque pass drew; infinite for nothing within the water.</param>
    /// <param name="Sample">The camera ray (unit) whose pixel shows behind the water.</param>
    /// <param name="Refracted">False where the unbent ray is followed.</param>
    /// <param name="Reason">Why: <c>hit</c>, <c>nothing</c> or <c>top</c> (bent); <c>above</c>, <c>offscreen</c>, <c>lost</c>, <c>unknown</c> or <c>off</c> (unbent).</param>
    /// <param name="Share">With <see cref="Reason"/> <c>edge</c> (the edge fade): the bend's share, by which the bed's colour is mixed with the
    /// pixel of <see cref="Sample"/> (the unbent camera ray).</param>
    internal readonly record struct Followed(Vec3 Dir, double Scene, Vec3 Sample, bool Refracted, string Reason = "hit", double Share = 1);

    /// <summary>The leaned wave normal the view ray is bent at: <see cref="SurfaceNormal"/> with its slope scaled by <see cref="RefractSlope"/>.</summary>
    internal static Vec3 RefractionNormal(Vec3 w1, Vec3 w2, Vec3 w3, WaterValues water) {
        var n = SurfaceNormal(w1, w2, w3, water);
        return Unit(new Vec3(n.X * RefractSlope, n.Y * RefractSlope, n.Z));
    }

    internal static double MarchThicknessAt(double z) => Math.Max(MarchThickness, MarchThicknessShare * z);
    internal static double PlaneToleranceAt(double z) => Math.Max(PlaneTolerance, PlaneToleranceShare * z);

    /// <param name="Kind"><c>hit</c>, <c>offscreen</c>, <c>nothing</c> (the last step read nothing) or <c>lost</c> (no true hit).</param>
    /// <param name="S">Metres along the ray to the hit's refined step (behind the depth read there).</param>
    /// <param name="Sample">The camera ray of the hit's step (for no hit, of the last step).</param>
    /// <param name="Z">The depth read at the hit's step.</param>
    /// <param name="Cross">Metres along the ray to where it meets what was drawn: the crossing between the last read in front and the hit's, by
    /// linear interpolation of the ray's gap to the depth (the hit's step where the read in front was nothing).</param>
    /// <param name="CrossSample">The camera ray through the crossing: the pixel that shows behind the water.</param>
    internal readonly record struct Marched(string Kind, double S, Vec3 Sample, double Z, double Cross = 0, Vec3 CrossSample = default);

    /// <summary>
    /// The march of a ray through the opaque depth (owner 2026-12-16; the page's <c>march</c> and its GLSL are this): from
    /// <paramref name="origin"/> (eye-relative grid metres, at view depth <paramref name="originZ"/>) along the unit <paramref name="dir"/>, which gains
    /// <paramref name="rate"/> of view depth per metre, <see cref="MarchSteps"/> linear steps to <paramref name="span"/> metres. <paramref name="sceneAlong"/>
    /// gives the view depth drawn at the pixel of a camera ray (infinite for nothing, NaN off the screen). The first step at which the ray lies behind the
    /// depth read is refined by <see cref="RefineSteps"/> bisections against the last step in front of it; it is a true hit when the ray lies at most
    /// <see cref="MarchThicknessAt"/> behind the read there and the read is no nearer than <paramref name="originZ"/>, else the ray passes behind
    /// something standing in front of it and the march goes on. A hit's crossing is interpolated between the bracket's two reads, so the distance and
    /// the pixel shown do not hang on which side of a near tie the last bisections fall.
    /// </summary>
    internal static Marched March(Vec3 origin, double originZ, Vec3 dir, double rate, double span, Func<Vec3, double> sceneAlong, int steps = MarchSteps,
        int refine = RefineSteps) {
        double front = 0, frontGap = double.PositiveInfinity, last = double.PositiveInfinity;
        bool wasFront = true;
        double Gap(double z, double s) => double.IsFinite(z) ? z - (originZ + s * rate) : double.PositiveInfinity;
        var lastSample = Unit(origin);
        for (int k = 1; k <= steps; ++k) {
            double s = span * k / steps;
            var sample = Unit(origin + dir * s);
            double z = sceneAlong(sample);
            if (double.IsNaN(z)) return new Marched("offscreen", 0, sample, z);
            last = z;
            lastSample = sample;
            if (!(z <= originZ + s * rate)) { front = s; frontGap = Gap(z, s); wasFront = true; continue; }
            double hit = s, hitZ = z, lo = front, loGap = wasFront ? frontGap : double.PositiveInfinity;
            var hitSample = sample;
            if (wasFront) {
                for (int j = 0; j < refine; ++j) {
                    double mid = (lo + hit) / 2;
                    var m = Unit(origin + dir * mid);
                    double zm = sceneAlong(m);
                    if (!(zm <= originZ + mid * rate)) { lo = mid; loGap = Gap(zm, mid); } else { hit = mid; hitSample = m; hitZ = zm; }
                }
            }
            double hitGap = originZ + hit * rate - hitZ;
            if (hitZ >= originZ && hitGap <= MarchThicknessAt(hitZ)) {
                double cross = double.IsFinite(loGap) && loGap + hitGap > 0 ? lo + (hit - lo) * loGap / (loGap + hitGap) : hit;
                return new Marched("hit", hit, hitSample, hitZ, cross, Unit(origin + dir * cross));
            }
            wasFront = false;
        }
        return new Marched(double.IsFinite(last) ? "lost" : "nothing", 0, lastSample, last);
    }

    /// <summary>
    /// The ray the page's water follows behind a fragment (owner 2026-12-16; the page's <c>refractedRay</c> and its GLSL are this): the view
    /// ray <paramref name="view"/> from the eye, meeting the water <paramref name="distance"/> metres out, bent by Snell's law at <paramref name="normal"/>
    /// (unit, facing the eye: the leaned wave normal, or a pane's face), and marched through the scene (<see cref="March"/>) over <see cref="MarchReach"/>
    /// times the first guess (as far beyond the interface as the unbent ray's scene point; the fragment's own distance where nothing was drawn), a climbing
    /// ray only up to the top plane <paramref name="top"/> (metres above the eye; when NaN, the fragment's own height for the above-plane rule and
    /// no limit for a climbing ray). <paramref name="sceneAlong"/> gives the
    /// view depth (along <paramref name="forward"/>) drawn at the pixel of a camera ray. The unbent ray with its own pixel is followed where the hit lies
    /// above the top plane for a descending ray, where the march leaves the screen or finds no true hit for a descending ray, where the bent ray gains
    /// under <see cref="MinForward"/> of view depth per metre, or with <paramref name="on"/> false. The bent ray is mixed with the unbent one by
    /// <paramref name="share"/> (the plane's eased share of the bend on the page) times <paramref name="fade"/> at the shown camera ray (the page's
    /// screen-edge fade; 1 when null): its direction, scene distance and the camera ray shown (the clipped refraction source).
    /// </summary>
    internal static Followed RefractedRay(Vec3 view, double distance, Vec3 forward, Vec3 normal, bool pane, Func<Vec3, double> sceneAlong, bool on = true,
        double top = double.NaN, double share = 1, Func<Vec3, double> fade = null) {
        double fragZ = distance * view.Dot(forward);
        double sceneZ = sceneAlong(view);
        double scene0 = double.IsFinite(sceneZ) ? Math.Max(distance * (sceneZ / Math.Max(fragZ, 1e-6) - 1), 0) : double.PositiveInfinity;
        Followed Straight(string reason) => new(view, scene0, view, false, reason);
        if (!on) return Straight("off");
        var n = view.Dot(normal) < -1e-3 ? normal : pane ? view * -1 : Up;
        var t = Refract(view, n);
        double rate = t.Dot(forward);
        if (!(rate >= MinForward)) return Straight("off");
        var p = view * distance;
        double plane = double.IsFinite(top) ? top : p.Z;
        double span = MarchReach * (double.IsFinite(scene0) ? scene0 * view.Dot(n) / t.Dot(n) : distance);
        if (t.Z > 0 && double.IsFinite(top)) span = Math.Min(span, Math.Max((top - p.Z) / t.Z, 0));
        var m = March(p, fragZ, t, rate, span, sceneAlong);
        share = double.IsFinite(share) ? Math.Clamp(share, 0, 1) : 1;
        static Vec3 Mixed(Vec3 a, Vec3 b, double w) => w >= 1 ? b : Unit(a * (1 - w) + b * w);
        if (m.Kind == "hit") {
            var q = m.Sample * (m.Z / m.Sample.Dot(forward));
            if (t.Z < 0 && q.Z > plane + PlaneToleranceAt(m.Z)) return Straight("above");
            double w = share * (fade == null ? 1 : Math.Clamp(fade(m.CrossSample), 0, 1));
            if (w >= 1) return new Followed(t, m.Cross, m.CrossSample, true, "hit");
            return new Followed(Mixed(view, t, w), double.IsFinite(scene0) ? scene0 + (m.Cross - scene0) * w : m.Cross, Mixed(view, m.CrossSample, w), w > 0, "hit");
        }
        if (m.Kind == "nothing") return new Followed(Mixed(view, t, share), double.PositiveInfinity, Mixed(view, m.Sample, share), share > 0, "nothing");
        if (m.Kind == "lost" && t.Z > 0) return new Followed(Mixed(view, t, share), double.PositiveInfinity, Mixed(view, m.Sample, share), share > 0, "top");
        return Straight(m.Kind);
    }

    /// <summary>
    /// The second bend (owner 2026-12-16): a ray <paramref name="t"/> climbing in the water leaves through the top plane, where the surface's upward unit
    /// normal is <paramref name="n"/> (up where it does not face the ray). Snell's law from the water into the air gives the ray in the air; beyond the
    /// critical angle it is totally reflected back into the water (about the normal; mirrored in the flat plane where that would not descend).
    /// </summary>
    internal static (Vec3 Dir, bool Reflected) LeaveWater(Vec3 t, Vec3 n) {
        double c = t.Dot(n);
        if (!(c > 1e-3)) { n = Up; c = t.Z; }
        double k = 1 - Ior * Ior * (1 - c * c);
        if (k < 0) {
            var r = t + n * (-2 * c);
            return (r.Z < 0 ? r : new Vec3(t.X, t.Y, -t.Z), true);
        }
        return (t * Ior + n * (Math.Sqrt(k) - Ior * c), false);
    }

    /// <summary>The bed trace (ADR 0076 amended; the page's <c>traceBed</c> and its GLSL are this): its linear steps (spaced quadratically), its
    /// bisections, the longest a ray close to level is traced, and how far above the bed a structure hit must stand to be taken over the bed's.</summary>
    internal const int BedSteps = 16, BedRefine = 5;
    internal const double BedMaxPath = 512, StructureLift = 0.3;
    /// <summary>The most linear steps, in a tile with a stated range: <see cref="BedStepsFor"/>.</summary>
    internal const int BedMostSteps = 64;
    /// <summary>The trace's linear steps over a bed of a tile's depth range: <see cref="BedSteps"/> to 64 m, growing with its square root (32 at 256 m), so
    /// neither the steps' length nor their number grows with the whole depth.</summary>
    internal static int BedStepsFor(double range) => (int)Math.Clamp(Math.Ceiling(BedSteps * Math.Sqrt(range / DepthRange)), BedSteps, BedMostSteps);
    /// <summary>The longest a ray close to level is traced: <see cref="BedMaxPath"/> to 64 m, in proportion to a deeper range.</summary>
    internal static double BedMaxPathFor(double range) => BedMaxPath * Math.Max(range / DepthRange, 1);
    /// <summary>The structure march beside the bed trace: its linear steps and bisections (<see cref="March"/>'s <c>steps</c> and
    /// <c>refine</c>). Fewer than the march alone needs: the bed trace answers where it is lost.</summary>
    internal const int StructureSteps = 4, StructureRefine = 2;
    /// <summary>The edge fade: where the bed trace leaves the tile before it meets the bed, the bed is read on past the edge at the edge's
    /// height and the bend's share falls from 1 at the edge to 0 (the unbent ray) where that hit lies this many metres beyond it.</summary>
    internal const double ExitFade = 4;

    /// <summary>The bend's share at a bed hit past the tile's edge (<see cref="ExitFade"/>): 1 at the edge, 0 from ExitFade metres beyond it (the larger
    /// of the distances outside the square along x and y).</summary>
    internal static double ExitShare(Vec3 point, Bed bed) =>
        1 - Smoothstep(0, ExitFade, Math.Max(Math.Max(Math.Max(bed.X0 - point.X, point.X - bed.X0 - bed.Size), Math.Max(bed.Y0 - point.Y, point.Y - bed.Y0 - bed.Size)), 0));

    /// <summary>One tile's bed: its south-west corner and side (grid metres) and the bed's grid height at a point of it (the page: the water's
    /// top less the property texture's depth, <see cref="BedDepth"/>). A point outside the square is read at the square's nearest point. <paramref name="Range"/>
    /// is the tile's depth range.</summary>
    internal sealed record Bed(double X0, double Y0, double Size, Func<double, double, double> HeightAt, double Range = DepthRange) {
        internal bool Inside(Vec3 q) => q.X >= X0 && q.X <= X0 + Size && q.Y >= Y0 && q.Y <= Y0 + Size;
        internal double At(double x, double y) => HeightAt(Math.Clamp(x, X0, X0 + Size), Math.Clamp(y, Y0, Y0 + Size));
    }

    /// <param name="Kind"><c>hit</c>, <c>exit</c> (the ray left the tile's square first), <c>none</c> (it ran its limit) or <c>unknown</c> (it ran its limit
    /// and the bed there is of unknown depth, <see cref="UnknownDepth"/>).</param>
    internal readonly record struct BedHit(string Kind, double S, Vec3 Point);

    /// <summary>How far a ray may run in water whose top plane is at <paramref name="top"/>: to the tile's depth <paramref name="range"/> under the top going
    /// down (a centimetre to spare), to the top plane going up, unbounded when level.</summary>
    internal static double BedLimit(Vec3 start, Vec3 dir, double top, double range = DepthRange) =>
        dir.Z < 0 ? (start.Z - (top - range) + 0.01) / -dir.Z : dir.Z > 0 ? Math.Max((top - start.Z) / dir.Z, 0) : double.PositiveInfinity;

    /// <summary>
    /// The bed trace: a ray in the water from <paramref name="start"/> (grid metres) along the unit <paramref name="dir"/> against the tile's
    /// bed. n = <see cref="BedStepsFor"/> steps at <c>end (k / n)^2</c>, where <c>end</c> is the least of <paramref name="limit"/>, <see cref="BedMaxPathFor"/>
    /// and where the ray leaves the tile's square; the first step under the bed is refined by <see cref="BedRefine"/> bisections and the crossing
    /// interpolated between the bracket's two gaps. With <paramref name="bounded"/> false the square does not stop the ray: the bed beyond it is read at
    /// its edge (the edge fade).
    /// </summary>
    internal static BedHit TraceBed(Vec3 start, Vec3 dir, Bed bed, double limit, bool bounded = true) {
        static double Leave(double o, double d, double lo, double hi) => d > 0 ? (hi - o) / d : d < 0 ? (lo - o) / d : double.PositiveInfinity;
        double outside = bounded ? Math.Max(0, Math.Min(Leave(start.X, dir.X, bed.X0, bed.X0 + bed.Size), Leave(start.Y, dir.Y, bed.Y0, bed.Y0 + bed.Size)))
            : double.PositiveInfinity;
        double reach = Math.Min(double.IsFinite(limit) ? Math.Max(limit, 0) : double.PositiveInfinity, BedMaxPathFor(bed.Range));
        double end = Math.Min(reach, outside);
        Vec3 Point(double s) => start + dir * s;
        double Gap(double s) { var q = Point(s); return q.Z - bed.At(q.X, q.Y); }
        double lo = 0, gLo = Gap(0);
        int steps = BedStepsFor(bed.Range);
        for (int k = 1; k <= steps; ++k) {
            double s = end * ((double)k / steps) * ((double)k / steps), g = Gap(s);
            if (g > 0) { lo = s; gLo = g; continue; }
            double hi = s, gHi = g;
            for (int j = 0; j < BedRefine; ++j) {
                double mid = (lo + hi) / 2, gm = Gap(mid);
                if (gm > 0) { lo = mid; gLo = gm; } else { hi = mid; gHi = gm; }
            }
            double cross = gLo > 0 && gLo - gHi > 0 ? lo + (hi - lo) * gLo / (gLo - gHi) : hi;
            return new BedHit("hit", cross, Point(cross));
        }
        return new BedHit(outside < reach ? "exit" : gLo > UnknownDepth / 2 ? "unknown" : "none", end, Point(end));
    }

    /// <summary>Whether a structure hit at grid point <paramref name="q"/>, <paramref name="cross"/> metres along the ray, is taken over the bed trace: it is
    /// nearer than the bed's hit (or the trace met no bed) and, inside the tile, stands more than <see cref="StructureLift"/> above the bed.</summary>
    internal static bool StructureFirst(double cross, Vec3 q, BedHit b, Bed bed) {
        if (bed.Inside(q) && !(q.Z > bed.HeightAt(q.X, q.Y) + StructureLift)) return false;
        return b.Kind != "hit" || cross < b.S;
    }

    /// <summary>
    /// The ray a region's water follows with the bed trace (the page's <c>bedRay</c>): the view ray bent at the interface, traced against the
    /// tile's bed (<see cref="TraceBed"/>), and marched through <paramref name="sceneAlong"/> (the opaque depth) only for a structure standing on the bed;
    /// the nearer is taken (<see cref="StructureFirst"/>). A march lost behind an occluder the camera cannot see past leaves the bed's hit standing.
    /// Where the trace leaves the tile's square before it meets the bed, the edge fade: reason <c>edge</c>, the bent ray to the bed read on past the edge
    /// (<see cref="ExitShare"/>) mixed with the unbent ray by its share, with <paramref name="bedPoint"/> the hit's nearest point of the tile and the
    /// unbent camera ray as the sample (a share of 0: the unbent ray alone). Where the bent ray ends over a bed of unknown depth (<see cref="UnknownDepth"/>):
    /// reason <c>unknown</c>, the unbent ray, as with <paramref name="on"/> false. <paramref name="eye"/> and <paramref name="top"/> are grid metres. Other
    /// reasons: <c>bed</c> (with <paramref name="bedPoint"/> the grid point of the hit), <c>structure</c>, <c>top</c> / <c>nothing</c> (no bed within the
    /// ray's limit); <paramref name="traced"/> is the trace's kind.
    /// </summary>
    internal static Followed BedRay(Vec3 view, double distance, Vec3 forward, Vec3 normal, bool pane, Vec3 eye, double top, Func<Vec3, double> sceneAlong,
        Bed bed, out Vec3? bedPoint, out string traced, bool on = true) {
        bedPoint = null;
        traced = "off";
        if (!on) return RefractedRay(view, distance, forward, normal, pane, sceneAlong, false, top - eye.Z);
        double fragZ = distance * view.Dot(forward);
        double sceneZ = sceneAlong(view);
        double scene0 = double.IsFinite(sceneZ) ? Math.Max(distance * (sceneZ / Math.Max(fragZ, 1e-6) - 1), 0) : double.PositiveInfinity;
        var n = view.Dot(normal) < -1e-3 ? normal : pane ? view * -1 : Up;
        var t = Refract(view, n);
        var p = view * distance;
        var start = eye + p;
        var b = TraceBed(start, t, bed, BedLimit(start, t, top, bed.Range));
        traced = b.Kind;
        if (b.Kind == "unknown") return new Followed(view, scene0, view, false, "unknown", 0);
        if (b.Kind == "exit") {
            var far = TraceBed(start, t, bed, BedLimit(start, t, top, bed.Range), false);
            if (far.Kind == "unknown") { traced = far.Kind; return new Followed(view, scene0, view, false, "unknown", 0); }
            double share = far.Kind == "hit" ? ExitShare(far.Point, bed) : 0;
            if (!(share > 0)) return new Followed(view, scene0, view, false, "edge", 0);
            var mixed = share >= 1 ? t : Unit(view * (1 - share) + t * share);
            bedPoint = new Vec3(Math.Clamp(far.Point.X, bed.X0, bed.X0 + bed.Size), Math.Clamp(far.Point.Y, bed.Y0, bed.Y0 + bed.Size), far.Point.Z);
            return new Followed(mixed, double.IsFinite(scene0) ? scene0 + (far.S - scene0) * share : far.S, view, true, "edge", share);
        }
        double rate = t.Dot(forward);
        if (rate >= MinForward) {
            double span = MarchReach * (double.IsFinite(scene0) ? scene0 * view.Dot(n) / t.Dot(n) : distance);
            if (t.Z > 0) span = Math.Min(span, Math.Max((top - start.Z) / t.Z, 0));
            var m = March(p, fragZ, t, rate, span, sceneAlong, StructureSteps, StructureRefine);
            if (m.Kind == "hit") {
                var q = eye + m.Sample * (m.Z / m.Sample.Dot(forward));
                bool above = t.Z < 0 && q.Z > top + PlaneToleranceAt(m.Z);
                if (!above && StructureFirst(m.Cross, q, b, bed)) return new Followed(t, m.Cross, m.CrossSample, true, "structure");
            }
        }
        if (b.Kind == "hit") { bedPoint = b.Point; return new Followed(t, b.S, Unit(b.Point - eye), true, "bed"); }
        return new Followed(t, double.PositiveInfinity, Unit(b.Point - eye), true, t.Z > 0 ? "top" : "nothing");
    }

    /// <param name="Exit"><c>scene</c> (what was drawn), <c>top</c> (the top plane), <c>face</c> (an open face into the air) or <c>deep</c>.</param>
    internal readonly record struct Walk(double Path, bool Seen, bool Sky, string Exit);

    /// <summary>The walk that finds a ray's path in the water (the page's <c>waterPath</c> and its GLSL <c>pathInWater</c>): from <paramref name="start"/>
    /// (grid metres) along the unit <paramref name="v"/>, through 256 m columns whose water stands at <paramref name="waterIn"/> (null for none), the start's
    /// column at <paramref name="top"/>, to the first of what was drawn (<paramref name="scene"/> metres along, infinite for nothing), the column's top plane
    /// for a climbing ray, an open face into the air, or <see cref="WalkColumns"/> columns (infinitely deep).</summary>
    internal static Walk WaterPath(Vec3 start, Vec3 v, double top, double scene, Func<int, int, double?> waterIn) {
        const double big = 1e30;
        int cx = (int)Math.Floor((start.X + v.X * PaneStep) / 256), cy = (int)Math.Floor((start.Y + v.Y * PaneStep) / 256);
        double dx = v.X != 0 ? 256 / Math.Abs(v.X) : big, dy = v.Y != 0 ? 256 / Math.Abs(v.Y) : big;
        double nx = v.X > 0 ? ((cx + 1) * 256 - start.X) / v.X : v.X < 0 ? (cx * 256 - start.X) / v.X : big;
        double ny = v.Y > 0 ? ((cy + 1) * 256 - start.Y) / v.Y : v.Y < 0 ? (cy * 256 - start.Y) / v.Y : big;
        bool seen = double.IsFinite(scene);
        double h = top;
        for (int i = 0; i < WalkColumns; ++i) {
            double leave = Math.Min(nx, ny);
            double up = v.Z > 0 ? Math.Max((h - start.Z) / v.Z, 0) : big;
            if (scene <= leave && scene <= up) return new Walk(scene, seen, false, "scene");
            if (v.Z > 0 && up <= leave) return new Walk(up, true, !seen, "top");
            if (leave >= big) break;
            if (nx < ny) { cx += Math.Sign(v.X); nx += dx; } else { cy += Math.Sign(v.Y); ny += dy; }
            double? height = waterIn(cx, cy);
            if (height is not double hh || start.Z + v.Z * leave >= hh) return new Walk(leave, seen, false, "face");
            h = hh;
        }
        return new Walk(double.PositiveInfinity, false, false, "deep");
    }

    /// <summary>How many 256 m columns the walk crosses before the water is infinitely deep, and the step that picks a pane's column.</summary>
    internal const int WalkColumns = 8;
    internal const double PaneStep = 0.05;

    /// <param name="Length">Metres of water along the whole followed path (infinite: the deep colour).</param>
    /// <param name="Behind">What shows: <c>sample</c> (the pixel of <see cref="Sample"/>), <c>sky</c> (the sky along <see cref="Dir"/>), <c>ocean</c> (the
    /// ocean seen along <see cref="Dir"/> from <see cref="OceanDistance"/> metres, <see cref="OceanSeen"/>) or <c>none</c>.</param>
    /// <param name="BedPoint">With <see cref="Behind"/> <c>bed</c>: the grid point of the bed seen, whose colour is the tile's drape there.</param>
    /// <param name="Share">With <see cref="Behind"/> <c>bed</c>: the bed colour's share, mixed with the pixel of <see cref="Sample"/> (the edge fade; else 1).</param>
    internal readonly record struct Traced(double Length, bool Seen, string Behind, Vec3 Sample, Vec3 Dir, double OceanDistance, Followed Ray, bool Bent, bool Reflected,
        Vec3 BedPoint = default, double Share = 1);

    /// <summary>The ocean's displayed colour where a ray in the air meets it beyond an open face over the void: the ocean's own shading
    /// with flat waves, bottomless, under the void's look, lit.</summary>
    internal static Vec3 OceanSeen(Vec3 dir, double distance, AerialValues voidLook, WaterValues voidWater, byte[] sky) =>
        ShadeOverScene(new SceneInputs(dir, distance, double.PositiveInfinity, 1, new Vec3(0, 0, 0), Up, Up, Up), voidLook, voidWater, voidLook, sky);

    /// <summary>
    /// The whole followed path behind a water fragment (the page's <c>followWater</c> and the GLSL's <c>main</c> are this): the bent ray
    /// (<see cref="RefractedRay"/>), its walk (<see cref="WaterPath"/>), the second bend where it leaves through the top plane (<see cref="LeaveWater"/>:
    /// the ray in the air marched to its hit above the plane, else the sky along it; or, totally reflected, marched and walked on inside the water to what
    /// it meets under the plane, a side exit, or the deep colour), and what lies beyond an open face (no bend there: over the void the ocean where the ray
    /// descends onto it before what was drawn, else what was drawn, else the sky with an ocean or nothing without). <paramref name="eye"/> and
    /// <paramref name="top"/> are grid metres; <paramref name="ocean"/> is the ocean's height or NaN; <paramref name="exitNormal"/> gives the surface's
    /// upward unit normal at a point of the top plane; <paramref name="voidAt"/> says whether a column holds no region.
    /// </summary>
    /// <remarks><paramref name="sceneBelow"/> is the scene clipped at the water's plane, which the ray reads in the water (the page's
    /// refraction source); <paramref name="sceneAlong"/>, the whole scene, is read in the air. When null the ray reads <paramref name="sceneAlong"/> in both.</remarks>
    internal static Traced FollowWater(Vec3 view, double distance, Vec3 forward, Vec3 normal, bool pane, Vec3 eye, double top, double ocean,
        Func<Vec3, double> sceneAlong, Func<int, int, double?> waterIn, Func<Vec3, Vec3> exitNormal, Func<int, int, bool> voidAt, bool on = true,
        Func<Vec3, double> sceneBelow = null, Bed bed = null) {
        sceneBelow ??= sceneAlong;
        Vec3? firstBed = null;
        var ray = bed != null ? BedRay(view, distance, forward, normal, pane, eye, top, sceneBelow, bed, out firstBed, out _, on)
            : RefractedRay(view, distance, forward, normal, pane, sceneBelow, on, top - eye.Z);
        var start = eye + view * distance;
        Traced Beyond(Vec3 from, double before, Vec3 dir, Walk walk, double along, Vec3 sample, double path, bool reflected, bool bent, Vec3? bedPoint = null,
            double share = 1) {
            string what = bedPoint.HasValue ? "bed" : "sample";
            var at = bedPoint ?? default;
            if (walk.Exit == "scene") return new Traced(path, true, what, sample, dir, 0, ray, bent, reflected, at, share);
            if (walk.Exit == "face") {
                if (double.IsFinite(ocean) && dir.Z < 0) {
                    double h = (ocean - from.Z) / dir.Z;
                    var x = from + dir * h;
                    if (h >= walk.Path && !(along <= h) && voidAt((int)Math.Floor(x.X / 256), (int)Math.Floor(x.Y / 256)))
                        return new Traced(path, true, "ocean", sample, dir, before + h, ray, bent, reflected);
                }
                if (double.IsFinite(along)) return new Traced(path, true, what, sample, dir, 0, ray, bent, reflected, at, share);
                if (double.IsFinite(ocean) && dir.Z >= 0) return new Traced(path, true, "sky", sample, dir, 0, ray, bent, reflected);
            }
            return new Traced(double.PositiveInfinity, false, "none", sample, dir, 0, ray, bent, reflected);
        }
        // Over a bed of unknown depth the ray is the one drawn with refraction off, its exit from the water included.
        if (ray.Reason == "unknown") on = false;
        var walk = WaterPath(start, ray.Dir, top, ray.Scene, waterIn);
        if (walk.Exit != "top") return Beyond(start, distance, ray.Dir, walk, ray.Scene, ray.Sample, walk.Path, false, false, firstBed, ray.Reason == "edge" ? ray.Share : 1);
        if (!on) return new Traced(walk.Path, true, double.IsFinite(ray.Scene) ? "sample" : "sky", ray.Sample, ray.Dir, 0, ray, false, false);
        var e = start + ray.Dir * walk.Path;
        var er = e - eye;
        var (dir, reflected) = LeaveWater(ray.Dir, exitNormal(e));
        var along2 = reflected ? sceneBelow : sceneAlong;
        double ez = er.Dot(forward), rate = dir.Dot(forward), eZ = along2(Unit(er));
        double reach = MarchReach * (double.IsFinite(eZ) && eZ > ez && rate > 0 ? (eZ - ez) / rate : er.Length);
        var m = rate >= MinForward ? March(er, ez, dir, rate, reach, along2) : new Marched("off", 0, default, double.NaN);
        Vec3? q = m.Kind == "hit" ? m.Sample * (m.Z / m.Sample.Dot(forward)) : null;
        if (!reflected) {
            bool seenAbove = q is Vec3 qa && !(qa.Z < er.Z - PlaneToleranceAt(m.Z));
            return new Traced(walk.Path, true, seenAbove ? "sample" : "sky", seenAbove ? m.CrossSample : m.Sample, dir, 0, ray, true, false);
        }
        bool hit = q is Vec3 qb && !(qb.Z > er.Z + PlaneToleranceAt(m.Z));
        double along = hit ? m.Cross : double.PositiveInfinity;
        var sample = hit ? m.CrossSample : default;
        Vec3? reflectedBed = null;
        // With the bed the reflected ray is traced against it too: the bed's hit unless a structure stands nearer.
        if (bed != null) {
            var b2 = TraceBed(e, dir, bed, BedLimit(e, dir, top, bed.Range));
            // The march alone where the trace leaves the tile, or ends over a bed of unknown depth.
            if (b2.Kind is not ("exit" or "unknown") && !(hit && StructureFirst(m.Cross, eye + q.Value, b2, bed))) {
                along = b2.Kind == "hit" ? b2.S : double.PositiveInfinity;
                sample = default;
                if (b2.Kind == "hit") reflectedBed = b2.Point;
            }
        }
        var walk2 = WaterPath(e, dir, e.Z, along, waterIn);
        return Beyond(e, distance + walk.Path, dir, walk2, along, sample, walk.Path + walk2.Path, true, true, reflectedBed);
    }

    /// <summary>
    /// The page's water over the scene behind it (ADR 0076; the page's <c>shadeOverScene</c> and its GLSL are this): E1 along the followed
    /// ray's path to what is drawn behind, and for a surface E7's fresnel and reflected sky as <see cref="Shade"/> with the glitter on the
    /// unflattened wave normal, its lobe widened by <see cref="SceneInputs.GlintVariance"/>; for a pane a flat interface:
    /// the Fresnel reflection of the sky (<see cref="Fresnel"/>, capped at <see cref="PaneReflectCap"/>), the sun's specular at <see cref="PaneGlint"/>
    /// and the meniscus (the sky reflected about a normal halfway between the face and up). The result is the displayed colour itself, written over the
    /// scene (no blend, so no bed picture). Straight down onto the bed, with the flat-bed path and the bed's colour behind,
    /// it is <see cref="Shade"/>'s target, the 2D water. Test-facing: nothing in the renderer calls it.
    /// </summary>
    internal static Vec3 ShadeOverScene(SceneInputs input, AerialValues look, WaterValues water, AerialValues voidLook, byte[] sky) {
        double l = double.IsFinite(input.Path) ? Math.Clamp(input.Path, MinThickness, MaxPath) : MaxPath;
        Vec3 add;
        double through;
        if (input.Pane) {
            var v = input.View;
            var n = input.Normal.Length > 1e-12 ? Unit(input.Normal) : v * -1;
            var (inScatter, transmittance) = Fog(l, water);
            double f = Math.Min(Fresnel(-v.Dot(n)), PaneReflectCap);
            var radiance = Radiance(sky, voidLook, v - n * (2 * v.Dot(n)));
            var glint = Punctual(n, v * -1, water.Light, water) * water.Sunlit * (Math.Clamp(double.IsNaN(input.Lit) ? 0 : input.Lit, 0, 1) * PaneGlint);
            add = water.Fog.Map(WaterFog.SrgbToLinear) * (inScatter * (1 - f)) + radiance * f + glint;
            through = transmittance * (1 - f);
            double m = Math.Clamp(double.IsFinite(input.Meniscus) ? input.Meniscus : 0, 0, 1);
            if (m > 0) {
                var curve = Unit(n + Up);
                add = add * (1 - m) + Radiance(sky, voidLook, v - curve * (2 * v.Dot(curve))) * m;
                through *= 1 - m;
            }
        } else (add, through) = Surface(input.View, input.Distance, l, input.Lit, input.W1, input.W2, input.W3, water, voidLook, sky, input.GlintVariance);
        double Displayed(double behind, double extra) {
            double linear = through * WaterFog.SrgbToLinear(look.ToneInverse(Math.Clamp(behind, 0, 1))) + extra;
            return look.ToneForward(WaterFog.LinearToSrgb(Math.Clamp(double.IsNaN(linear) ? 0 : linear, 0, 1)));
        }
        return new Vec3(Displayed(input.Behind.X, add.X), Displayed(input.Behind.Y, add.Y), Displayed(input.Behind.Z, add.Z));
    }

    /// <summary>
    /// The metres of water a ray climbs from a point at <paramref name="height"/> before it reaches the water's top plane at <paramref name="top"/>
    /// (owner 2026-12-16: a pane seen from below the surface shows what lies beyond the top, tinted by this path, not the deep colour);
    /// infinite for a ray that does not climb. The page's walk ends there unless what is drawn is nearer or the ray leaves the water's column first.
    /// </summary>
    internal static double PathToTop(double height, double top, Vec3 view) =>
        view.Z > 0 ? Math.Max(top - height, 0) / view.Z : double.PositiveInfinity;

    /// <summary>E1 over a path of <paramref name="l"/> metres: the in-scatter's share of the fog colour and the transmittance.</summary>
    private static (double InScatter, double Transmittance) Fog(double l, WaterValues water) {
        double kd = water.Thick, ks = 1 / Math.Max(water.Light.X, WaterFog.LightClamp);
        double inScatter = Math.Pow(Math.Min(kd / (kd + ks) * (1 - Math.Pow(WaterFog.Falloff, (kd + ks) * l)), 1), WaterFog.InScatterExponent);
        double transmittance = Math.Pow(WaterFog.Falloff, l * kd);
        return (inScatter, transmittance);
    }

    /// <summary>Steps 1 to 5 of <see cref="Shade"/> for a path of <paramref name="l"/> metres: the linear light the surface adds (fog in-scatter,
    /// reflected sky, glitter) and the share of what is behind that comes through. With <paramref name="glintVariance"/> (the three.js page)
    /// the glitter is on the unflattened wave normal with its lobe widened by that variance; without it (the blend of <see cref="Shade"/>, kept as the straight-down reference of the 2D water)
    /// the normal is flattened toward up with distance as the viewer does.</summary>
    private static (Vec3 Add, double Through) Surface(Vec3 v, double distance, double l, double lit, Vec3 w1, Vec3 w2, Vec3 w3, WaterValues water,
        AerialValues voidLook, byte[] sky, double? glintVariance = null) {
        // 1. E1 along the view path.
        var (inScatter, transmittance) = Fog(l, water);
        var fog = water.Fog.Map(WaterFog.SrgbToLinear);
        // 2. Fresnel.
        var wavef = WaterSurface.Combine(w1, w2, w3);
        double g1 = water.ReflectAt(v.Dot(w1)), g2 = water.ReflectAt(v.Dot((w2 + w3) * 0.5)), g3 = water.ReflectAt(v.Dot(w3));
        double dx = g1 * g1 + g2 * g2 + g3 * g3, dy = water.ReflectAt(v.Dot(wavef));
        double k = Math.Min(1, dx);
        // 3. The reflected sky.
        var n = SurfaceNormal(w1, w2, w3, water);
        var radiance = Radiance(sky, voidLook, v - n * (2 * v.Dot(n)));
        // 4. The glitter.
        Vec3 glint;
        if (glintVariance is double variance) {
            glint = Punctual(Unit(wavef), v * -1, water.Light, water with { Alpha = GlintAlpha(water.Alpha, variance) }) * water.Sunlit * Math.Clamp(lit, 0, 1);
        } else {
            double vdu = Math.Clamp(-2 * v.Z, 0, 1);
            var glintNormal = Unit(Unit(wavef) + Up * (Math.Max(distance, 32) / 32 * (1 - vdu)));
            glint = Punctual(glintNormal, v * -1, water.Light, water) * water.Sunlit * Math.Clamp(lit, 0, 1);
        }
        // 5. What the surface adds, and what comes through it.
        return (fog * (inScatter * (1 - k)) + radiance * (k * dy) + glint, transmittance * (1 - k));
    }

    /// <param name="Target">The displayed colour of the water at the bed colour <c>b0</c>.</param>
    /// <param name="Alpha">The water's alpha for the page's blend.</param>
    /// <param name="Color">The water's displayed colour for the page's blend.</param>
    internal readonly record struct Result(Vec3 Target, double Alpha, Vec3 Color);

    private static readonly Vec3 Up = new(0, 0, 1);

    /// <summary>The page's water at one fragment. <paramref name="look"/> is the surface cell's look (its light and tone table), <paramref name="water"/>
    /// its water values, <paramref name="voidLook"/> the grid default's (its light aims the sky table, its tone table undoes it), <paramref name="sky"/> the
    /// look file's sky table.</summary>
    internal static Result Shade(Inputs input, AerialValues look, WaterValues water, AerialValues voidLook, byte[] sky) {
        var v = input.View;
        // 1. E1 along the view path.
        double flat = Math.Clamp(Math.Max(input.Depth, MinThickness) / Math.Max(-v.Z, MinDown), MinThickness, MaxPath);
        double l = flat;
        // 2 to 4: fresnel, the reflected sky and the glitter; 5. linear, then displayed.
        var (add, through) = Surface(v, input.Distance, l, input.Lit, input.W1, input.W2, input.W3, water, voidLook, sky);
        double Displayed(double bed, double extra) {
            double linear = through * WaterFog.SrgbToLinear(look.ToneInverse(Math.Clamp(bed, 0, 1))) + extra;
            return look.ToneForward(WaterFog.LinearToSrgb(Math.Clamp(double.IsNaN(linear) ? 0 : linear, 0, 1)));
        }
        var b0 = input.Bed;
        var target = new Vec3(Displayed(b0.X, add.X), Displayed(b0.Y, add.Y), Displayed(b0.Z, add.Z));
        double Slope(double bed, double extra) {
            double lo = Math.Max(bed - SlopeStep, 0), hi = Math.Min(bed + SlopeStep, 1);
            return (Displayed(hi, extra) - Displayed(lo, extra)) / (hi - lo);
        }
        double slope = Math.Clamp((Slope(b0.X, add.X) + Slope(b0.Y, add.Y) + Slope(b0.Z, add.Z)) / 3, 0, 1);
        double alpha = 1 - slope;
        if (alpha < MinAlpha) return new Result(target, alpha, target);
        var color = new Vec3((target.X - slope * b0.X) / alpha, (target.Y - slope * b0.Y) / alpha, (target.Z - slope * b0.Z) / alpha).Clamp(0, 1);
        return new Result(target, alpha, color);
    }

    /// <summary>The sky table along a direction as linear light: its display step undone through the void look's tone table.</summary>
    private static Vec3 Radiance(byte[] sky, AerialValues voidLook, Vec3 dir) =>
        Sky(sky, voidLook.Light, dir).Map(c => WaterFog.SrgbToLinear(voidLook.ToneInverse(c)));

    private static Vec3 Unit(Vec3 v) {
        double length = v.Length;
        return length > 1e-12 && double.IsFinite(length) ? v * (1 / length) : Up;
    }

    /// <summary>The sky table (displayed, 0..1) in a direction, bilinear between its texels as the page's linear sampler reads it: row
    /// <c>8 + 8 dir.z</c>, column <c>7 acos(dir.light) / pi</c>, both clamped to the table.</summary>
    internal static Vec3 Sky(byte[] table, Vec3 light, Vec3 dir) {
        double row = Math.Clamp(Math.Clamp(dir.Z, -1, 1) * 8 + 8, 0, AerialSky.Rows - 1);
        double column = Math.Clamp(Math.Acos(Math.Clamp(dir.Dot(light), -1, 1)) / Math.PI * 7, 0, AerialSky.Columns - 1);
        int r0 = Math.Min((int)Math.Floor(row), AerialSky.Rows - 2), c0 = Math.Min((int)Math.Floor(column), AerialSky.Columns - 2);
        double fr = row - r0, fc = column - c0;
        Vec3 At(int r, int c) { int o = (r * AerialSky.Columns + c) * 3; return new Vec3(table[o], table[o + 1], table[o + 2]) * (1d / 255); }
        return Vec3.Lerp(Vec3.Lerp(At(r0, c0), At(r0, c0 + 1), fc), Vec3.Lerp(At(r0 + 1, c0), At(r0 + 1, c0 + 1), fc), fr);
    }

    /// <summary>The viewer's <c>pbrPunctual</c> specular for metallic 1 times <c>NdotL</c>, clamped to 0..10 per channel, per unit of light.</summary>
    internal static Vec3 Punctual(Vec3 normal, Vec3 toEye, Vec3 light, WaterValues water) {
        var half = Unit(light + toEye);
        double nDotL = Math.Clamp(normal.Dot(light), 0.001, 1);
        double nDotV = Math.Clamp(Math.Abs(normal.Dot(toEye)), 0.001, 1);
        double nDotH = Math.Clamp(normal.Dot(half), 0, 1);
        double vDotH = Math.Clamp(toEye.Dot(half), 0, 1);
        var f0 = water.Base;
        double r90 = Math.Clamp(Math.Max(f0.X, Math.Max(f0.Y, f0.Z)) * 25, 0, 1);
        double schlick = Math.Pow(1 - vDotH, 5);
        var fresnel = f0 + (new Vec3(r90, r90, r90) - f0) * schlick;
        double r = water.Alpha, r2 = r * r;
        double g = 2 * nDotL / (nDotL + Math.Sqrt(r2 + (1 - r2) * nDotL * nDotL)) * (2 * nDotV / (nDotV + Math.Sqrt(r2 + (1 - r2) * nDotV * nDotV)));
        double f = (nDotH * r2 - nDotH) * nDotH + 1;
        double d = r2 / (Math.PI * f * f);
        double common = g * d / (4 * nDotL * nDotV) * nDotL;
        return (fresnel * common).Clamp(0, WaterSurface.PunctualClamp);
    }
}
