using System;

namespace Anaximander.Eep;

/// <summary>
/// One PBR fragment's material, as the shading reads it: linear light, the material's factors already applied.
/// <see cref="Base"/> is the linear base colour (<c>srgb_to_linear(texture) * factor</c>), <see cref="Metallic"/>, <see cref="Roughness"/>
/// (perceptual) and <see cref="Occlusion"/> are 0..1, <see cref="Emissive"/> is the linear emissive colour (<c>factor * srgb_to_linear(texture)</c>)
/// and <see cref="Normal"/> the shading normal (the geometric normal perturbed by the normal map) in region axes.
/// </summary>
internal readonly record struct PbrSample(Vec3 Base, double Metallic, double Roughness, double Occlusion, Vec3 Emissive, Vec3 Normal) {
    /// <summary>A flat-coloured, unperturbed sample (no textures, occlusion 1, no emissive).</summary>
    internal static PbrSample Plain(Vec3 baseColor, double metallic, double roughness, Vec3 normal) =>
        new(baseColor, metallic, roughness, 1, default, normal);
}

/// <summary>Which of the viewer's passes lights the face: the deferred pass (an <c>OPAQUE</c> or <c>MASK</c> material) or the forward alpha
/// pass (<c>BLEND</c>, <c>class2/deferred/pbralphaF.glsl</c>). They light local lights differently.</summary>
internal enum PbrLightPass { Deferred, Forward }

/// <summary>
/// The baked PBR shading model (ADR 0083 amendment): one PBR fragment lit by the frame's sun and sky and
/// the region's local lights, in the viewer's own absolute terms, as a pure function. Linear light out, before the water fog, the haze and the
/// display step, which follow unchanged. Not yet wired into any render path.
/// <para>
/// Followed from Firestorm <c>f73fec741f</c> (read, not copied; shader paths under <c>indra/newview/app_settings/shaders/</c>):
/// </para>
/// <list type="bullet">
/// <item><b>Inputs</b> (<c>class3/deferred/softenLightF.glsl</c> 139-188, PBR branch): <c>calcDiffuseSpecular</c>
/// (<c>class1/deferred/deferredUtil.glsl</c> 565-571) makes diffuse <c>base * 0.96 * (1 - m)</c> and <c>F0 = mix(0.04, base, m)</c>;
/// <c>scol</c> is the sun's lit share alone (the PBR G-buffer's albedo alpha is 0, so <c>max(scol, alpha)</c> is <c>scol</c>), never
/// <c>min(n.l, scol)</c>; <c>sunlit</c> and <c>amblit</c> are the legacy chain's (<see cref="SkyLight"/>; classic mode: neither linearized,
/// sunlit times 1.35).</item>
/// <item><b>Irradiance</b> is <c>amblit</c>: with Halcyon's skies (probe ambiance 0) and in classic mode the probes give back exactly
/// that (<c>class3/deferred/reflectionProbeF.glsl</c> 744-747). <b>Radiance</b> is <see cref="SkyStandIn"/> along the reflected view
///: the probe cube is not captured, so neither the scene, SSAO, hero probes nor screen-space reflection is modelled.</item>
/// <item><b><c>pbrBaseLight</c></b> (<c>deferredUtil.glsl</c> 573-623): the IBL (<c>pbrIbl</c>, 375-395) <c>irradiance * diffuse * ao +
/// radiance * (F0 A + B) * ao</c> with <c>(A, B)</c> from <see cref="PbrBrdfTable"/> at <c>(|n.v|, 1 - roughness)</c>; the sun
/// <c>clamp(n.l (diff + spec), 0, 10) * sunlit * 3 * scol</c> with <c>pbrPunctual</c> (457-519: GGX, Smith, Schlick, roughness floored at
/// 8/255, <c>n.l</c> and <c>|n.v|</c> floored at 0.001); plus the emissive. <b>Classic mode</b> takes its own branch (591-612): ambient
/// <c>srgb_to_linear(amblit * 0.9) * diffuse</c> (no occlusion, no diffuse IBL), sun <c>clamp(srgb_to_linear(linear_to_srgb(min(n.l^1.2,
/// scol)) * sunlit * 0.7) * pi * (diff + spec) * scol, 0, 10)</c>, combined as <c>srgb_to_linear(linear_to_srgb(ambient) + 1.1
/// linear_to_srgb(sun))</c>, then the specular IBL and the emissive. The deferred pass multiplies by the classic <c>final_scale</c> 1.1
/// and applies <c>clampHDRRange</c> (0..11.2; <c>softenLightF.glsl</c> 279-283, <c>deferredUtil.glsl</c> 83-94).</item>
/// <item><b>The HDR path</b> (probe ambiance above 0) is lit as the legacy path, with the radiance scaled by <c>sky_hdr_scale</c> as
/// <see cref="SkyRadiance"/> scales it; ADR 0049's residuals stand (the probe ambient mixed in by the ambiance and the settled exposure are
/// not modelled).</item>
/// <item><b>Local lights, deferred pass</b> (<c>OPAQUE</c>, <c>MASK</c>). Point lights (<c>class3/deferred/pointLightF.glsl</c> 95-118,
/// <c>multiPointLightF.glsl</c> 88-125): <c>attenuation * colour * 3.25 * clamp(n.l (diff + spec), 0, 10)</c>. Projectors
/// (<c>spotLightF.glsl</c> 146-187): inside the frustum, <c>attenuation * texel * colour * 3.25 * shadow</c> through the same punctual term
/// toward the frustum origin, plus the ambiance <c>min(((n.l' / 2 + 1/2) + 1 + (n.l^2 / 2 + 1/2)) amb * attenuation, 1) * colour * coarsest
/// texel * 3.25</c> through the same term again (<c>n.l'</c> is <c>calcHalfVectors</c>' floor 1e-6, <c>n.l</c> the punctual floor 0.001;
/// the PBR branch never raises <c>lit</c> above 0, so the cap is 1). Each light is at least 0 and is scaled by 0.9 in classic mode.</item>
/// <item><b>Local lights, forward pass</b> (<c>BLEND</c>; <c>class2/deferred/pbralphaF.glsl</c> 197-220, <c>pbrCalcPointLightOrSpotLight</c>,
/// <c>deferredUtil.glsl</c> 521-563): <c>spot^2 * attenuation * colour * 3</c> through the punctual term, with <c>spot = 1</c> for a point
/// light and <c>max(-axis . l, 0)</c> for a projector (no image; <c>pipeline.cpp</c> 6568-6593), scaled by 0.9 in classic mode; the sum
/// joins the sky's before the classic 1.1, with no <c>clampHDRRange</c> and a floor of 0. The viewer's limit of seven forward lights nearest
/// the camera is not modelled.</item>
/// <item><b>Yaw-averaged</b> (a live sprite, ADR 0057): the mean over <see cref="YawSamples"/> headings of the normal about the vertical of the
/// whole sky and sun result, specular and IBL included; the view is not turned (it is straight down for a sprite) and local lights are not
/// used.</item>
/// <item><b>The view cone</b>: the punctual specular of the sun and of every local light is averaged over a cone of
/// view directions about the mode's view (<see cref="PbrCone"/>); the viewer's single view puts every flat metal roof in the sun's glint on a map
/// that sees every pixel straight down. The image-based specular and the diffuse keep the single view. <c>coneAveraged: false</c> is the viewer's
/// own chain.</item>
/// <item><b>The terrain's sky table</b>: PBR terrain, always seen straight down, reads the sky's reflection from
/// <see cref="SkyRadiance.Reflected"/>'s 65 x 65 table instead of evaluating the sky per pixel (<c>skyTable</c> of <see cref="ShadeLinear"/>);
/// every PBR face keeps the exact sky.</item>
/// <item><b>Fullbright and glow</b> do not apply to a PBR face: the emissive term is its light.</item>
/// </list>
/// Immutable after construction; one instance serves any number of threads.
/// </summary>
internal sealed class PbrShade {
    /// <summary><c>calcDiffuseSpecular</c>'s dielectric reflectance.</summary>
    internal const double DielectricF0 = 0.04;
    /// <summary><c>pbrPunctual</c>'s roughness floor and its <c>n.l</c> / <c>n.v</c> floor; the punctual clamp.</summary>
    internal const double MinRoughness = 8.0 / 255.0, MinCosine = 0.001, PunctualClamp = 10;
    /// <summary>The sun's scale in <c>pbrBaseLight</c>, the deferred local lights' scale and the forward lights' scale.</summary>
    internal const double SunScale = 3, DeferredLightScale = 3.25, ForwardLightScale = 3;
    /// <summary><c>calcHalfVectors</c>' floor of <c>n.l</c>.</summary>
    internal const double HalfVectorFloor = 0.000001;
    /// <summary><c>clampHDRRange</c>'s ceiling.</summary>
    internal const double HdrRangeCeiling = 11.2;
    /// <summary>Headings averaged by the yaw-averaged mode (ADR 0057).</summary>
    internal const int YawSamples = LightGrade.YawSamples;
    /// <summary>The cosine-weighted hemisphere mean's quadrature: rings in <c>sin^2 theta</c> and sectors in azimuth.</summary>
    internal const int MeanRings = 32, MeanSectors = 64;

    private readonly SkyLight _sky;
    private readonly SkyRadiance _radiance;
    private readonly SceneLights _lights;
    private readonly bool _yawAveraged;
    private readonly bool _coneAveraged;
    private readonly Vec3 _sunlit;
    private readonly double _finalScale;

    internal SkyLight Sky => _sky;
    internal LightingPath Path => _sky.Path;
    /// <summary>The cosine-weighted mean of the frame's sky radiance over the upper hemisphere (linear light).</summary>
    internal Vec3 SkyMean { get; }

    /// <param name="frame">The frame.</param>
    /// <param name="lights">The region's local lights, or null.</param>
    /// <param name="yawAveraged">Light a surface that turns about the vertical (ADR 0057): see the class remarks.</param>
    /// <param name="coneAveraged">Average the punctual specular (the sun and the local lights) over a cone of view directions (<see cref="PbrCone"/>). False is the viewer's own single-view chain, which the tests' independent oracle follows.</param>
    internal PbrShade(EnvironmentFrame frame, SceneLights lights = null, bool yawAveraged = false, bool coneAveraged = true) {
        ArgumentNullException.ThrowIfNull(frame);
        _sky = new SkyLight(frame);
        _radiance = new SkyRadiance(frame);
        _yawAveraged = yawAveraged;
        _coneAveraged = coneAveraged;
        _lights = yawAveraged ? SceneLights.None : lights ?? SceneLights.None;
        _sunlit = _sky.Path == LightingPath.Classic ? _sky.BodyColor * (SkyLight.SunlightSetting * SkyLight.ClassicSunlit) : _sky.Direct;
        _finalScale = _sky.Path == LightingPath.Classic ? SkyLight.ClassicFinalScale : 1;
        SkyMean = HemisphereMean(_radiance);
    }

    /// <summary>The <c>sunlit</c> the PBR branch receives: <see cref="SkyLight.Direct"/>, or in classic mode the unlinearized body colour times 1.35.</summary>
    internal Vec3 Sunlit => _sunlit;

    /// <summary>The irradiance the PBR branch receives (<c>amblit</c>): grey linear light, or in classic mode coloured and not linearized.</summary>
    internal Vec3 Irradiance(Vec3 normal) {
        if (_sky.Path == LightingPath.Classic) return _sky.ClassicAmblit(normal);
        double a = _sky.AmbientIrradiance(normal);
        return new Vec3(a, a, a);
    }

    /// <summary>
    /// The probe stand-in: the frame's sky radiance (<see cref="SkyRadiance.Linear"/>, the colour the water reflects, E7) along
    /// the unit direction <paramref name="r"/>, blended linearly by the perceptual <paramref name="roughness"/> toward <see cref="SkyMean"/>.
    /// </summary>
    internal Vec3 SkyStandIn(Vec3 r, double roughness) => Vec3.Lerp(_radiance.Linear(r), SkyMean, Clamp01(roughness));

    /// <summary>
    /// <see cref="SkyStandIn"/> for a view straight down about the unit normal <paramref name="n"/>, with the reflected sky read from
    /// <see cref="SkyRadiance.Reflected"/>'s 65 x 65 table (interpolated; exact for a normal that does not point up) instead of evaluated: the
    /// approximation of PBR terrain.
    /// </summary>
    internal Vec3 SkyStandInDown(Vec3 n, double roughness) => Vec3.Lerp(_radiance.Reflected(n), SkyMean, Clamp01(roughness));

    private static Vec3 HemisphereMean(SkyRadiance radiance) {
        // Cosine-weighted directions: sin^2 theta uniform in rings, azimuth uniform in sectors, each cell's midpoint.
        Vec3 sum = default;
        for (int ring = 0; ring < MeanRings; ++ring) {
            double u = (ring + 0.5) / MeanRings, sin = Math.Sqrt(u), cos = Math.Sqrt(1 - u);
            for (int sector = 0; sector < MeanSectors; ++sector) {
                double phi = 2 * Math.PI * (sector + 0.5) / MeanSectors;
                sum += radiance.Linear(new Vec3(sin * Math.Cos(phi), sin * Math.Sin(phi), cos));
            }
        }
        return sum * (1d / (MeanRings * MeanSectors));
    }

    /// <summary><c>calcDiffuseSpecular</c>: the diffuse colour and <c>F0</c> of a linear base colour and metallic.</summary>
    internal static (Vec3 Diffuse, Vec3 Specular) DiffuseSpecular(Vec3 baseColor, double metallic) {
        var diffuse = baseColor * ((1 - DielectricF0) * (1 - metallic));
        var f0 = new Vec3(DielectricF0, DielectricF0, DielectricF0);
        return (diffuse, f0 + (baseColor - f0) * metallic);
    }

    /// <summary><c>pbrPunctual</c>'s outputs: the floored <c>n.l</c>, the diffuse and the specular contributions per unit of light.</summary>
    internal readonly record struct Punctual(double NdotL, Vec3 Diffuse, Vec3 Specular) {
        /// <summary><c>clamp(n.l (diff + spec), 0, 10)</c>.</summary>
        internal Vec3 Clamped => ((Diffuse + Specular) * NdotL).Clamp(0, PunctualClamp);
    }

    /// <summary>
    /// <c>pbrPunctual</c> for unit <paramref name="n"/>, <paramref name="v"/> (surface to eye) and <paramref name="l"/> (surface to light). A half
    /// vector of no length (the light exactly behind the eye's opposite) is taken as the normal.
    /// </summary>
    internal static Punctual PunctualTerms(Vec3 diffuseColor, Vec3 specularColor, double roughness, Vec3 n, Vec3 v, Vec3 l, double widening = 0) {
        var geometry = new PunctualGeometry(specularColor, n, v, l);
        return new Punctual(geometry.NdotL, geometry.Diffuse(diffuseColor), geometry.Specular(roughness, widening));
    }

    /// <summary>
    /// What <c>pbrPunctual</c> works out before it looks at the roughness: the floored <c>n.l</c> and <c>|n.v|</c>, <c>n.h</c> and the Fresnel term.
    /// The diffuse needs only these, so a caller that wants no specular (or a second lobe of the same geometry) skips (or reuses) the rest.
    /// </summary>
    private readonly struct PunctualGeometry {
        internal readonly double NdotL, NdotV, NdotH;
        private readonly Vec3 _fresnel;

        internal PunctualGeometry(Vec3 specularColor, Vec3 n, Vec3 v, Vec3 l) {
            double reflectance = Math.Max(specularColor.X, Math.Max(specularColor.Y, specularColor.Z));
            double r90 = Math.Clamp(reflectance * 25, 0, 1);
            var sum = l + v;
            double length = sum.Length;
            var h = length > 1e-12 && double.IsFinite(length) ? sum * (1 / length) : n;
            NdotL = Math.Clamp(n.Dot(l), MinCosine, 1); NdotV = Math.Clamp(Math.Abs(n.Dot(v)), MinCosine, 1);
            NdotH = Math.Clamp(n.Dot(h), 0, 1);
            double vh = Math.Clamp(v.Dot(h), 0, 1);
            double schlick = Math.Pow(Math.Clamp(1 - vh, 0, 1), 5);
            _fresnel = specularColor + (new Vec3(r90, r90, r90) - specularColor) * schlick;
        }

        internal Vec3 Diffuse(Vec3 diffuseColor) => (new Vec3(1, 1, 1) - _fresnel) * diffuseColor * (1 / Math.PI);

        /// <summary>The GGX specular at perceptual <paramref name="roughness"/> (floored at 8/255). The cone's <paramref name="widening"/> joins the lobe alone: the occlusion terms keep the material's own roughness.</summary>
        internal Vec3 Specular(double roughness, double widening) {
            roughness = Math.Max(roughness, MinRoughness);
            double alpha = roughness * roughness, alpha2 = alpha * alpha;
            double g = 2 * NdotL / (NdotL + Math.Sqrt(alpha2 + (1 - alpha2) * NdotL * NdotL)) * (2 * NdotV / (NdotV + Math.Sqrt(alpha2 + (1 - alpha2) * NdotV * NdotV)));
            double lobe = alpha2 + widening;
            double denominator = (NdotH * lobe - NdotH) * NdotH + 1;
            double d = lobe / (Math.PI * denominator * denominator);
            return _fresnel * (g * d / (4 * NdotL * NdotV));
        }
    }

    /// <summary>
    /// <see cref="PunctualTerms"/> with the specular averaged over a cone of view directions about <paramref name="v"/> (see
    /// <see cref="PbrCone"/>): the diffuse and <c>n.l</c> are the single view's, the specular the cone's mean. For a normal along the view the exact
    /// mean from <see cref="PbrCone.Lookup"/>; for a tilted one the widened lobe; a smoothstep of the tilt between. The cone is the roughness's own
    /// (<see cref="PbrCone.ConeHalfAngle"/>): none at roughness 0, which is the single view.
    /// </summary>
    internal static Punctual ConePunctualTerms(Vec3 diffuseColor, Vec3 specularColor, double roughness, Vec3 n, Vec3 v, Vec3 l) {
        var geometry = new PunctualGeometry(specularColor, n, v, l);
        var diffuse = geometry.Diffuse(diffuseColor);
        // The cone shrinks with the roughness to none at 0, so a perfect mirror keeps the single view.
        if (!(roughness > 0)) return new Punctual(geometry.NdotL, diffuse, geometry.Specular(roughness, 0));
        double cosTilt = Math.Min(Math.Abs(n.Dot(v)), 1);
        double tilt = double.IsNaN(cosTilt) ? Math.PI / 2 : Math.Acos(cosTilt);
        double weight = PbrCone.ToksvigWeight(tilt);
        Vec3 specular = default;
        if (weight < 1) {
            var (a, b) = PbrCone.Lookup(roughness, Math.Acos(Math.Clamp(geometry.NdotL, 0, 1)));
            double reflectance = Math.Max(specularColor.X, Math.Max(specularColor.Y, specularColor.Z));
            double r90 = Math.Clamp(reflectance * 25, 0, 1);
            specular = new Vec3(specularColor.X * a + (r90 - specularColor.X) * b, specularColor.Y * a + (r90 - specularColor.Y) * b,
                specularColor.Z * a + (r90 - specularColor.Z) * b);
            // Below the table's first row (the roughness floor) the cone is smaller than that row's: the single view blends in toward roughness 0.
            // The single view's specular is worked out only here: it is the one place it is used.
            if (roughness < PbrCone.MinRoughness) {
                var single = geometry.Specular(roughness, 0);
                specular = single + (specular - single) * (roughness / PbrCone.MinRoughness);
            }
        }
        if (weight > 0) {
            var widened = geometry.Specular(roughness, PbrCone.WideningAt(roughness));
            specular = weight >= 1 ? widened : specular * (1 - weight) + widened * weight;
        }
        return new Punctual(geometry.NdotL, diffuse, specular);
    }

    private Punctual Terms(Vec3 diffuseColor, Vec3 specularColor, double roughness, Vec3 n, Vec3 v, Vec3 l) =>
        _coneAveraged ? ConePunctualTerms(diffuseColor, specularColor, roughness, n, v, l) : PunctualTerms(diffuseColor, specularColor, roughness, n, v, l);

    /// <summary><c>pbrIbl</c>: the diffuse and specular image-based light, both times the occlusion.</summary>
    internal static (Vec3 Diffuse, Vec3 Specular) Ibl(Vec3 diffuseColor, Vec3 specularColor, Vec3 radiance, Vec3 irradiance, double ao, double nDotV,
            double roughness) {
        var (a, b) = PbrBrdfTable.Lookup(Math.Clamp(nDotV, 0, 1), roughness);
        return (irradiance * diffuseColor * ao, radiance * (specularColor * a + new Vec3(b, b, b)) * ao);
    }

    /// <summary>
    /// The lit fragment in linear light, not clamped to 1: <paramref name="view"/> is the unit direction from the surface to the eye (straight up
    /// for a 2D tile or a sprite, the normal for a 3D texel), <paramref name="lit"/> the sun's unshadowed share (0..1, the
    /// viewer's <c>scol</c>), <paramref name="position"/> the point in region metres (for the local lights). <paramref name="skyTable"/> reads the
    /// sky's reflection from the 65 x 65 table (<see cref="SkyStandInDown"/>) when the view is straight up; only PBR terrain asks for it
    ///, every face takes the exact sky. A fragment <paramref name="depth"/> metres under its region's water (ADR 0087; 0 or less: not
    /// under it) takes the substitutions of ADR 0087: the sun term takes the refracted direction for <c>n.l</c> and the half vector (the view as
    /// before) and the beam's factor <c>T_F cos θi / cos θr</c> on the sun's light (in classic mode on <c>n.l</c> inside <c>min(n.l^1.2, scol)</c>, where
    /// the viewer's <c>da</c> is); the sunlit colour takes the sun's leg and the sky's terms (the image-based light, in classic mode the
    /// ambient's colour) the sky's leg, per channel. The emissive and the local lights are not dimmed.
    /// </summary>
    internal Vec3 ShadeLinear(in PbrSample sample, Vec3 view, double lit, Vec3 position = default, PbrLightPass pass = PbrLightPass.Deferred,
            bool skyTable = false, double depth = 0) {
        var s = Sanitize(sample);
        var v = Unit(view, SurfacePoint.Up);
        skyTable &= !_yawAveraged && v.X == 0 && v.Y == 0 && v.Z == 1;
        double scol = double.IsNaN(lit) ? 1 : Math.Clamp(lit, 0, 1);
        var (diffuseColor, specularColor) = DiffuseSpecular(s.Base, s.Metallic);
        if (_yawAveraged) {
            var n = s.Normal;
            Vec3 sum = default;
            for (int i = 0; i < YawSamples; ++i) {
                double angle = 2 * Math.PI * i / YawSamples, cos = Math.Cos(angle), sin = Math.Sin(angle);
                var turned = new Vec3(n.X * cos - n.Y * sin, n.X * sin + n.Y * cos, n.Z);
                sum += Finish(SkyTerms(s, diffuseColor, specularColor, turned, v, scol, false, depth) + s.Emissive, default, pass);
            }
            return sum * (1d / YawSamples);
        }
        var sky = SkyTerms(s, diffuseColor, specularColor, s.Normal, v, scol, skyTable, depth) + s.Emissive;
        var lights = LocalLights(s, diffuseColor, specularColor, position, v, pass);
        return Finish(sky, lights, pass);
    }

    /// <summary>The sky's part plus the local lights' as each pass combines them: deferred, the sky's part scaled and range-clamped and the
    /// lights added after; forward, the lights joined first, then the scale and a floor of 0.</summary>
    private Vec3 Finish(Vec3 sky, Vec3 lights, PbrLightPass pass) {
        if (pass == PbrLightPass.Forward) {
            var c = (sky + lights) * _finalScale;
            return new Vec3(Floor(c.X), Floor(c.Y), Floor(c.Z));
        }
        var scaled = sky * _finalScale;
        return new Vec3(ClampHdr(scaled.X), ClampHdr(scaled.Y), ClampHdr(scaled.Z)) + lights;
    }

    private static double Floor(double value) => double.IsNaN(value) ? 0 : Math.Max(value, 0);
    private static double ClampHdr(double value) => double.IsNaN(value) ? 0 : double.IsInfinity(value) ? 1 : Math.Clamp(value, 0, HdrRangeCeiling);

    /// <summary><c>pbrBaseLight</c> without the emissive, for a unit normal.</summary>
    private Vec3 SkyTerms(in PbrSample s, Vec3 diffuseColor, Vec3 specularColor, Vec3 n, Vec3 v, double scol, bool skyTable, double depth) {
        double nv = Math.Clamp(Math.Abs(n.Dot(v)), MinCosine, 1);
        Vec3 radiance;
        if (skyTable) radiance = SkyStandInDown(n, s.Roughness);
        else {
            var r = n * (2 * n.Dot(v)) - v;
            double rLength = r.Length;
            r = rLength > 1e-12 && double.IsFinite(rLength) ? r * (1 / rLength) : n;
            radiance = SkyStandIn(r, s.Roughness);
        }
        var irradiance = Irradiance(n);
        var (iblDiffuse, iblSpecular) = Ibl(diffuseColor, specularColor, radiance, irradiance, s.Occlusion, nv, s.Roughness);
        if (depth > 0) return SubmergedTerms(s, diffuseColor, specularColor, n, v, scol, depth, irradiance, iblDiffuse, iblSpecular);
        var p = Terms(diffuseColor, specularColor, s.Roughness, n, v, _sky.Direction);
        if (_sky.Path == LightingPath.Classic) {
            var ambient = irradiance.Map(c => WaterFog.SrgbToLinear(c * SkyLight.ClassicAmbientWeight)) * diffuseColor;
            double contribution = WaterFog.LinearToSrgb(Math.Clamp(Math.Min(Math.Pow(p.NdotL, SkyLight.ClassicSunExponent), scol), 0, 1));
            var sunContribution = _sunlit.Map(c => WaterFog.SrgbToLinear(contribution * c * SkyLight.ClassicSunWeight) * Math.PI);
            var sun = (sunContribution * ((p.Diffuse + p.Specular) * scol)).Clamp(0, PunctualClamp);
            var combined = new Vec3(Combine(ambient.X, sun.X), Combine(ambient.Y, sun.Y), Combine(ambient.Z, sun.Z));
            return combined + iblSpecular;
        }
        return iblDiffuse + p.Clamped * _sunlit * (SunScale * scol) + iblSpecular;
    }

    /// <summary>
    /// <see cref="SkyTerms"/> for a fragment <paramref name="depth"/> metres under its region's water (ADR 0087): the sun's refracted direction and beam
    /// factor, the sun's leg on the sunlit colour and the sky's leg on the sky's terms. A body not above the horizon sends no
    /// direct light under water.
    /// </summary>
    private Vec3 SubmergedTerms(in PbrSample s, Vec3 diffuseColor, Vec3 specularColor, Vec3 n, Vec3 v, double scol, double depth, Vec3 irradiance,
            Vec3 iblDiffuse, Vec3 iblSpecular) {
        var water = _sky.SunUnderWater;
        var p = Terms(diffuseColor, specularColor, s.Roughness, n, v, water?.Direction ?? _sky.Direction);
        double beam = water?.Beam ?? 0;
        var skyLeg = Underwater.SkyLeg(_sky.WaterExtinction, depth);
        var sunLeg = water is { } w ? Underwater.SunLeg(_sky.WaterExtinction, depth, w) : default;
        if (_sky.Path == LightingPath.Classic) {
            var ambient = (irradiance * skyLeg).Map(c => WaterFog.SrgbToLinear(c * SkyLight.ClassicAmbientWeight)) * diffuseColor;
            double contribution = WaterFog.LinearToSrgb(Math.Clamp(Math.Min(Math.Pow(Math.Min(p.NdotL * beam, 1), SkyLight.ClassicSunExponent), scol), 0, 1));
            var sunContribution = (_sunlit * sunLeg).Map(c => WaterFog.SrgbToLinear(contribution * c * SkyLight.ClassicSunWeight) * Math.PI);
            var sun = (sunContribution * ((p.Diffuse + p.Specular) * scol)).Clamp(0, PunctualClamp);
            var combined = new Vec3(Combine(ambient.X, sun.X), Combine(ambient.Y, sun.Y), Combine(ambient.Z, sun.Z));
            return combined + iblSpecular * skyLeg;
        }
        return iblDiffuse * skyLeg + p.Clamped * _sunlit * sunLeg * (SunScale * scol * beam) + iblSpecular * skyLeg;
    }

    /// <summary>Classic mode's recombination: <c>srgb_to_linear(linear_to_srgb(ambient) + linear_to_srgb(sun) * 1.1)</c>.</summary>
    private static double Combine(double ambient, double sun) =>
        WaterFog.SrgbToLinear(Encode(ambient) + Encode(sun) * SkyLight.ClassicFinalScale);

    /// <summary>The viewer's <c>linear_to_srgb</c>, which clamps to 0..1 first.</summary>
    private static double Encode(double linear) => WaterFog.LinearToSrgb(Math.Clamp(double.IsNaN(linear) ? 0 : linear, 0, 1));

    private Vec3 LocalLights(in PbrSample s, Vec3 diffuseColor, Vec3 specularColor, Vec3 position, Vec3 v, PbrLightPass pass) {
        if (_lights.Count == 0) return default;
        var n = s.Normal;
        var all = _lights.Lights;
        Vec3 sum = default;
        foreach (int index in _lights.Near(position.X, position.Y)) {
            var light = all[index];
            var toLight = new Vec3(light.X, light.Y, light.Z) - position;
            double distance = toLight.Length;
            double attenuation = light.Attenuation(distance);
            if (!(attenuation > 0)) continue;
            // A point at the light's own position is lit head-on.
            var l = distance < 1e-9 ? n : toLight * (1 / distance);
            Vec3 term;
            if (pass == PbrLightPass.Forward) {
                double spot = light.Projector is Projector cone ? Math.Max(-cone.Forward.Dot(l), 0) : 1;
                term = light.Color * (spot * spot * attenuation * ForwardLightScale) * Terms(diffuseColor, specularColor, s.Roughness, n, v, l).Clamped;
            }
            else if (light.Projector is Projector projector) term = ProjectorTerm(projector, light, attenuation, s, diffuseColor, specularColor, position, v);
            else term = light.Color * (attenuation * DeferredLightScale) * Terms(diffuseColor, specularColor, s.Roughness, n, v, l).Clamped;
            sum += new Vec3(Floor(term.X), Floor(term.Y), Floor(term.Z));
        }
        return sum * _sky.LightScale;
    }

    /// <summary>The deferred projector's PBR branch (<c>spotLightF.glsl</c> 146-187) for one light; see the class remarks.</summary>
    private Vec3 ProjectorTerm(Projector projector, SceneLight light, double attenuation, in PbrSample s, Vec3 diffuseColor, Vec3 specularColor,
            Vec3 position, Vec3 v) {
        if (!projector.TryProject(position, out double u, out double t)) return default;
        var toOrigin = projector.Origin - position;
        double length = toOrigin.Length;
        if (!(length > 0)) return default;
        var n = s.Normal;
        var l = toOrigin * (1 / length);
        var texture = projector.Texture ?? ProjectorTexture.Grey;
        double facing = Math.Clamp(n.Dot(l), HalfVectorFloor, 1);
        double ambianceShare = (facing * 0.5 + 0.5) * projector.Ambiance;
        var p = Terms(diffuseColor, specularColor, s.Roughness, n, v, l);
        var shaded = p.Clamped;

        double blur = projector.Blur((position - projector.Centre).Dot(projector.Forward));
        var (srgb, alpha) = texture.Sample(u, t, blur * texture.MipCount);
        double fade = Projector.EdgeFade(u, t, blur);
        double visibility = projector.Shadow?.Visibility(position, n) ?? 1;
        var diffuse = Linear(srgb) * (alpha * fade * fade) * light.Color * (attenuation * DeferredLightScale * visibility) * shaded;

        double amount = (ambianceShare + projector.Ambiance + (p.NdotL * p.NdotL * 0.5 + 0.5) * projector.Ambiance) * attenuation;
        amount = Math.Min(amount, 1);
        var (ambientSrgb, ambientAlpha) = texture.Sample(u, t, texture.MipCount);
        double radial = Projector.RadialFade(u, t);
        var ambiance = Linear(ambientSrgb) * (ambientAlpha * radial * radial * amount * DeferredLightScale) * light.Color * shaded;
        return diffuse + ambiance;
    }

    private static Vec3 Linear(Vec3 srgb) => srgb.Map(WaterFog.SrgbToLinear);

    private static PbrSample Sanitize(in PbrSample s) => new(
        new Vec3(Clamp01(s.Base.X), Clamp01(s.Base.Y), Clamp01(s.Base.Z)), Clamp01(s.Metallic), Clamp01(s.Roughness), Clamp01(s.Occlusion),
        new Vec3(Floor(s.Emissive.X), Floor(s.Emissive.Y), Floor(s.Emissive.Z)), Unit(s.Normal, SurfacePoint.Up));

    private static double Clamp01(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);

    private static Vec3 Unit(Vec3 vector, Vec3 fallback) {
        double length = vector.Length;
        return length > 1e-12 && double.IsFinite(length) ? vector * (1 / length) : fallback;
    }
}
