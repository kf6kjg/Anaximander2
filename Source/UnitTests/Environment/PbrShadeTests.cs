using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using NUnit.Framework;

namespace UnitTests.Eep;

/// <summary>
/// The shading core (ADR 0083 amendment) against an independent write-out of the viewer's PBR chain (Firestorm <c>f73fec741f</c>,
/// read, not copied), as <see cref="LightingPathTests"/> checks the legacy chain. The oracle below is written from the shaders, not from the
/// map's code: the sky terms from the frame's fields, <c>calcDiffuseSpecular</c>, <c>pbrPunctual</c>, <c>pbrIbl</c>, the split-sum table
/// (its own Hammersley write-out of <c>genbrdflutF.glsl</c>, read bilinearly), <c>pbrBaseLight</c> with its classic branch, the deferred and
/// forward local lights and the display. It takes from the map only what other records already verify: the sky colour the water reflects
/// (<see cref="SkyRadiance"/>, E7), the projector's frustum, blur and texels (ADR 0047) and the legacy distance attenuation (ADR 0034).
/// Agreement is required within 1/255 per channel after the display.
/// </summary>
[TestFixture]
public class PbrShadeTests {
    private const double Tolerance = 1.0 / 255;
    private static readonly Vec3 Up = new(0, 0, 1);

    // ---- The oracle ------------------------------------------------------------------------------------------------------------------

    private static double S2L(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    private static double L2S(double c) { c = Math.Clamp(c, 0, 1); return c < 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 0.41666666666666667) - 0.055; }
    private static Vec3 S2L(Vec3 c) => new(S2L(c.X), S2L(c.Y), S2L(c.Z));
    private static Vec3 L2S(Vec3 c) => new(L2S(c.X), L2S(c.Y), L2S(c.Z));
    private static Vec3 V(double s) => new(s, s, s);
    private static Vec3 Clamp(Vec3 c, double lo, double hi) => new(Math.Clamp(c.X, lo, hi), Math.Clamp(c.Y, lo, hi), Math.Clamp(c.Z, lo, hi));
    private static Vec3 Norm(Vec3 v) => v * (1 / v.Length);
    private static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    /// <summary>The oracle's view of one frame: atmosphericsFuncs.glsl's sunlit and amblit, the sky stand-in, the path.</summary>
    private sealed class Sky {
        internal readonly EnvironmentFrame Frame;
        internal readonly bool Classic, Hdr;
        internal readonly Vec3 L, Sunlit;
        private readonly SkyRadiance _radiance;
        internal readonly Vec3 Mean;

        internal Sky(EnvironmentFrame f) {
            Frame = f;
            Classic = !f.ProbePresent;
            Hdr = f.ProbePresent && f.ProbeAmbiance > 0;
            L = f.LightDirection;
            var c = f.SunlightColor;
            double max = Math.Max(c.X, Math.Max(c.Y, c.Z));
            if (max > 1) c = c * (1 / max);
            c = Clamp(c, 0, 1);
            if (!f.SunUp && !f.MoonUp) c = default;
            double z = Math.Max(L.Z, 1e-6);
            double Body(double col, double blue) => col * Math.Exp(-(blue + 0.25 * f.HazeDensity) * f.DensityMultiplier * f.MaxY / z);
            var body = new Vec3(Body(c.X, f.BlueDensity.X), Body(c.Y, f.BlueDensity.Y), Body(c.Z, f.BlueDensity.Z));
            // softenLightF.glsl 159-160: classic mode keeps sunlit in its sRGB-like scale and multiplies it by 1.35.
            Sunlit = Classic ? body * 1.35 : S2L(body);
            _radiance = new SkyRadiance(f);
            // The cosine-weighted mean over the upper hemisphere, by its own quadrature: (1/pi) sum L cos(theta) sin(theta) dtheta dphi.
            const int T = 48, P = 96;
            Vec3 sum = default;
            double dt = Math.PI / 2 / T, dp = 2 * Math.PI / P;
            for (int i = 0; i < T; ++i) {
                double theta = (i + 0.5) * dt;
                for (int j = 0; j < P; ++j) {
                    double phi = (j + 0.5) * dp;
                    var d = new Vec3(Math.Sin(theta) * Math.Cos(phi), Math.Sin(theta) * Math.Sin(phi), Math.Cos(theta));
                    sum += _radiance.Linear(d) * (Math.Cos(theta) * Math.Sin(theta) * dt * dp);
                }
            }
            Mean = sum * (1 / Math.PI);
        }

        /// <summary>calcAtmosphericVarsLinear's amblit (atmosphericsFuncs.glsl 110-164).</summary>
        internal Vec3 Amblit(Vec3 n) {
            var f = Frame;
            double half = 0.5 * Math.Min(Math.Abs(n.Dot(L)), 1), facing = 1 - half * half;
            double Amb(double a) => Math.Pow(a + (1 - a) * f.CloudShadow * 0.5, 0.9) * 0.57 * facing;
            var amb = new Vec3(Amb(f.Ambient.X), Amb(f.Ambient.Y), Amb(f.Ambient.Z));
            if (Classic) return amb;
            var lin = S2L(amb);
            return V(lin.X * 0.2126 + lin.Y * 0.7152 + lin.Z * 0.0722);
        }

        /// <summary>A probe stand-in: the sky along r, mixed toward the hemisphere mean by the roughness.</summary>
        internal Vec3 Radiance(Vec3 r, double roughness) {
            var sky = _radiance.Linear(r);
            return sky * (1 - roughness) + Mean * roughness;
        }

        /// <summary>The display (postDeferredTonemap.glsl): the legacy path's clamp, linear_to_srgb and legacy gamma, or the HDR path's ACES mix.</summary>
        internal Vec3 Display(Vec3 c) {
            if (Hdr) {
                static double Fit(double x) => (x * (x + 0.0245786) - 0.000090537) / (x * (0.983729 * x + 0.4329510) + 0.238081);
                double r = 0.59719 * c.X + 0.35458 * c.Y + 0.04823 * c.Z, g = 0.07600 * c.X + 0.90834 * c.Y + 0.01566 * c.Z,
                    b = 0.02840 * c.X + 0.13383 * c.Y + 0.83777 * c.Z;
                r = Fit(r); g = Fit(g); b = Fit(b);
                var aces = Clamp(new Vec3(1.60475 * r - 0.53108 * g - 0.07367 * b, -0.10208 * r + 1.10813 * g - 0.00605 * b,
                    -0.00327 * r - 0.07276 * g + 1.07602 * b), 0, 1);
                return L2S(Clamp(c + (aces - c) * 0.7, 0, 1));
            }
            double gamma = Frame.Gamma;
            double G(double x) => gamma == 1 ? x : Math.Clamp(1 - Math.Pow(1 - x, gamma), 0, 1);
            var s = L2S(Clamp(c, 0, 1));
            return new Vec3(G(s.X), G(s.Y), G(s.Z));
        }
    }

    /// <summary>genbrdflutF.glsl's BRDF at a texel centre, written with its vectors and tangent frame; memoized.</summary>
    private static readonly Dictionary<(int, int), (double A, double B)> LutTexels = new();

    private static (double A, double B) LutTexel(int i, int j) {
        lock (LutTexels) if (LutTexels.TryGetValue((i, j), out var known)) return known;
        double nov = (i + 0.5) / 512, roughness = 1 - (j + 0.5) / 512;
        var value = Brdf(nov, roughness, 1024, phase: 0);
        lock (LutTexels) LutTexels[(i, j)] = value;
        return value;
    }

    private static (double A, double B) Brdf(double nov, double roughness, int samples, double phase) {
        var n = new Vec3(0, 0, 1);
        var v = new Vec3(Math.Sqrt(1 - nov * nov), 0, nov);
        double a = 0, b = 0;
        for (uint i = 0; i < samples; ++i) {
            // Hammersley: (i / N, the bits of i reversed).
            uint bits = 0, x = i;
            for (int k = 0; k < 32; ++k) { bits = (bits << 1) | (x & 1); x >>= 1; }
            double xi1 = (double)i / samples, xi2 = bits / 4294967296.0;
            double alpha = roughness * roughness;
            double phi = 2 * Math.PI * xi1 + phase;
            double cosTheta = Math.Sqrt((1 - xi2) / (1 + (alpha * alpha - 1) * xi2));
            double sinTheta = Math.Sqrt(1 - cosTheta * cosTheta);
            var hLocal = new Vec3(sinTheta * Math.Cos(phi), sinTheta * Math.Sin(phi), cosTheta);
            var upAxis = Math.Abs(n.Z) < 0.999 ? new Vec3(0, 0, 1) : new Vec3(1, 0, 0);
            var tx = Norm(Cross(upAxis, n));
            var ty = Norm(Cross(n, tx));
            var h = Norm(tx * hLocal.X + ty * hLocal.Y + n * hLocal.Z);
            var l = h * (2 * v.Dot(h)) - v;
            double nl = Math.Max(n.Dot(l), 0), nv = Math.Max(n.Dot(v), 0), vh = Math.Max(v.Dot(h), 0), nh = Math.Max(h.Dot(n), 0);
            if (nl > 0) {
                double kk = roughness * roughness / 2;
                double gg = nl / (nl * (1 - kk) + kk) * (nv / (nv * (1 - kk) + kk));
                double gVis = gg * vh / (nh * nv);
                double fc = Math.Pow(1 - vh, 5);
                a += (1 - fc) * gVis;
                b += fc * gVis;
            }
        }
        return (a / samples, b / samples);
    }

    /// <summary>The viewer's bilinear read of the 512 x 512 table at (n.v, gloss), edge texels repeated (mirrored addressing within 0..1).</summary>
    private static (double A, double B) Lut(double nov, double gloss) {
        double x = Math.Clamp(nov * 512 - 0.5, 0, 511), y = Math.Clamp(gloss * 512 - 0.5, 0, 511);
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        int x1 = Math.Min(x0 + 1, 511), y1 = Math.Min(y0 + 1, 511);
        double fx = x - x0, fy = y - y0;
        var p = LutTexel(x0, y0); var q = LutTexel(x1, y0); var r = LutTexel(x0, y1); var s = LutTexel(x1, y1);
        double Mix(double c00, double c10, double c01, double c11) => (c00 * (1 - fx) + c10 * fx) * (1 - fy) + (c01 * (1 - fx) + c11 * fx) * fy;
        return (Mix(p.A, q.A, r.A, s.A), Mix(p.B, q.B, r.B, s.B));
    }

    /// <summary>pbrPunctual (deferredUtil.glsl 457-519).</summary>
    private static (double Nl, Vec3 Diff, Vec3 Spec) Punctual(Vec3 diffuseColor, Vec3 specularColor, double perceptualRoughness, Vec3 n, Vec3 v, Vec3 l) {
        perceptualRoughness = Math.Max(perceptualRoughness, 8.0 / 255.0);
        double alphaRoughness = perceptualRoughness * perceptualRoughness;
        double reflectance = Math.Max(Math.Max(specularColor.X, specularColor.Y), specularColor.Z);
        double reflectance90 = Math.Clamp(reflectance * 25.0, 0.0, 1.0);
        var r0 = specularColor;
        var r90 = V(reflectance90);
        // With no body up the map's light points straight down (the viewer's would be the moon's direction, with no light either way): a view
        // straight down then has no half vector, which the map takes as the normal.
        var h = (l + v).Length < 1e-12 ? n : Norm(l + v);
        double NdotL = Math.Clamp(n.Dot(l), 0.001, 1.0);
        double NdotV = Math.Clamp(Math.Abs(n.Dot(v)), 0.001, 1.0);
        double NdotH = Math.Clamp(n.Dot(h), 0.0, 1.0);
        double VdotH = Math.Clamp(v.Dot(h), 0.0, 1.0);
        var F = r0 + (r90 - r0) * Math.Pow(Math.Clamp(1.0 - VdotH, 0.0, 1.0), 5.0);
        double r = alphaRoughness;
        double attenuationL = 2.0 * NdotL / (NdotL + Math.Sqrt(r * r + (1.0 - r * r) * (NdotL * NdotL)));
        double attenuationV = 2.0 * NdotV / (NdotV + Math.Sqrt(r * r + (1.0 - r * r) * (NdotV * NdotV)));
        double G = attenuationL * attenuationV;
        double roughnessSq = alphaRoughness * alphaRoughness;
        double f = (NdotH * roughnessSq - NdotH) * NdotH + 1.0;
        double D = roughnessSq / (Math.PI * f * f);
        var diffuseContrib = (V(1) - F) * (diffuseColor * (1 / Math.PI));
        var specContrib = F * (G * D / (4.0 * NdotL * NdotV));
        return (NdotL, diffuseContrib, specContrib);
    }

    private static Vec3 ClampedPunctual((double Nl, Vec3 Diff, Vec3 Spec) p) => Clamp((p.Diff + p.Spec) * p.Nl, 0, 10);

    /// <summary>calcDiffuseSpecular (565-571).</summary>
    private static (Vec3 Diffuse, Vec3 Specular) DiffSpec(Vec3 baseColor, double metallic) {
        var f0 = V(0.04);
        var diffuseColor = baseColor * (V(1) - f0);
        diffuseColor = diffuseColor * (1.0 - metallic);
        return (diffuseColor, f0 * (1 - metallic) + baseColor * metallic);
    }

    /// <summary>softenLightF.glsl's PBR branch through pbrBaseLight (573-623), final_scale and clampHDRRange; no local lights.</summary>
    private static Vec3 Soften(Sky sky, PbrSample s, Vec3 n, Vec3 v, double scol, bool forward = false, Vec3 lights = default) {
        var (diffuseColor, specularColor) = DiffSpec(s.Base, s.Metallic);
        var amblit = sky.Amblit(n);
        var irradiance = amblit;
        var refl = Norm(n * (2 * n.Dot(v)) - v);  // reflect(pos, n) with pos = -v
        var radiance = sky.Radiance(refl, s.Roughness);
        double NdotV = Math.Clamp(Math.Abs(n.Dot(v)), 0.001, 1.0);
        var brdf = Lut(Math.Clamp(NdotV, 0, 1), 1.0 - s.Roughness);
        var iblDiff = irradiance * diffuseColor * s.Occlusion;
        var iblSpec = radiance * (specularColor * brdf.A + V(brdf.B)) * s.Occlusion;
        var color = iblDiff;
        var p = Punctual(diffuseColor, specularColor, s.Roughness, n, v, Norm(sky.L));
        if (sky.Classic) {
            irradiance = S2L(irradiance * 0.9);
            double da = Math.Pow(p.Nl, 1.2);
            var sunContrib = V(Math.Min(da, scol));
            sunContrib = S2L(L2S(sunContrib) * sky.Sunlit * 0.7) * Math.PI;
            var finalAmbient = irradiance * diffuseColor;
            var finalSun = Clamp(sunContrib * ((p.Diff + p.Spec) * scol), 0, 10);
            color = S2L(L2S(finalAmbient) + L2S(finalSun) * 1.1);
        }
        else color += Clamp((p.Diff + p.Spec) * p.Nl, 0, 10) * sky.Sunlit * 3.0 * scol;
        color += iblSpec;
        color += s.Emissive;
        double finalScale = sky.Classic ? 1.1 : 1;
        if (forward) {
            var c = (color + lights) * finalScale;
            return new Vec3(Math.Max(c.X, 0), Math.Max(c.Y, 0), Math.Max(c.Z, 0));
        }
        return Clamp(color * finalScale, 0, 11.2) + lights;
    }

    /// <summary>pointLightF.glsl / multiPointLightF.glsl, PBR branch: 3.25, 0.9 in classic mode.</summary>
    private static Vec3 DeferredPoint(Sky sky, PbrSample s, Vec3 p, Vec3 n, Vec3 v, SceneLight light) {
        var (diffuseColor, specularColor) = DiffSpec(s.Base, s.Metallic);
        var lv = new Vec3(light.X, light.Y, light.Z) - p;
        double lightDist = lv.Length;
        if (lightDist >= light.Size) return default;
        double distAtten = light.Attenuation(lightDist);
        var intensity = light.Color * (distAtten * 3.25);
        var punc = Punctual(diffuseColor, specularColor, s.Roughness, n, v, Norm(lv));
        var c = intensity * ClampedPunctual(punc);
        c = new Vec3(Math.Max(c.X, 0), Math.Max(c.Y, 0), Math.Max(c.Z, 0));
        return c * (sky.Classic ? 0.9 : 1);
    }

    /// <summary>spotLightF.glsl, PBR branch (146-187).</summary>
    private static Vec3 DeferredProjector(Sky sky, PbrSample s, Vec3 pos, Vec3 n, Vec3 v, SceneLight light) {
        var proj = light.Projector;
        var (diffuseColor, specularColor) = DiffSpec(s.Base, s.Metallic);
        double dist = (new Vec3(light.X, light.Y, light.Z) - pos).Length;
        double distAtten = light.Attenuation(dist);
        if (distAtten <= 0) return default;
        if (!proj.TryProject(pos, out double u, out double t)) return default;
        var lv = proj.Origin - pos;
        var l = Norm(lv);
        double nl = Math.Clamp(n.Dot(l), 0.000001, 1.0);  // calcHalfVectors
        var texture = proj.Texture ?? ProjectorTexture.Grey;
        double shadow = proj.Shadow?.Visibility(pos, n) ?? 1;
        Vec3 finalColor = default;
        double lit = 0.0, ambDa = 0.0;
        if (nl > 0.0) {
            ambDa += (nl * 0.5 + 0.5) * proj.Ambiance;
            // getProjectedLightDiffuseColor: colour * texel * texel alpha, the texel faded toward the border (rgb and alpha alike).
            double lDist = (pos - proj.Centre).Dot(proj.Forward);
            double diff = Math.Clamp((lDist - proj.Focus) / proj.Range, 0, 1);
            double lod = diff * texture.MipCount;
            var (srgb, alpha) = texture.Sample(u, t, lod);
            double fade = Projector.EdgeFade(u, t, diff);
            var dlit = light.Color * S2L(srgb) * fade * (alpha * fade);
            var intensity = dlit * (distAtten * 3.25 * shadow);
            var punc = Punctual(diffuseColor, specularColor, s.Roughness, n, v, Norm(lv));
            nl = punc.Nl;
            finalColor += intensity * ClampedPunctual(punc);
        }
        // getProjectedLightAmbiance, the coarsest texel faded radially (rgb and alpha alike), times 3.25.
        var (ambSrgb, ambAlpha) = texture.Sample(u, t, texture.MipCount);
        double radial = Projector.RadialFade(u, t);
        var ambRgb = S2L(ambSrgb) * radial * (ambAlpha * radial);
        ambDa += proj.Ambiance;
        ambDa += (nl * nl * 0.5 + 0.5) * proj.Ambiance;
        ambDa *= distAtten * 1.0;
        ambDa = Math.Min(ambDa, 1.0 - lit);
        var amb = light.Color * ambRgb * (ambDa * 3.25);
        var punc2 = Punctual(diffuseColor, specularColor, s.Roughness, n, v, Norm(lv));
        finalColor += amb * ClampedPunctual(punc2);
        finalColor = new Vec3(Math.Max(finalColor.X, 0), Math.Max(finalColor.Y, 0), Math.Max(finalColor.Z, 0));
        return finalColor * (sky.Classic ? 0.9 : 1);
    }

    /// <summary>pbrCalcPointLightOrSpotLight (deferredUtil.glsl 521-563) as pbralphaF.glsl calls it.</summary>
    private static Vec3 ForwardLight(Sky sky, PbrSample s, Vec3 p, Vec3 n, Vec3 v, SceneLight light) {
        var (diffuseColor, specularColor) = DiffSpec(s.Base, s.Metallic);
        var lv = new Vec3(light.X, light.Y, light.Z) - p;
        double lightDist = lv.Length;
        double dist = lightDist / light.Size;
        Vec3 color = default;
        if (dist <= 1.0) {
            lv = lv * (1 / lightDist);
            double falloff = light.Falloff;
            double distAtten = 1.0 - Math.Clamp((dist + falloff) / (1.0 + falloff), 0.0, 1.0);
            distAtten *= distAtten;
            distAtten *= 2.0;
            double isPoint = light.Projector == null ? 1 : 0;
            var ld = light.Projector?.Forward ?? default;
            double spot = Math.Max((ld * -1).Dot(lv), isPoint);
            var intensity = light.Color * (spot * spot * distAtten * 3.0);
            var punc = Punctual(diffuseColor, specularColor, s.Roughness, n, v, lv);
            color = intensity * ClampedPunctual(punc);
        }
        return color * (sky.Classic ? 0.9 : 1);
    }

    private static Vec3 Oracle(Sky sky, PbrSample s, Vec3 v, double scol, Vec3 position = default, IReadOnlyList<SceneLight> lights = null,
            PbrLightPass pass = PbrLightPass.Deferred) {
        var n = Norm(s.Normal);
        v = Norm(v);
        Vec3 sum = default;
        foreach (var light in lights ?? Array.Empty<SceneLight>()) {
            sum += pass == PbrLightPass.Forward ? ForwardLight(sky, s, position, n, v, light)
                : light.Projector != null ? DeferredProjector(sky, s, position, n, v, light) : DeferredPoint(sky, s, position, n, v, light);
        }
        return Soften(sky, s, n, v, scol, pass == PbrLightPass.Forward, sum);
    }

    private static Vec3 Shown(PbrShade shade, EnvironmentFrame frame, Vec3 linear) =>
        shade.Path == LightingPath.Hdr ? DisplayTransform.DisplayHdr(linear)
            : new Vec3(DisplayTransform.Display(linear.X, frame.Gamma), DisplayTransform.Display(linear.Y, frame.Gamma), DisplayTransform.Display(linear.Z, frame.Gamma));

    private static double Worst(Vec3 a, Vec3 b) => Math.Max(Math.Abs(a.X - b.X), Math.Max(Math.Abs(a.Y - b.Y), Math.Abs(a.Z - b.Z)));

    // ---- Frames and samples ---------------------------------------------------------------------------------------------------------

    private static EnvironmentFrame Classic(Func<SkySettings, SkySettings> edit = null) =>
        TestFrames.Fixed(s => (edit?.Invoke(s) ?? s) with { ProbePresent = false, ProbeAmbiance = 0 });

    private static IEnumerable<(string Name, EnvironmentFrame Frame)> Frames() {
        yield return ("default (legacy)", EnvironmentFrame.Default);
        yield return ("legacy, sun 8", TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(8) }));
        yield return ("legacy, sun 35 north-west", TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(35, 135) }));
        yield return ("legacy, sun 75", TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(75) }));
        yield return ("legacy, moonlit", TestFrames.Moonlit());
        yield return ("legacy, hot gamma 1.4", TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(20), SunlightColor = new Vec3(2.4, 1.2, 0.3),
            Ambient = new Vec3(1.2, 0.8, 0.3), Gamma = 1.4 }));
        yield return ("classic", Classic());
        yield return ("classic, sun 12 coloured", Classic(s => s with { SunRotation = TestFrames.Sun(12), SunlightColor = new Vec3(2.4, 1.2, 0.3),
            Ambient = new Vec3(3, 2, 0.1) }));
        yield return ("classic, cloudy 40/120", Classic(s => s with { SunRotation = TestFrames.Body(40, 120), CloudShadow = 1, Ambient = new Vec3(0.1, 0.2, 0.5) }));
        yield return ("hdr 0.5", TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 }));
        yield return ("hdr 1, gamma 2.25, sun 25", TestFrames.Fixed(s => s with { ProbeAmbiance = 1, Gamma = 2.25, SunRotation = TestFrames.Body(25, 60) }));
    }

    private static Vec3 Srgb(byte r, byte g, byte b) => new(S2L(r / 255d), S2L(g / 255d), S2L(b / 255d));

    /// <summary>Hand-picked samples: base colours, metallic, roughness, occlusion, emissive and normals.</summary>
    private static IEnumerable<(string Name, PbrSample Sample)> NamedSamples() {
        var tilted = Norm(new Vec3(0.3, 0.2, 0.93));
        var steep = Norm(new Vec3(0.9, 0, 0.44));
        var away = Norm(new Vec3(-0.7, -0.1, 0.71));
        var blue = Srgb(51, 153, 230);
        yield return ("white dielectric rough", PbrSample.Plain(V(1), 0, 1, Up));
        yield return ("grey dielectric 0.5", PbrSample.Plain(Srgb(128, 128, 128), 0, 0.5, Up));
        yield return ("blue metal 0.8/0.3 (the lab panel)", PbrSample.Plain(new Vec3(0.2, 0.6, 0.9), 0.8, 0.3, Up));
        yield return ("chrome mirror", PbrSample.Plain(V(0.95), 1, 0, Up));
        yield return ("gold 0.2", PbrSample.Plain(new Vec3(1, 0.77, 0.34), 1, 0.2, tilted));
        yield return ("black dielectric polished", PbrSample.Plain(V(0), 0, 0.05, Up));
        yield return ("red half metal, occluded", new PbrSample(Srgb(200, 30, 20), 0.5, 0.6, 0.4, default, steep));
        yield return ("emissive orange", new PbrSample(Srgb(40, 40, 40), 0, 0.7, 1, new Vec3(0.8, 0.3, 0), Up));
        yield return ("emissive bright", new PbrSample(blue, 0.2, 0.4, 0.8, new Vec3(2, 2, 2), tilted));
        yield return ("rough metal facing away", PbrSample.Plain(Srgb(180, 180, 190), 1, 0.9, away));
        yield return ("wall facing the sun's side", PbrSample.Plain(Srgb(150, 120, 90), 0, 0.8, new Vec3(1, 0, 0)));
        yield return ("downward face", PbrSample.Plain(Srgb(150, 120, 90), 0.3, 0.5, new Vec3(0, 0, -1)));
    }

    // ---- Tests ------------------------------------------------------------------------------------------------------------------------

    [Test]
    public void GoldenVectorsAgreeWithTheViewerChain() {
        double worst = 0;
        string worstAt = null;
        int count = 0;
        var rng = new Random(83);
        foreach (var (frameName, frame) in Frames()) {
            var shade = new PbrShade(frame, coneAveraged: false);
            var sky = new Sky(frame);
            Assert.That(shade.Path, Is.EqualTo(frame.Path));
            var vectors = new List<(string, PbrSample, Vec3, double)>();
            foreach (var (name, sample) in NamedSamples())
                foreach (double lit in new[] { 1, 0.4, 0 }) {
                    vectors.Add(($"{name}, view down, lit {lit}", sample, Up, lit));
                    vectors.Add(($"{name}, view head-on, lit {lit}", sample, sample.Normal, lit));
                }
            for (int i = 0; i < 150; ++i) {
                var n = Norm(new Vec3(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 1.3 - 0.3));
                var baseColor = Srgb((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
                double metallic = i % 5 == 0 ? 1 : i % 7 == 0 ? 0 : rng.NextDouble();
                double roughness = i % 11 == 0 ? 0 : i % 13 == 0 ? 1 : rng.NextDouble();
                var emissive = i % 4 == 0 ? new Vec3(rng.NextDouble(), rng.NextDouble(), rng.NextDouble()) * 0.5 : default;
                var view = i % 3 == 0 ? Up : i % 3 == 1 ? n : Norm(new Vec3(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, 1));
                vectors.Add(($"random {i}", new PbrSample(baseColor, metallic, roughness, 0.3 + 0.7 * rng.NextDouble(), emissive, n), view, rng.NextDouble()));
            }
            foreach (var (name, sample, view, lit) in vectors) {
                var got = Shown(shade, frame, shade.ShadeLinear(sample, view, lit));
                var want = sky.Display(Oracle(sky, sample, view, lit));
                double d = Worst(got, want);
                ++count;
                if (d > worst) { worst = d; worstAt = $"{frameName}: {name}"; }
                Assert.That(d, Is.LessThanOrEqualTo(Tolerance), $"{frameName}: {name}: map {got}, viewer chain {want}");
            }
        }
        TestContext.Out.WriteLine($"{count} sky vectors; largest disagreement after the display {worst * 255:F4}/255 at {worstAt}");
    }

    [Test]
    public void TheSkyPartFollowsTheViewersTermsWhereTheyAreKnown() {
        // Flat white dielectric, roughness 1, straight down, at the default sky: the IBL diffuse is amblit * 0.96, the sun term the punctual
        // diffuse (n.l (1 - F) 0.96 / pi) times sunlit * 3, and the specular IBL the sky mean times (0.04 A + B) at (1, 0).
        var frame = EnvironmentFrame.Default;
        var shade = new PbrShade(frame, coneAveraged: false);
        var sample = PbrSample.Plain(V(1), 0, 1, Up);
        var got = shade.ShadeLinear(sample, Up, 1);
        var sky = new SkyLight(frame);
        double amb = sky.AmbientIrradiance(Up);
        var (diffuse, specular) = PbrShade.DiffuseSpecular(V(1), 0);
        Assert.That(diffuse.X, Is.EqualTo(0.96).Within(1e-12));
        Assert.That(specular.X, Is.EqualTo(0.04).Within(1e-12));
        var p = PbrShade.PunctualTerms(diffuse, specular, 1, Up, Up, sky.Direction);
        var (a, b) = PbrBrdfTable.Lookup(1, 1);
        var want = V(amb * 0.96) + p.Clamped * sky.Direct * 3 + shade.SkyMean * (0.04 * a + b);
        Assert.That(Worst(got, want), Is.LessThan(1e-12));
        // The sun term is shadowLit, not min(n.l, shadowLit): a quarter-lit flat roof gets a quarter of the sun term, whatever n.l is.
        var quarter = shade.ShadeLinear(sample, Up, 0.25);
        var none = shade.ShadeLinear(sample, Up, 0);
        Assert.That(Worst(quarter - none, (got - none) * 0.25), Is.LessThan(1e-12));
        // Emissive is added unchanged on the legacy path (no fullbright or glow exemption) and times 1.1 in classic mode.
        var glowing = sample with { Emissive = new Vec3(0.3, 0.2, 0.1) };
        Assert.That(Worst(shade.ShadeLinear(glowing, Up, 1) - got, new Vec3(0.3, 0.2, 0.1)), Is.LessThan(1e-12));
        var classic = new PbrShade(Classic(), coneAveraged: false);
        Assert.That(Worst(classic.ShadeLinear(glowing, Up, 1) - classic.ShadeLinear(sample, Up, 1), new Vec3(0.33, 0.22, 0.11)), Is.LessThan(1e-12));
        // The stand-in: roughness 0 is the sky along the reflected ray, 1 the hemisphere mean.
        var radiance = new SkyRadiance(frame);
        var r = Norm(new Vec3(0.3, -0.2, 0.8));
        Assert.That(Worst(shade.SkyStandIn(r, 0), radiance.Linear(r)), Is.LessThan(1e-15));
        Assert.That(Worst(shade.SkyStandIn(r, 1), shade.SkyMean), Is.LessThan(1e-15));
        Assert.That(Worst(shade.SkyStandIn(r, 0.25), radiance.Linear(r) * 0.75 + shade.SkyMean * 0.25), Is.LessThan(1e-12));
        // The mean agrees with the oracle's own quadrature.
        Assert.That(Worst(shade.SkyMean, new Sky(frame).Mean), Is.LessThan(2e-3));
    }

    private sealed class HalfShadow : IProjectorShadow {
        public double Visibility(Vec3 point, Vec3 normal) => 0.5;
    }

    private static IEnumerable<(string Name, EnvironmentFrame Frame)> NightFrames() {
        yield return ("legacy moonlit", TestFrames.Moonlit());
        yield return ("legacy pitch black", TestFrames.PitchBlack());
        yield return ("classic night", Classic(s => s with { SunRotation = TestFrames.Sun(-40), MoonRotation = TestFrames.Sun(30), Ambient = new Vec3(0.05, 0.05, 0.1),
            CloudShadow = 0 }));
        yield return ("hdr day", TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 }));
    }

    [Test]
    public void LocalLightsFollowTheViewersPbrBranches() {
        // A point light at (100, 100, 26), reach 22.5 m; a projector at (120, 100, 30) looking straight down with a 1.2 rad cone, focus 2,
        // ambiance 0.6, reach 30 m (grey image, the viewer's default for a texture that is not loaded); a second one with a half shadow.
        var point = new SceneLight(100, 100, 26, new Vec3(1, 0.8, 0.6) * 1.5, 22.5, 0.25);
        var image = new LightImageParams(Guid.Parse("00000000-0000-4000-8000-0000000000aa"), 1.2f, 2f, 0.6f);
        var projector = Projector.Create(new Vec3(120, 100, 30), new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, -1), new Vec3(0.5, 0.5, 0.5), image, 30);
        var spot = new SceneLight(120, 100, 30, new Vec3(0.6, 0.7, 1) * 2, 30, 0.1, projector);
        var shadowed = new SceneLight(140, 100, 30, new Vec3(1, 0.3, 0.3), 30, 0.1,
            Projector.Create(new Vec3(140, 100, 30), new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, -1), new Vec3(0.5, 0.5, 0.5), image, 30)
                .WithShadow(new HalfShadow()));
        Assert.That(projector, Is.Not.Null);
        var lights = SceneLights.Create(new[] { point, spot, shadowed });
        Assert.That(lights.Count, Is.EqualTo(3));
        double worst = 0;
        int count = 0;
        var rng = new Random(47);
        foreach (var (frameName, frame) in NightFrames()) {
            var shade = new PbrShade(frame, lights, coneAveraged: false);
            var unlit = new PbrShade(frame, coneAveraged: false);
            var sky = new Sky(frame);
            foreach (var pass in new[] { PbrLightPass.Deferred, PbrLightPass.Forward }) {
                for (int i = 0; i < 120; ++i) {
                    var position = new Vec3(92 + rng.NextDouble() * 56, 88 + rng.NextDouble() * 24, 10 + rng.NextDouble() * 6);
                    var n = i % 3 == 0 ? Up : Norm(new Vec3(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 1.2 - 0.2));
                    var sample = new PbrSample(Srgb((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)), i % 4 == 0 ? 1 : rng.NextDouble(),
                        i % 9 == 0 ? 0 : rng.NextDouble(), 1, default, n);
                    var view = i % 2 == 0 ? Up : n;
                    var got = shade.ShadeLinear(sample, view, 1, position, pass);
                    var want = Oracle(sky, sample, view, 1, position, lights.Lights, pass);
                    double d = Worst(Shown(shade, frame, got), sky.Display(want));
                    worst = Math.Max(worst, d);
                    ++count;
                    Assert.That(d, Is.LessThanOrEqualTo(Tolerance), $"{frameName}, {pass}, vector {i}: map {got}, viewer chain {want}");
                    // The lights only add.
                    var without = unlit.ShadeLinear(sample, view, 1, position, pass);
                    Assert.That(got.X, Is.GreaterThanOrEqualTo(without.X - 1e-12));
                }
            }
        }
        TestContext.Out.WriteLine($"{count} light vectors; largest disagreement after the display {worst * 255:F4}/255");

        // The scales, on a white rough dielectric straight below the point light at night (no ambient, no sun): deferred 3.25, forward 3.
        var black = TestFrames.PitchBlack();
        var onlyPoint = SceneLights.Create(new[] { point });
        var floor = PbrSample.Plain(V(1), 0, 1, Up);
        var below = new Vec3(100, 100, 16);
        var deferred = new PbrShade(black, onlyPoint, coneAveraged: false).ShadeLinear(floor, Up, 1, below, PbrLightPass.Deferred) - new PbrShade(black, coneAveraged: false).ShadeLinear(floor, Up, 1, below);
        var forward = new PbrShade(black, onlyPoint, coneAveraged: false).ShadeLinear(floor, Up, 1, below, PbrLightPass.Forward) - new PbrShade(black, coneAveraged: false).ShadeLinear(floor, Up, 1, below, PbrLightPass.Forward);
        Assert.That(deferred.X / forward.X, Is.EqualTo(3.25 / 3).Within(1e-9));
        Assert.That(deferred.X, Is.GreaterThan(0));
        // The projector's shadow takes away its diffuse term only: with ambiance 0 the half shadow halves it.
        var noAmbiance = new LightImageParams(image.Texture, 1.2f, 2f, 0f);
        Projector Make() => Projector.Create(new Vec3(140, 100, 30), new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, -1), new Vec3(0.5, 0.5, 0.5), noAmbiance, 30);
        var plain = new PbrShade(black, SceneLights.Create(new[] { shadowed with { Projector = Make() } }), coneAveraged: false).ShadeLinear(floor, Up, 1, new Vec3(140, 100, 12));
        var halved = new PbrShade(black, SceneLights.Create(new[] { shadowed with { Projector = Make().WithShadow(new HalfShadow()) } }), coneAveraged: false)
            .ShadeLinear(floor, Up, 1, new Vec3(140, 100, 12));
        Assert.That(plain.X, Is.GreaterThan(0));
        Assert.That(halved.X, Is.EqualTo(plain.X / 2).Within(1e-12));
    }

    [Test]
    public void TheYawAveragedModeIsTheMeanOfThirtyTwoHeadings() {
        var rng = new Random(57);
        double worst = 0;
        foreach (var (frameName, frame) in Frames()) {
            var yaw = new PbrShade(frame, SceneLights.Create(new[] { new SceneLight(100, 100, 20, V(1), 20, 0) }), yawAveraged: true, coneAveraged: false);
            var single = new PbrShade(frame, coneAveraged: false);
            var sky = new Sky(frame);
            for (int i = 0; i < 12; ++i) {
                var n = Norm(new Vec3(rng.NextDouble() * 2 - 1, rng.NextDouble() * 2 - 1, rng.NextDouble() * 1.2 - 0.2));
                var sample = new PbrSample(Srgb((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)), rng.NextDouble(), rng.NextDouble(),
                    0.5 + rng.NextDouble() / 2, i % 3 == 0 ? new Vec3(0.2, 0.1, 0) : default, n);
                double lit = rng.NextDouble();
                Vec3 explicitMean = default, oracleMean = default;
                for (int k = 0; k < 32; ++k) {
                    double angle = 2 * Math.PI * k / 32;
                    var turned = new Vec3(n.X * Math.Cos(angle) - n.Y * Math.Sin(angle), n.X * Math.Sin(angle) + n.Y * Math.Cos(angle), n.Z);
                    explicitMean += single.ShadeLinear(sample with { Normal = turned }, Up, lit) * (1d / 32);
                    oracleMean += Oracle(sky, sample with { Normal = turned }, Up, lit) * (1d / 32);
                }
                // The lights are not used (a sprite turns; its lights would not), so the light at (100, 100, 20) changes nothing at (100, 100, 10).
                var got = yaw.ShadeLinear(sample, Up, lit, new Vec3(100, 100, 10));
                Assert.That(Worst(got, explicitMean), Is.LessThan(1e-12), $"{frameName}, vector {i}");
                double d = Worst(Shown(yaw, frame, got), sky.Display(oracleMean));
                worst = Math.Max(worst, d);
                Assert.That(d, Is.LessThanOrEqualTo(Tolerance), $"{frameName}, vector {i}: against the oracle");
            }
            // A face straight up is the same at every heading; a wall is not, and its average sees every heading's specular.
            var roof = PbrSample.Plain(Srgb(120, 130, 140), 0.7, 0.3, Up);
            Assert.That(Worst(yaw.ShadeLinear(roof, Up, 1), single.ShadeLinear(roof, Up, 1)), Is.LessThan(1e-12));
        }
        TestContext.Out.WriteLine($"yaw averages: largest disagreement with the oracle's 32 headings after the display {worst * 255:F4}/255");
        // At a frame whose sun stands in the east, a mirror wall facing east is brighter than its yaw average, which is brighter than one facing west.
        var east = new PbrShade(TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(30) }), coneAveraged: false);
        var eastYaw = new PbrShade(TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(30) }), yawAveraged: true, coneAveraged: false);
        var wall = PbrSample.Plain(V(0.9), 1, 0.2, Norm(new Vec3(1, 0, 0.6)));
        double facing = east.ShadeLinear(wall, Up, 1).X, averaged = eastYaw.ShadeLinear(wall, Up, 1).X;
        double away = east.ShadeLinear(wall with { Normal = Norm(new Vec3(-1, 0, 0.6)) }, Up, 1).X;
        Assert.That(facing, Is.GreaterThan(averaged));
        Assert.That(averaged, Is.GreaterThan(away));
    }

    /// <summary>The split-sum integral by a dense midpoint rule over the GGX half-vector distribution (u in the CDF, azimuth), not Hammersley.</summary>
    private static (double A, double B) DenseIntegral(double nov, double roughness, int uSteps, int phiSteps) {
        double alpha = roughness * roughness, k = alpha / 2;
        double vx = Math.Sqrt(1 - nov * nov), gv = nov / (nov * (1 - k) + k);
        var cosPhi = new double[phiSteps];
        for (int ip = 0; ip < phiSteps; ++ip) cosPhi[ip] = Math.Cos(2 * Math.PI * (ip + 0.5) / phiSteps);
        var rows = new (double A, double B)[uSteps];
        System.Threading.Tasks.Parallel.For(0, uSteps, iu => {
            double u = (iu + 0.5) / uSteps;
            double cosTheta = Math.Sqrt((1 - u) / (1 + (alpha * alpha - 1) * u)), sinTheta = Math.Sqrt(1 - cosTheta * cosTheta);
            double a = 0, b = 0;
            for (int ip = 0; ip < phiSteps; ++ip) {
                // v = (vx, 0, n.v), h = (sin cos phi, sin sin phi, cos).
                double vh = vx * sinTheta * cosPhi[ip] + nov * cosTheta;
                if (!(vh > 0)) continue;
                double nl = 2 * vh * cosTheta - nov;
                if (!(nl > 0)) continue;
                double gVis = nl / (nl * (1 - k) + k) * gv * vh / (cosTheta * nov);
                double m = 1 - vh, fc = m * m * m * m * m;
                a += (1 - fc) * gVis;
                b += fc * gVis;
            }
            rows[iu] = (a, b);
        });
        double sumA = 0, sumB = 0;
        foreach (var (a, b) in rows) { sumA += a; sumB += b; }
        double cells = (double)uSteps * phiSteps;
        return (sumA / cells, sumB / cells);
    }

    /// <summary>
    /// Compares 64 texels (an 8 x 8 grid: <paramref name="firstI"/> + <paramref name="stepI"/> k along n.v, 32 + 64 k along the gloss) with the dense
    /// integral and the oracle's own write-out of the 1024-point sum; returns the largest |dA| and |dB| against the integral and the largest
    /// change a 0.1 rad azimuth phase makes.
    /// </summary>
    private static (double A, double B, double Phase, string At) CompareTexels(int firstI, int stepI) {
        double worstA = 0, worstB = 0, worstPhase = 0;
        string at = null;
        for (int jj = 0; jj < 8; ++jj)
            for (int ii = 0; ii < 8; ++ii) {
                int i = firstI + stepI * ii, j = 32 + 64 * jj;
                double nov = (i + 0.5) / 512, roughness = 1 - (j + 0.5) / 512;
                var table = PbrBrdfTable.Texel(i, j);
                var dense = DenseIntegral(nov, roughness, 4096, 1024);
                double da = Math.Abs(table.A - dense.A), db = Math.Abs(table.B - dense.B);
                if (Math.Max(da, db) > Math.Max(worstA, worstB)) at = $"n.v {nov:F4}, roughness {roughness:F4}";
                worstA = Math.Max(worstA, da); worstB = Math.Max(worstB, db);
                // The table is the 1024-point Hammersley sum of the definition (the oracle's own vector write-out), and the lookup reads it back.
                var oracle = LutTexel(i, j);
                Assert.That(Math.Abs(table.A - oracle.A) + Math.Abs(table.B - oracle.B), Is.LessThan(1e-9), $"texel ({i}, {j})");
                var looked = PbrBrdfTable.Lookup(nov, roughness);
                Assert.That(Math.Abs(looked.A - table.A) + Math.Abs(looked.B - table.B), Is.LessThan(1e-9), $"texel ({i}, {j})");
                // The viewer's GPU-dependent azimuth phase (at most 0.1 rad).
                var phased = PbrBrdfTable.Integrate(nov, roughness, 0.1);
                worstPhase = Math.Max(worstPhase, Math.Max(Math.Abs(phased.A - table.A), Math.Abs(phased.B - table.B)));
            }
        return (worstA, worstB, worstPhase, at);
    }

    [Test]
    public void TheSplitSumTableAgreesWithAnIndependentIntegration() {
        // 64 texels against a dense midpoint integral (4096 x 1024 cells of the GGX half-vector distribution) within 0.002,
        // at n.v from 0.53 to 0.97 (texels 272 to 496), where a roof seen from above and every 3D texel seen head-on (n.v = 1) are lit.
        var (a, b, phase, at) = CompareTexels(272, 32);
        TestContext.Out.WriteLine($"(A, B) at 64 texels, n.v 0.53 to 0.97, against the integral: largest |dA| {a:F5}, |dB| {b:F5} (at {at}); "
            + $"a 0.1 rad azimuth phase moves them by at most {phase:F5}");
        Assert.That(a, Is.LessThanOrEqualTo(0.002));
        Assert.That(b, Is.LessThanOrEqualTo(0.002));
        Assert.That(phase, Is.LessThan(0.002));
    }

    [Test]
    public void AtGrazingViewsTheTableKeepsTheViewersSamplingError() {
        // Across the whole n.v range the viewer's own 1024-point sum is not within 0.002 of the integral: at grazing views and middling
        // roughness it falls short in A by up to about 0.017 on this grid (0.044 at the first texel). The table keeps it, because the viewer
        // draws with it; the bound below catches a change of the definition, not the error itself.
        var (a, b, phase, at) = CompareTexels(32, 64);
        TestContext.Out.WriteLine($"(A, B) at 64 texels, n.v 0.06 to 0.94, against the integral: largest |dA| {a:F5}, |dB| {b:F5} (at {at}); "
            + $"a 0.1 rad azimuth phase moves them by at most {phase:F5}");
        Assert.That(a, Is.LessThanOrEqualTo(0.02));
        Assert.That(b, Is.LessThanOrEqualTo(0.002));
        Assert.That(a, Is.GreaterThan(0.002), "the viewer's sampling error is still there");
        // Known limits of the split sum: at n.v 1 a perfect mirror's A + B is 1; A + B never exceeds 1 by more than the sampling error.
        var mirror = PbrBrdfTable.Lookup(1, 0);
        Assert.That(mirror.A + mirror.B, Is.EqualTo(1).Within(0.01));
        for (int j = 0; j < 512; j += 37)
            for (int i = 0; i < 512; i += 41) {
                var t = PbrBrdfTable.Texel(i, j);
                Assert.That(t.A, Is.GreaterThanOrEqualTo(0));
                Assert.That(t.B, Is.GreaterThanOrEqualTo(0));
                Assert.That(t.A + t.B, Is.LessThanOrEqualTo(1.01));
            }
    }

    [Test]
    public void HostileInputsStayFinite() {
        var shade = new PbrShade(EnvironmentFrame.Default, SceneLights.Create(new[] { new SceneLight(10, 10, 10, V(1), 10, 0) }), coneAveraged: false);
        var nan = double.NaN;
        var samples = new[] {
            new PbrSample(new Vec3(nan, 2, -1), nan, 5, -3, new Vec3(nan, -1, 0.5), new Vec3(0, 0, 0)),
            new PbrSample(V(1), 1, 0, 1, default, new Vec3(nan, nan, nan)),
            PbrSample.Plain(V(0.5), 0, 0, new Vec3(0, 0, -1)),
        };
        foreach (var sample in samples)
            foreach (var pass in new[] { PbrLightPass.Deferred, PbrLightPass.Forward }) {
                var c = shade.ShadeLinear(sample, new Vec3(0, 0, 0), nan, new Vec3(10, 10, 10), pass);
                Assert.That(c.IsFinite, Is.True, $"{sample} {pass}");
                Assert.That(c.X >= 0 && c.Y >= 0 && c.Z >= 0, Is.True);
            }
        // No body up: the light points straight down, opposite a straight-down view; the half vector of no length must not poison the pixel.
        var dark = new PbrShade(TestFrames.PitchBlack(), coneAveraged: false);
        Assert.That(dark.ShadeLinear(PbrSample.Plain(V(1), 1, 0, Up), Up, 1).IsFinite, Is.True);
    }
}
