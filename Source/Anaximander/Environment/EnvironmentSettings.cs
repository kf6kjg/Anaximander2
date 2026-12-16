using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Anaximander.Eep;

/// <summary>A day cycle, a frame or an override layer that cannot be used. The message never contains document text.</summary>
internal sealed class EnvironmentFormatException(string message) : Exception(message);

/// <summary>
/// The sky keys a static map uses, after the viewer's validation (Firestorm 26.5.0 <c>llsettingssky.cpp</c> validators: range
/// clamps, quaternion normalisation, required keys). Colours are the stored linear values; only the first three components count.
/// </summary>
internal sealed record SkySettings(
    Quat SunRotation, Quat MoonRotation, Vec3 SunlightColor, double MoonBrightness,
    Vec3 Ambient, Vec3 BlueDensity, Vec3 BlueHorizon, double HazeDensity, double HazeHorizon,
    double DensityMultiplier, double DistanceMultiplier, double MaxY, double Gamma, double CloudShadow) {

    // Viewer fallbacks when legacy_haze (and the top level) lack a haze key (llsettingssky.cpp getters), and the
    // moon brightness default of LLSettingsSky::defaults().
    internal static readonly Vec3 DefaultAmbient = new(0.25, 0.25, 0.25);
    internal static readonly Vec3 DefaultBlueDensity = new(0.2447, 0.4487, 0.7599);
    internal static readonly Vec3 DefaultBlueHorizon = new(0.4954, 0.4954, 0.6399);
    internal const double DefaultHazeDensity = 0.7, DefaultHazeHorizon = 0.19, DefaultDensityMultiplier = 0.0001,
        DefaultDistanceMultiplier = 0.8, DefaultMoonBrightness = 0.5;
    /// <summary>The viewer's default <c>glow</c> (<c>LLSettingsSky::defaults</c>, <c>llsettingssky.cpp</c> 914): size, unused, focus.</summary>
    internal static readonly Vec3 DefaultGlow = new(5, 0.001, -0.4799);

    /// <summary>
    /// <c>reflection_probe_ambiance</c> (0..10, <c>llsettingssky.cpp</c> 815-816), or 0 when the key is absent. Whether it is present
    /// (<see cref="ProbePresent"/>) decides the viewer's path (ADR 0049 amendment): absent is its classic mode, 0 the legacy path, above 0 HDR.
    /// </summary>
    internal double ProbeAmbiance { get; init; }
    /// <summary>The sky stores <c>reflection_probe_ambiance</c> (<c>llsettingssky.cpp</c> 1177-1185: a sky without it can be auto-adjusted).</summary>
    internal bool ProbePresent { get; init; } = true;
    /// <summary>The sky's <c>glow</c>: size (x, 0.2..40) and focus (z, -10..10) as the validator clamps them (<c>llsettingssky.cpp</c> 769-772).</summary>
    internal Vec3 Glow { get; init; } = DefaultGlow;

    /// <summary>The keys outside the positional set (probe ambiance, glow) of <paramref name="from"/> on this value.</summary>
    internal SkySettings WithExtras(SkySettings from) => this with { ProbeAmbiance = from.ProbeAmbiance, ProbePresent = from.ProbePresent, Glow = from.Glow };
    internal static Vec3 ClampGlow(Vec3 glow) => new(Math.Clamp(glow.X, 0.2, 40), glow.Y, Math.Clamp(glow.Z, -10, 10));

    /// <summary>Builds a validated value from raw numbers, applying the same clamps and normalisation as parsing.</summary>
    internal static SkySettings Create(Quat sunRotation, Quat moonRotation, Vec3 sunlightColor, double moonBrightness,
            Vec3 ambient, Vec3 blueDensity, Vec3 blueHorizon, double hazeDensity, double hazeHorizon,
            double densityMultiplier, double distanceMultiplier, double maxY, double gamma, double cloudShadow) =>
        new(Normalized(sunRotation), Normalized(moonRotation), Color(sunlightColor, 3), Clamp(moonBrightness, 0, 1),
            Color(ambient, 3), Color(blueDensity, 3), Color(blueHorizon, 3), Clamp(hazeDensity, 0, 5), Clamp(hazeHorizon, 0, 5),
            Clamp(densityMultiplier, 0.0000001, 2), Clamp(distanceMultiplier, 0.0001, 1000), Clamp(maxY, 0, 10000),
            Clamp(gamma, 0, 20), Clamp(cloudShadow, 0, 1));

    internal static SkySettings Blend(SkySettings a, SkySettings b, double t) => new(
        Quat.Slerp(a.SunRotation, b.SunRotation, t), Quat.Slerp(a.MoonRotation, b.MoonRotation, t),
        Vec3.Lerp(a.SunlightColor, b.SunlightColor, t), Lerp(a.MoonBrightness, b.MoonBrightness, t),
        Vec3.Lerp(a.Ambient, b.Ambient, t), Vec3.Lerp(a.BlueDensity, b.BlueDensity, t), Vec3.Lerp(a.BlueHorizon, b.BlueHorizon, t),
        Lerp(a.HazeDensity, b.HazeDensity, t), Lerp(a.HazeHorizon, b.HazeHorizon, t),
        Lerp(a.DensityMultiplier, b.DensityMultiplier, t), Lerp(a.DistanceMultiplier, b.DistanceMultiplier, t),
        Lerp(a.MaxY, b.MaxY, t), Lerp(a.Gamma, b.Gamma, t), Lerp(a.CloudShadow, b.CloudShadow, t)) {
        // LLSettingsSky::blend (llsettingssky.cpp 611-617): the probe ambiance is lerped (an absent key reads 0) and whether it can be
        // auto-adjusted (the key absent) is the later keyframe's; the glow is lerped.
        ProbeAmbiance = Lerp(a.ProbeAmbiance, b.ProbeAmbiance, t), ProbePresent = b.ProbePresent, Glow = Vec3.Lerp(a.Glow, b.Glow, t),
    };

    internal static double Lerp(double a, double b, double t) => a + (b - a) * t;
    internal static double Clamp(double value, double min, double max) => Math.Clamp(value, min, max);
    internal static Vec3 Color(Vec3 value, double max) => value.Clamp(0, max);
    private static Quat Normalized(Quat q) => Quat.TryNormalize(q.X, q.Y, q.Z, q.W) ?? throw new EnvironmentFormatException("Zero-length rotation.");
}

/// <summary>The water keys a static map uses (Firestorm 26.5.0 <c>llsettingswater.cpp</c>: colour 0..1, density 0.001..100), and the
/// surface's (E7, ADR 0050) in <see cref="Waves"/>.</summary>
internal sealed record WaterSettings(Vec3 FogColor, double FogDensity, WaterWaves Waves) {
    /// <summary>A validated value; the surface keys default to Halcyon's own default water (<see cref="WaterWaves.HalcyonCalm"/>).</summary>
    internal static WaterSettings Create(Vec3 fogColor, double fogDensity, WaterWaves waves = null) =>
        new(fogColor.Clamp(0, 1), Math.Clamp(fogDensity, 0.001, 100), waves ?? WaterWaves.HalcyonCalm);
    internal static WaterSettings Blend(WaterSettings a, WaterSettings b, double t) =>
        new(Vec3.Lerp(a.FogColor, b.FogColor, t), SkySettings.Lerp(a.FogDensity, b.FogDensity, t), WaterWaves.Blend(a.Waves, b.Waves, t));
}

/// <summary>
/// The water surface keys the viewer's water shader reads (E7, ADR 0050), validated with the viewer's ranges (Firestorm 26.5.0
/// <c>llsettingswater.cpp</c> 316-356, which Halcyon's <c>SettingsAsset.Check</c> also applies): <c>normal_map</c> an id,
/// <c>wave1_direction</c> and <c>wave2_direction</c> -20..20 per component, <c>normal_scale</c> 0..10 per component, <c>fresnel_scale</c> and
/// <c>fresnel_offset</c> 0..1, <c>scale_above</c> 0..3, <c>blur_multiplier</c> -0.5..0.5. Directions are carried as (x, y, 0).
/// <para>
/// <see cref="NextNormalMap"/> and <see cref="NormalBlend"/> are the day-cycle blend of the normal maps (<c>LLSettingsWater::blend</c> keeps
/// the earlier keyframe's map and names the later one's as the next, with the blend factor; <c>lldrawpoolwater.cpp</c> 87-93 and 213-240
/// mix the two textures by it). A settings frame read on its own has no next map (<see cref="Guid.Empty"/>) and a factor of 0.
/// </para>
/// </summary>
internal sealed record WaterWaves(Guid NormalMap, Guid NextNormalMap, double NormalBlend, Vec3 Wave1, Vec3 Wave2, Vec3 NormalScale,
        double FresnelScale, double FresnelOffset, double ScaleAbove, double BlurMultiplier) {
    /// <summary>Halcyon's own default water normal map, <c>DefaultEnvironments.WaterNormalMap</c> (<c>texture:water-normal</c>, named
    /// <c>texture:water-normal:1</c> with the id <c>60c1bc21-...</c> before Halcyon <c>a908d62ee</c> dropped the revision, ADR 0066). The grid's
    /// default day cycle names it; this is the id of the built-in fallback.</summary>
    internal static readonly Guid HalcyonNormalMap = Guid.Parse("44452053-e1d5-5a13-baab-68776261dd79");

    /// <summary>
    /// The surface keys of Halcyon's default water, <c>bin/assets/EnvironmentPresetsAssetSet/calm-water.llsd</c> and
    /// <c>DefaultEnvironments.CalmWater()</c> (Halcyon <c>d1dbe379d</c>, the same values at <c>b8677802</c>): blur 0.04, fresnel offset 0.5 and
    /// scale 0.4, normal scale (2, 2, 2), scale above 0.03, waves (1.05, -0.42) and (1.1, -1.16), Halcyon's own normal map. Values only.
    /// </summary>
    internal static readonly WaterWaves HalcyonCalm = Create(HalcyonNormalMap, new Vec3(1.05, -0.42, 0), new Vec3(1.1, -1.16, 0),
        new Vec3(2, 2, 2), 0.4, 0.5, 0.03, 0.04);

    internal static WaterWaves Create(Guid normalMap, Vec3 wave1, Vec3 wave2, Vec3 normalScale, double fresnelScale, double fresnelOffset,
            double scaleAbove, double blurMultiplier) =>
        new(normalMap, Guid.Empty, 0, Direction(wave1), Direction(wave2), normalScale.Clamp(0, 10), Math.Clamp(fresnelScale, 0, 1),
            Math.Clamp(fresnelOffset, 0, 1), Math.Clamp(scaleAbove, 0, 3), Math.Clamp(blurMultiplier, -0.5, 0.5));

    private static Vec3 Direction(Vec3 value) => new(Math.Clamp(value.X, -20, 20), Math.Clamp(value.Y, -20, 20), 0);

    /// <summary>The viewer's blend: numbers linearly, the normal map of <paramref name="a"/> with <paramref name="b"/>'s as the next map.</summary>
    internal static WaterWaves Blend(WaterWaves a, WaterWaves b, double t) => new(a.NormalMap, b.NormalMap, t,
        Vec3.Lerp(a.Wave1, b.Wave1, t), Vec3.Lerp(a.Wave2, b.Wave2, t), Vec3.Lerp(a.NormalScale, b.NormalScale, t),
        SkySettings.Lerp(a.FresnelScale, b.FresnelScale, t), SkySettings.Lerp(a.FresnelOffset, b.FresnelOffset, t),
        SkySettings.Lerp(a.ScaleAbove, b.ScaleAbove, t), SkySettings.Lerp(a.BlurMultiplier, b.BlurMultiplier, t));

    /// <summary>Every value agrees within <paramref name="tolerance"/> and the map ids are equal.</summary>
    internal bool Near(WaterWaves other, double tolerance) =>
        NormalMap == other.NormalMap && NextNormalMap == other.NextNormalMap && Math.Abs(NormalBlend - other.NormalBlend) <= tolerance
        && Wave1.Near(other.Wave1, tolerance) && Wave2.Near(other.Wave2, tolerance) && NormalScale.Near(other.NormalScale, tolerance)
        && Math.Abs(FresnelScale - other.FresnelScale) <= tolerance && Math.Abs(FresnelOffset - other.FresnelOffset) <= tolerance
        && Math.Abs(ScaleAbove - other.ScaleAbove) <= tolerance && Math.Abs(BlurMultiplier - other.BlurMultiplier) <= tolerance;
}

internal readonly record struct Keyframe<T>(double Position, T Frame);

/// <summary>
/// A validated day cycle: track 0 water, track 1 the ground sky track. Each track is sorted by position, positions clamped to
/// 0..1, and a later keyframe at an equal position replaces an earlier one (the viewer keys its tracks by position).
/// Tracks 2 to 4 are validated but not kept: a top-down map uses the ground track.
/// <para>
/// Agreement with Halcyon's load-time re-check (<c>SettingsAsset.Check</c>) is exact for cycles Halcyon wrote; for hand-edited
/// rows these divergences are accepted (ADR 0033): an integer scalar refuses the cycle here (Halcyon accepts it and stores a real);
/// an integer <c>key_keyframe</c> drops that keyframe here (Halcyon keeps it); <c>!</c> (undefined) in an optional key refuses the
/// cycle here (Halcyon and the viewer use the field's default); and haze values are clamped to the viewer's ranges here, whereas
/// Halcyon clamps them tighter. Such a row can show a different frame than Halcyon serves, and never fails a tile.
/// </para>
/// </summary>
internal sealed record DayCycle(IReadOnlyList<Keyframe<WaterSettings>> Water, IReadOnlyList<Keyframe<SkySettings>> Sky) {
    internal const int MaxTracks = 5, MaxKeyframesPerTrack = 56, MaxFrames = 300, MaxNameLength = 63, MaxFrameNameLength = 128;

    internal DayCycle WithFrames(Func<WaterSettings, WaterSettings> water, Func<SkySettings, SkySettings> sky) =>
        new(Water.Select(k => k with { Frame = water(k.Frame) }).ToArray(), Sky.Select(k => k with { Frame = sky(k.Frame) }).ToArray());

    /// <summary>Validates a parsed day-cycle map. Every structural fault refuses the whole cycle, as Halcyon's check does for the cycles it writes
    /// (a stored cycle that fails it is read as NULL). Throws <see cref="EnvironmentFormatException"/>.</summary>
    internal static DayCycle FromLlsd(LlsdValue root, CancellationToken cancellationToken = default) {
        if (root is not LlsdMap map) throw new EnvironmentFormatException("The day cycle is not a map.");
        if (map["type"] is { } type && (type is not LlsdString { Value: "daycycle" }))
            throw new EnvironmentFormatException("The settings are not a day cycle.");
        if (map["name"] is { } name && (name is not LlsdString text || text.Value.Length > MaxNameLength))
            throw new EnvironmentFormatException("Invalid day cycle name.");
        if (map["tracks"] is not LlsdArray tracks) throw new EnvironmentFormatException("The day cycle has no track list.");
        if (tracks.Items.Count < 2 || tracks.Items.Count > MaxTracks)
            throw new EnvironmentFormatException($"A day cycle needs 2 to {MaxTracks} tracks.");
        if (map["frames"] is not LlsdMap frames) throw new EnvironmentFormatException("The day cycle has no frame map.");
        if (frames.Entries.Count > MaxFrames) throw new EnvironmentFormatException($"The day cycle has more than {MaxFrames} frames.");

        var skies = new Dictionary<string, SkySettings>(StringComparer.Ordinal);
        var waters = new Dictionary<string, WaterSettings>(StringComparer.Ordinal);
        IReadOnlyList<Keyframe<WaterSettings>> water = null;
        IReadOnlyList<Keyframe<SkySettings>> ground = null;
        for (int track = 0; track < tracks.Items.Count; ++track) {
            cancellationToken.ThrowIfCancellationRequested();
            if (tracks.Items[track] is not LlsdArray keys) throw new EnvironmentFormatException($"Track {track} is not a list.");
            if (keys.Items.Count > MaxKeyframesPerTrack)
                throw new EnvironmentFormatException($"Track {track} has more than {MaxKeyframesPerTrack} keyframes.");
            var positions = new SortedDictionary<double, string>();
            foreach (var item in keys.Items) {
                if (item is not LlsdMap key) throw new EnvironmentFormatException($"A keyframe of track {track} is not a map.");
                if (key["key_id"] != null) throw new EnvironmentFormatException("Keyframes that reference settings assets are not supported.");
                if (key["key_name"] is not LlsdString { Value: var frameName } || frameName.Length > MaxFrameNameLength)
                    throw new EnvironmentFormatException($"A keyframe of track {track} has no valid frame name.");
                // The viewer drops a keyframe whose position is not a real (an integer included).
                if (key["key_keyframe"] is not LlsdReal position) continue;
                positions[Math.Clamp(position.Value, 0, 1)] = frameName;
            }
            if (track == 0) {
                water = positions.Select(p => new Keyframe<WaterSettings>(p.Key, Frame(frames, p.Value, waters, ParseWater))).ToArray();
            } else {
                var sky = positions.Select(p => new Keyframe<SkySettings>(p.Key, Frame(frames, p.Value, skies, ParseSky))).ToArray();
                if (track == 1) ground = sky;
            }
        }
        if (water.Count == 0) throw new EnvironmentFormatException("The water track is empty.");
        if (ground.Count == 0) throw new EnvironmentFormatException("The ground sky track is empty.");
        return new DayCycle(water, ground);
    }

    private static T Frame<T>(LlsdMap frames, string name, Dictionary<string, T> parsed, Func<LlsdMap, T> parse) {
        if (parsed.TryGetValue(name, out var known)) return known;
        if (frames[name] is not LlsdMap frame) throw new EnvironmentFormatException("A keyframe names a missing frame.");
        var value = parse(frame);
        parsed.Add(name, value);
        return value;
    }

    internal static SkySettings ParseSky(LlsdMap frame) {
        if (frame["type"] is not LlsdString { Value: "sky" }) throw new EnvironmentFormatException("A sky track names a frame that is not a sky.");
        var haze = frame["legacy_haze"];
        if (haze != null && haze is not LlsdMap) throw new EnvironmentFormatException("legacy_haze is not a map.");
        var hazeMap = haze as LlsdMap;
        // Haze keys: legacy_haze first, then the top level, then the viewer fallback.
        LlsdValue Haze(string key) => hazeMap?[key] ?? frame[key];
        var probe = frame["reflection_probe_ambiance"];
        return SkySettings.Create(
            Rotation(Required(frame, "sun_rotation")), Rotation(Required(frame, "moon_rotation")),
            Color(Required(frame, "sunlight_color")), OptionalReal(frame["moon_brightness"], SkySettings.DefaultMoonBrightness),
            OptionalColor(Haze("ambient"), SkySettings.DefaultAmbient), OptionalColor(Haze("blue_density"), SkySettings.DefaultBlueDensity),
            OptionalColor(Haze("blue_horizon"), SkySettings.DefaultBlueHorizon),
            OptionalReal(Haze("haze_density"), SkySettings.DefaultHazeDensity), OptionalReal(Haze("haze_horizon"), SkySettings.DefaultHazeHorizon),
            OptionalReal(Haze("density_multiplier"), SkySettings.DefaultDensityMultiplier),
            OptionalReal(Haze("distance_multiplier"), SkySettings.DefaultDistanceMultiplier),
            Real(Required(frame, "max_y")), Real(Required(frame, "gamma")), Real(Required(frame, "cloud_shadow"))) with {
            ProbePresent = probe != null, ProbeAmbiance = probe == null ? 0 : Math.Clamp(Real(probe), 0, 10),
            // The viewer requires glow; a hand-written frame without it takes the viewer's default (as for the optional haze keys).
            Glow = SkySettings.ClampGlow(OptionalColor(frame["glow"], SkySettings.DefaultGlow)),
        };
    }

    /// <summary>
    /// A water frame. The fog keys are required. The surface keys (E7) are required by the viewer and by Halcyon's check too, so a frame
    /// Halcyon wrote always has them; a hand-edited frame without one takes the value of Halcyon's default water for that key (an accepted
    /// divergence, as for the optional haze keys, ADR 0050) rather than refusing a cycle the map drew before E7. A key of the wrong shape
    /// refuses the cycle.
    /// </summary>
    internal static WaterSettings ParseWater(LlsdMap frame) {
        if (frame["type"] is not LlsdString { Value: "water" }) throw new EnvironmentFormatException("The water track names a frame that is not water.");
        var d = WaterWaves.HalcyonCalm;
        var waves = WaterWaves.Create(
            frame["normal_map"] is { } map ? Id(map) : d.NormalMap,
            frame["wave1_direction"] is { } wave1 ? Pair(wave1) : d.Wave1, frame["wave2_direction"] is { } wave2 ? Pair(wave2) : d.Wave2,
            frame["normal_scale"] is { } scale ? Color(scale) : d.NormalScale,
            OptionalReal(frame["fresnel_scale"], d.FresnelScale), OptionalReal(frame["fresnel_offset"], d.FresnelOffset),
            OptionalReal(frame["scale_above"], d.ScaleAbove), OptionalReal(frame["blur_multiplier"], d.BlurMultiplier));
        return WaterSettings.Create(Color(Required(frame, "water_fog_color")), Real(Required(frame, "water_fog_density")), waves);
    }

    /// <summary>A texture id: an LLSD UUID, or a string holding one (Halcyon's check accepts either and stores the UUID).</summary>
    internal static Guid Id(LlsdValue value) => value switch {
        LlsdUuid id => id.Value,
        LlsdString { Value: var text } when Guid.TryParseExact(text, "D", out var parsed) => parsed,
        _ => throw new EnvironmentFormatException("A texture id is not a UUID.")
    };

    /// <summary>A direction is a list of 2 to 4 numbers (Halcyon's check); the first two count.</summary>
    internal static Vec3 Pair(LlsdValue value) {
        if (value is not LlsdArray { Items.Count: >= 2 and <= 4 } array) throw new EnvironmentFormatException("A direction is not a list of 2 numbers.");
        return new Vec3(Component(array.Items[0]), Component(array.Items[1]), 0);
    }

    private static LlsdValue Required(LlsdMap map, string key) => map[key] ?? throw new EnvironmentFormatException($"Missing required setting {key}.");

    /// <summary>A scalar setting must be a real: the viewer's validator refuses any other type.</summary>
    internal static double Real(LlsdValue value) => value is LlsdReal real ? real.Value : throw new EnvironmentFormatException("A setting is not a real.");
    private static double OptionalReal(LlsdValue value, double fallback) => value == null ? fallback : Real(value);
    private static Vec3 OptionalColor(LlsdValue value, Vec3 fallback) => value == null ? fallback : Color(value);

    /// <summary>A colour is a list of 3 or 4 numbers; the first three count.</summary>
    internal static Vec3 Color(LlsdValue value) {
        if (value is not LlsdArray { Items.Count: 3 or 4 } array) throw new EnvironmentFormatException("A colour is not a list of 3 or 4 numbers.");
        return new Vec3(Component(array.Items[0]), Component(array.Items[1]), Component(array.Items[2]));
    }

    /// <summary>A rotation is a list of exactly 4 numbers; it is normalised later, and a zero-length one is refused.</summary>
    internal static Quat Rotation(LlsdValue value) {
        if (value is not LlsdArray { Items.Count: 4 } array) throw new EnvironmentFormatException("A rotation is not a list of 4 numbers.");
        var q = new Quat(Component(array.Items[0]), Component(array.Items[1]), Component(array.Items[2]), Component(array.Items[3]));
        return Quat.TryNormalize(q.X, q.Y, q.Z, q.W) ?? throw new EnvironmentFormatException("Zero-length rotation.");
    }

    private static double Component(LlsdValue value) => value switch {
        LlsdReal real => real.Value,
        LlsdInteger integer => integer.Value,
        _ => throw new EnvironmentFormatException("A vector component is not a number.")
    };
}

/// <summary>A partial sky or water layer from <c>script_overrides</c>: null fields leave the frame's value.</summary>
internal sealed record SkyOverlay(Quat? SunRotation = null, Quat? MoonRotation = null, Vec3? SunlightColor = null, double? MoonBrightness = null,
        Vec3? Ambient = null, Vec3? BlueDensity = null, Vec3? BlueHorizon = null, double? HazeDensity = null, double? HazeHorizon = null,
        double? DensityMultiplier = null, double? DistanceMultiplier = null, double? MaxY = null, double? Gamma = null, double? CloudShadow = null,
        double? ProbeAmbiance = null, Vec3? Glow = null) {
    internal bool IsEmpty => this == new SkyOverlay();

    /// <summary>This layer with <paramref name="top"/>'s keys on top (Halcyon merges <c>all</c>, then the track's own slot).</summary>
    internal SkyOverlay Under(SkyOverlay top) => new(top.SunRotation ?? SunRotation, top.MoonRotation ?? MoonRotation,
        top.SunlightColor ?? SunlightColor, top.MoonBrightness ?? MoonBrightness, top.Ambient ?? Ambient, top.BlueDensity ?? BlueDensity,
        top.BlueHorizon ?? BlueHorizon, top.HazeDensity ?? HazeDensity, top.HazeHorizon ?? HazeHorizon,
        top.DensityMultiplier ?? DensityMultiplier, top.DistanceMultiplier ?? DistanceMultiplier, top.MaxY ?? MaxY,
        top.Gamma ?? Gamma, top.CloudShadow ?? CloudShadow, top.ProbeAmbiance ?? ProbeAmbiance, top.Glow ?? Glow);

    internal SkySettings ApplyTo(SkySettings frame) => IsEmpty ? frame : SkySettings.Create(SunRotation ?? frame.SunRotation, MoonRotation ?? frame.MoonRotation,
        SunlightColor ?? frame.SunlightColor, MoonBrightness ?? frame.MoonBrightness, Ambient ?? frame.Ambient, BlueDensity ?? frame.BlueDensity,
        BlueHorizon ?? frame.BlueHorizon, HazeDensity ?? frame.HazeDensity, HazeHorizon ?? frame.HazeHorizon,
        DensityMultiplier ?? frame.DensityMultiplier, DistanceMultiplier ?? frame.DistanceMultiplier, MaxY ?? frame.MaxY,
        Gamma ?? frame.Gamma, CloudShadow ?? frame.CloudShadow) with {
        // A script's SKY_REFLECTION_PROBE_AMBIANCE writes the key (Halcyon ScriptEnvironment 140), so the sky has it from then on.
        ProbeAmbiance = ProbeAmbiance is double probe ? Math.Clamp(probe, 0, 10) : frame.ProbeAmbiance,
        ProbePresent = ProbeAmbiance != null || frame.ProbePresent,
        Glow = Glow is Vec3 glow ? SkySettings.ClampGlow(glow) : frame.Glow,
    };
}

internal sealed record WaterOverlay(Vec3? FogColor = null, double? FogDensity = null, Guid? NormalMap = null, Vec3? Wave1 = null,
        Vec3? Wave2 = null, Vec3? NormalScale = null, double? FresnelScale = null, double? FresnelOffset = null, double? ScaleAbove = null,
        double? BlurMultiplier = null) {
    internal bool IsEmpty => this == new WaterOverlay();

    /// <summary>The layer on one water keyframe (before the midday blend), clamped as parsing clamps.</summary>
    internal WaterSettings ApplyTo(WaterSettings frame) {
        if (IsEmpty) return frame;
        var w = frame.Waves;
        var waves = WaterWaves.Create(NormalMap ?? w.NormalMap, Wave1 ?? w.Wave1, Wave2 ?? w.Wave2, NormalScale ?? w.NormalScale,
            FresnelScale ?? w.FresnelScale, FresnelOffset ?? w.FresnelOffset, ScaleAbove ?? w.ScaleAbove, BlurMultiplier ?? w.BlurMultiplier);
        return WaterSettings.Create(FogColor ?? frame.FogColor, FogDensity ?? frame.FogDensity, waves);
    }
}

/// <summary>
/// The llSetEnvironment layer Halcyon stores in <c>script_overrides</c>:
/// <c>{'sky':{'all':{..},'1':{..},'2'..'4':{..}},'water':{..}}</c>, each inner map holding settings keys with their normal
/// values (haze keys inside <c>legacy_haze</c>). Only the ground track (<c>all</c> under <c>1</c>) and water matter for a map;
/// slots 2 to 4 are validated and ignored. Keys a map does not use are ignored; a used key of the wrong shape, an unknown slot
/// or an unknown top-level key refuses the whole layer.
/// <para>
/// Agreement with Halcyon's reader (<c>ScriptEnvironmentRules.TryLoad</c> and its re-check on load) is exact for rows Halcyon wrote,
/// which never contain the following; for hand-edited rows these divergences are accepted (ADR 0033): an unknown key inside an
/// override map is ignored here, whereas Halcyon refuses the whole document; integer scalars and <c>!</c> in optional keys are
/// handled as for a day cycle (see <see cref="DayCycle"/>); haze values are clamped to the viewer's ranges here, whereas Halcyon
/// clamps them tighter.
/// </para>
/// </summary>
internal sealed record ScriptOverrides(SkyOverlay Ground, WaterOverlay Water) {
    internal static readonly ScriptOverrides None = new(new SkyOverlay(), new WaterOverlay());
    private static readonly HashSet<string> Slots = new(StringComparer.Ordinal) { "all", "1", "2", "3", "4" };

    internal bool IsEmpty => Ground.IsEmpty && Water.IsEmpty;

    internal DayCycle ApplyTo(DayCycle cycle) => IsEmpty ? cycle : cycle.WithFrames(Water.ApplyTo, Ground.ApplyTo);

    internal static ScriptOverrides FromLlsd(LlsdValue root) {
        if (root is not LlsdMap map) throw new EnvironmentFormatException("Script overrides are not a map.");
        SkyOverlay all = new(), own = new();
        WaterOverlay water = new();
        foreach (var (key, value) in map.Entries) {
            if (key == "sky") {
                if (value is not LlsdMap sky) throw new EnvironmentFormatException("Script sky overrides are not a map.");
                foreach (var (slot, layer) in sky.Entries) {
                    if (!Slots.Contains(slot) || layer is not LlsdMap values) throw new EnvironmentFormatException("Unknown script override slot.");
                    var overlay = ParseSky(values);
                    if (slot == "all") all = overlay;
                    else if (slot == "1") own = overlay;
                }
            } else if (key == "water") {
                if (value is not LlsdMap values) throw new EnvironmentFormatException("Script water overrides are not a map.");
                double? Real(string name) => values[name] is { } v ? DayCycle.Real(v) : null;
                water = new WaterOverlay(
                    values["water_fog_color"] is { } color ? DayCycle.Color(color) : null, Real("water_fog_density"),
                    values["normal_map"] is { } normalMap ? DayCycle.Id(normalMap) : null,
                    values["wave1_direction"] is { } wave1 ? DayCycle.Pair(wave1) : null,
                    values["wave2_direction"] is { } wave2 ? DayCycle.Pair(wave2) : null,
                    values["normal_scale"] is { } scale ? DayCycle.Color(scale) : null,
                    Real("fresnel_scale"), Real("fresnel_offset"), Real("scale_above"), Real("blur_multiplier"));
            } else throw new EnvironmentFormatException("Unknown script override section.");
        }
        return new ScriptOverrides(all.Under(own), water);
    }

    private static SkyOverlay ParseSky(LlsdMap values) {
        var haze = values["legacy_haze"];
        if (haze != null && haze is not LlsdMap) throw new EnvironmentFormatException("Script legacy_haze override is not a map.");
        var hazeMap = haze as LlsdMap;
        double? Real(LlsdMap source, string key) => source?[key] is { } v ? DayCycle.Real(v) : null;
        Vec3? Color(LlsdMap source, string key) => source?[key] is { } v ? DayCycle.Color(v) : null;
        Quat? Rotation(string key) => values[key] is { } v ? DayCycle.Rotation(v) : null;
        return new SkyOverlay(Rotation("sun_rotation"), Rotation("moon_rotation"), Color(values, "sunlight_color"), Real(values, "moon_brightness"),
            Color(hazeMap, "ambient"), Color(hazeMap, "blue_density"), Color(hazeMap, "blue_horizon"),
            Real(hazeMap, "haze_density"), Real(hazeMap, "haze_horizon"), Real(hazeMap, "density_multiplier"), Real(hazeMap, "distance_multiplier"),
            Real(values, "max_y"), Real(values, "gamma"), Real(values, "cloud_shadow"), Real(values, "reflection_probe_ambiance"), Color(values, "glow"));
    }
}
