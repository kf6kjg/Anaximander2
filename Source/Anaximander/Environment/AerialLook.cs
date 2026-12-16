using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Anaximander.Eep;

/// <summary>
/// The derived, lossy values the 3D page needs to haze a view path and draw the sky (ADR 0064; the ADR "Aerial perspective, sky and display
/// step on the 3D page from derived environment values"). A pure function of one frame. Only integer codes leave this class: every value
/// is quantized many-to-one, then moved by a deterministic, content-keyed jitter of at most one step, so the same frame
/// always gives the same codes but the tables cannot be fitted back to the frame's settings. The decoding is fixed arithmetic, mirrored by
/// the page (<c>eng/map-demo/view3d-aerial.js</c>); <see cref="AerialHaze"/> is the reference of the page's pass.
/// <para>
/// Read in Firestorm <c>f73fec741f</c>, not copied: <c>class1/windlight/atmosphericsFuncs.glsl</c> <c>calcAtmosphericVars</c> (the extinction,
/// the haze colour and its glow, the eye-space reach clamp), <c>class3/deferred/hazeF.glsl</c> (the blend), <c>llsettingsvo.cpp</c>
/// (<c>sky_hdr_scale</c>), <c>postDeferredTonemap.glsl</c> (the display step). The codes and their ranges are ADR 0064's
/// contract.
/// </para>
/// </summary>
internal sealed class AerialLook : IEquatable<AerialLook> {
    /// <summary>The largest reach, the height of a fog box above the water (it was V4's path cap): E3's nominal camera height,
    /// one constant.</summary>
    internal const double PathCap = Haze.NominalCameraHeight;
    /// <summary>The fixed knots of the glow argument <c>q = 1 - dot(...) * max(0, cos)</c>, 0 to 2; 1 is the straight-down view's.</summary>
    internal static readonly double[] GlowKnots = { 0, 1d / 64, 1d / 16, 1d / 8, 1d / 4, 1d / 2, 1, 1.5, 2 };
    /// <summary>The tone table's points: the display step at encoded grey <c>k / 16</c>.</summary>
    internal const int TonePoints = 17;
    internal const int ExtMax = 4096, ScatterMax = 65535, ToneMax = 4096, HdrMax = 4096, ReachMin = 10;

    /// <summary>Extinction per metre per channel: <c>2^(code / 128 - 24)</c>.</summary>
    internal int[] Ext { get; }
    /// <summary>The haze colour before <c>1 - atten</c> at each glow knot, R, G, B per knot: <c>code / 1024</c>.</summary>
    internal int[] Scatter { get; }
    /// <summary>The vertical reach <c>min(max_y, 256)</c>, metres, a multiple of 10 or 256.</summary>
    internal int Reach { get; }
    /// <summary>The light's azimuth (clockwise from north) and elevation, whole degrees.</summary>
    internal int[] Light { get; }
    /// <summary>The display step on grey encoded <c>k / 16</c>, <c>code / 4096</c>, non-decreasing.</summary>
    internal int[] Tone { get; }
    /// <summary><c>sky_hdr_scale * 256</c> on the HDR path; 0 on the legacy and classic paths (scale 1 with the clamp).</summary>
    internal int Hdr { get; }

    private AerialLook(int[] ext, int[] scatter, int reach, int[] light, int[] tone, int hdr) {
        Ext = ext; Scatter = scatter; Reach = reach; Light = light; Tone = tone; Hdr = hdr;
    }

    /// <summary>A look from codes read back from a look file; throws <see cref="ArgumentException"/> when a code is out of range.</summary>
    internal static AerialLook FromCodes(int[] ext, int[] scatter, int reach, int[] light, int[] tone, int hdr) {
        static bool In(int value, int min, int max) => value >= min && value <= max;
        if (ext?.Length != 3 || !ext.All(v => In(v, 0, ExtMax))) throw new ArgumentException("ext");
        if (scatter?.Length != GlowKnots.Length * 3 || !scatter.All(v => In(v, 0, ScatterMax))) throw new ArgumentException("scatter");
        if (!In(reach, ReachMin, (int)PathCap)) throw new ArgumentException("reach");
        if (light?.Length != 2 || !In(light[0], 0, 359) || !In(light[1], -90, 90)) throw new ArgumentException("light");
        if (tone?.Length != TonePoints || !tone.All(v => In(v, 0, ToneMax))) throw new ArgumentException("tone");
        for (int k = 1; k < TonePoints; ++k) if (tone[k] < tone[k - 1]) throw new ArgumentException("tone");
        if (!In(hdr, 0, HdrMax)) throw new ArgumentException("hdr");
        return new AerialLook((int[])ext.Clone(), (int[])scatter.Clone(), reach, (int[])light.Clone(), (int[])tone.Clone(), hdr);
    }

    /// <summary>The frame's look: exact values (<see cref="Exact"/>), quantized, jittered and clamped.</summary>
    internal static AerialLook Derive(EnvironmentFrame frame) {
        var exact = Exact(frame);
        var ext = new[] { ExtCode(exact.Ext.X), ExtCode(exact.Ext.Y), ExtCode(exact.Ext.Z) };
        var scatter = new int[GlowKnots.Length * 3];
        for (int k = 0; k < GlowKnots.Length; ++k) {
            scatter[3 * k] = ScatterCode(exact.Scatter[k].X); scatter[3 * k + 1] = ScatterCode(exact.Scatter[k].Y); scatter[3 * k + 2] = ScatterCode(exact.Scatter[k].Z);
        }
        int reach = Math.Clamp((int)Math.Round(exact.Reach / 10, MidpointRounding.AwayFromZero) * 10, ReachMin, (int)PathCap);
        var (azimuth, elevation) = Angles(exact.Light);
        var light = new[] { azimuth, elevation };
        var tone = exact.Tone.Select(d => Math.Clamp((int)Math.Round(d * ToneMax, MidpointRounding.AwayFromZero), 0, ToneMax)).ToArray();
        int hdr = exact.Hdr == 0 ? 0 : Math.Clamp((int)Math.Round(exact.Hdr * 256, MidpointRounding.AwayFromZero), 1, HdrMax);

        // One step of jitter per code, keyed by the quantized codes themselves.
        var codes = new List<int>();
        codes.AddRange(ext); codes.AddRange(scatter); codes.Add(reach); codes.AddRange(light); codes.AddRange(tone); codes.Add(hdr);
        var steps = Jitter("anax-aerial-jitter/1", codes, codes.Count);
        int i = 0;
        for (int c = 0; c < 3; ++c) ext[c] = Math.Clamp(ext[c] + steps[i++], 0, ExtMax);
        for (int c = 0; c < scatter.Length; ++c) scatter[c] = Math.Clamp(scatter[c] + steps[i++], 0, ScatterMax);
        reach = Math.Clamp(reach + 10 * steps[i++], ReachMin, (int)PathCap);
        light[0] = ((light[0] + steps[i++]) % 360 + 360) % 360;
        light[1] = Math.Clamp(light[1] + steps[i++], -90, 90);
        for (int c = 0; c < TonePoints; ++c) tone[c] = Math.Clamp(tone[c] + steps[i++], 0, ToneMax);
        for (int c = 1; c < TonePoints; ++c) tone[c] = Math.Max(tone[c], tone[c - 1]);
        hdr = hdr == 0 ? 0 : Math.Clamp(hdr + steps[i++], 1, HdrMax);
        return new AerialLook(ext, scatter, reach, light, tone, hdr);
    }

    /// <summary>The look's values with no quantization or jitter, for the error bound and the reference's exact form.</summary>
    internal static AerialValues Exact(EnvironmentFrame frame) {
        var sky = new SkyLight(frame);
        double span = frame.DensityMultiplier * frame.DistanceMultiplier;
        double Ext(double blue) => Math.Max(blue + frame.HazeDensity, 1e-6) * span;
        var ext = new Vec3(Ext(frame.BlueDensity.X), Ext(frame.BlueDensity.Y), Ext(frame.BlueDensity.Z));
        double glowFactor = frame.SunUp ? 1 : frame.MoonUp ? frame.MoonBrightness * 0.25 : 0;
        var body = sky.BodyColor * (1 - frame.CloudShadow);
        var scatter = new Vec3[GlowKnots.Length];
        for (int k = 0; k < GlowKnots.Length; ++k) {
            double glow = (GlowTerm(GlowKnots[k], frame.Glow) + Haze.GlowFloor) * glowFactor;
            double Channel(double blueDensity, double blueHorizon, double ambient, double cs) {
                double combined = Math.Max(blueDensity + frame.HazeDensity, 1e-6);
                double blueWeight = blueDensity / combined, hazeWeight = frame.HazeDensity / combined;
                return blueHorizon * blueWeight * (cs + ambient) + frame.HazeHorizon * hazeWeight * (cs * glow + ambient);
            }
            scatter[k] = new Vec3(Channel(frame.BlueDensity.X, frame.BlueHorizon.X, sky.Ambient.X, body.X),
                Channel(frame.BlueDensity.Y, frame.BlueHorizon.Y, sky.Ambient.Y, body.Y), Channel(frame.BlueDensity.Z, frame.BlueHorizon.Z, sky.Ambient.Z, body.Z));
        }
        var tone = new double[TonePoints];
        for (int k = 0; k < TonePoints; ++k) tone[k] = ToneOf(frame, k / 16d);
        return new AerialValues(ext, scatter, Math.Min(frame.MaxY, PathCap), frame.LightDirection, tone,
            frame.Path == LightingPath.Hdr ? Math.Max(sky.HdrScale, 1d / 256) : 0);
    }

    /// <summary>The viewer's glow term before its floor: <c>clamp(pow(max(q, 0.001) * glow.x, glow.z), -1e5, 1e5)</c>.</summary>
    internal static double GlowTerm(double q, Vec3 glow) {
        double value = Math.Pow(Math.Max(q, 0.001) * glow.X, glow.Z);
        return double.IsNaN(value) ? 0 : Math.Clamp(value, -100000, 100000);
    }

    /// <summary>The display step of a grey encoded value: the legacy gamma on the legacy and classic paths, the HDR display on the HDR path.</summary>
    internal static double ToneOf(EnvironmentFrame frame, double encoded) =>
        frame.Path == LightingPath.Hdr ? DisplayTransform.DisplayHdr(new Vec3(1, 1, 1) * WaterFog.SrgbToLinear(encoded)).X
            : DisplayTransform.LegacyGamma(encoded, frame.Gamma);

    /// <summary>The values the codes stand for.</summary>
    internal AerialValues Decode() {
        var scatter = new Vec3[GlowKnots.Length];
        for (int k = 0; k < GlowKnots.Length; ++k) scatter[k] = new Vec3(Scatter[3 * k], Scatter[3 * k + 1], Scatter[3 * k + 2]) * (1d / 1024);
        return new AerialValues(new Vec3(ExtOf(Ext[0]), ExtOf(Ext[1]), ExtOf(Ext[2])), scatter, Reach, Direction(Light[0], Light[1]),
            Tone.Select(t => t / (double)ToneMax).ToArray(), Hdr / 256d);
    }

    internal static double ExtOf(int code) => Math.Pow(2, code / 128d - 24);
    private static int ExtCode(double ext) =>
        ext <= 0 || !double.IsFinite(ext) ? 0 : Math.Clamp((int)Math.Round(128 * (Math.Log2(ext) + 24), MidpointRounding.AwayFromZero), 0, ExtMax);
    private static int ScatterCode(double s) => Math.Clamp((int)Math.Round(s * 1024, MidpointRounding.AwayFromZero), 0, ScatterMax);

    /// <summary>Whole-degree azimuth (clockwise from north, 0 to 359) and elevation of a unit direction in grid axes.</summary>
    internal static (int Azimuth, int Elevation) Angles(Vec3 direction) {
        double azimuth = Math.Atan2(direction.X, direction.Y) * 180 / Math.PI;
        int az = ((int)Math.Round(azimuth, MidpointRounding.AwayFromZero) % 360 + 360) % 360;
        int el = (int)Math.Round(Math.Asin(Math.Clamp(direction.Z, -1, 1)) * 180 / Math.PI, MidpointRounding.AwayFromZero);
        return (az, Math.Clamp(el, -90, 90));
    }

    /// <summary>The unit direction of whole-degree angles, grid axes.</summary>
    internal static Vec3 Direction(int azimuth, int elevation) {
        double a = azimuth * Math.PI / 180, e = elevation * Math.PI / 180;
        return new Vec3(Math.Sin(a) * Math.Cos(e), Math.Cos(a) * Math.Cos(e), Math.Sin(e));
    }

    /// <summary>One step of -1, 0 or +1 per code from a SHA-256 stream keyed by <paramref name="key"/> and the codes.</summary>
    internal static int[] Jitter(string key, IReadOnlyList<int> codes, int count) {
        var seed = new List<byte>(Encoding.ASCII.GetBytes(key + "\n"));
        foreach (int code in codes) seed.AddRange(BitConverter.GetBytes(code)); // little endian on every supported platform
        var steps = new int[count];
        byte[] block = Array.Empty<byte>();
        for (int i = 0; i < count; ++i) {
            if (i % 32 == 0) {
                var input = seed.ToList();
                input.AddRange(BitConverter.GetBytes(i / 32));
                block = SHA256.HashData(input.ToArray());
            }
            steps[i] = block[i % 32] % 3 - 1;
        }
        return steps;
    }

    /// <summary>The codes in file order, joined: the look's identity.</summary>
    internal string Key => string.Join(',', Ext.Concat(Scatter).Append(Reach).Concat(Light).Concat(Tone).Append(Hdr));

    public bool Equals(AerialLook other) => other != null && Key == other.Key;
    public override bool Equals(object obj) => Equals(obj as AerialLook);
    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);
}

/// <summary>A look's values as doubles: extinction per metre, the haze colour at each glow knot, the reach (m), the light's unit direction
/// (grid axes), the tone table and the HDR scale (0: the legacy clamp).</summary>
internal sealed record AerialValues(Vec3 Ext, Vec3[] Scatter, double Reach, Vec3 Light, double[] Tone, double Hdr) {
    /// <summary>The haze colour at glow argument <paramref name="q"/>, linear between the knots.</summary>
    internal Vec3 ScatterAt(double q) {
        var knots = AerialLook.GlowKnots;
        q = Math.Clamp(q, 0, 2);
        int k = 0;
        while (k < knots.Length - 2 && q > knots[k + 1]) ++k;
        double t = (q - knots[k]) / (knots[k + 1] - knots[k]);
        return Vec3.Lerp(Scatter[k], Scatter[k + 1], Math.Clamp(t, 0, 1));
    }

    /// <summary>The tone table forward: encoded grey 0..1 to the displayed value.</summary>
    internal double ToneForward(double encoded) {
        double x = Math.Clamp(encoded, 0, 1) * 16;
        int k = Math.Min((int)Math.Floor(x), 15);
        return Tone[k] + (Tone[k + 1] - Tone[k]) * (x - k);
    }

    /// <summary>The tone table's inverse: the encoded value whose display is <paramref name="displayed"/> (the lowest, on a flat stretch).</summary>
    internal double ToneInverse(double displayed) {
        if (displayed <= Tone[0]) return 0;
        for (int k = 0; k < 16; ++k) {
            if (displayed > Tone[k + 1]) continue;
            double span = Tone[k + 1] - Tone[k];
            return (k + (span > 0 ? (displayed - Tone[k]) / span : 0)) / 16;
        }
        return 1;
    }
}
