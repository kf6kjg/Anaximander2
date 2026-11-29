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
        Lerp(a.MaxY, b.MaxY, t), Lerp(a.Gamma, b.Gamma, t), Lerp(a.CloudShadow, b.CloudShadow, t));

    internal static double Lerp(double a, double b, double t) => a + (b - a) * t;
    internal static double Clamp(double value, double min, double max) => Math.Clamp(value, min, max);
    internal static Vec3 Color(Vec3 value, double max) => value.Clamp(0, max);
    private static Quat Normalized(Quat q) => Quat.TryNormalize(q.X, q.Y, q.Z, q.W) ?? throw new EnvironmentFormatException("Zero-length rotation.");
}

/// <summary>The water keys a static map uses (Firestorm 26.5.0 <c>llsettingswater.cpp</c>: colour 0..1, density 0.001..100).</summary>
internal sealed record WaterSettings(Vec3 FogColor, double FogDensity) {
    internal static WaterSettings Create(Vec3 fogColor, double fogDensity) => new(fogColor.Clamp(0, 1), Math.Clamp(fogDensity, 0.001, 100));
    internal static WaterSettings Blend(WaterSettings a, WaterSettings b, double t) =>
        new(Vec3.Lerp(a.FogColor, b.FogColor, t), SkySettings.Lerp(a.FogDensity, b.FogDensity, t));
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
        return SkySettings.Create(
            Rotation(Required(frame, "sun_rotation")), Rotation(Required(frame, "moon_rotation")),
            Color(Required(frame, "sunlight_color")), OptionalReal(frame["moon_brightness"], SkySettings.DefaultMoonBrightness),
            OptionalColor(Haze("ambient"), SkySettings.DefaultAmbient), OptionalColor(Haze("blue_density"), SkySettings.DefaultBlueDensity),
            OptionalColor(Haze("blue_horizon"), SkySettings.DefaultBlueHorizon),
            OptionalReal(Haze("haze_density"), SkySettings.DefaultHazeDensity), OptionalReal(Haze("haze_horizon"), SkySettings.DefaultHazeHorizon),
            OptionalReal(Haze("density_multiplier"), SkySettings.DefaultDensityMultiplier),
            OptionalReal(Haze("distance_multiplier"), SkySettings.DefaultDistanceMultiplier),
            Real(Required(frame, "max_y")), Real(Required(frame, "gamma")), Real(Required(frame, "cloud_shadow")));
    }

    internal static WaterSettings ParseWater(LlsdMap frame) {
        if (frame["type"] is not LlsdString { Value: "water" }) throw new EnvironmentFormatException("The water track names a frame that is not water.");
        return WaterSettings.Create(Color(Required(frame, "water_fog_color")), Real(Required(frame, "water_fog_density")));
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
        double? DensityMultiplier = null, double? DistanceMultiplier = null, double? MaxY = null, double? Gamma = null, double? CloudShadow = null) {
    internal bool IsEmpty => this == new SkyOverlay();

    /// <summary>This layer with <paramref name="top"/>'s keys on top (Halcyon merges <c>all</c>, then the track's own slot).</summary>
    internal SkyOverlay Under(SkyOverlay top) => new(top.SunRotation ?? SunRotation, top.MoonRotation ?? MoonRotation,
        top.SunlightColor ?? SunlightColor, top.MoonBrightness ?? MoonBrightness, top.Ambient ?? Ambient, top.BlueDensity ?? BlueDensity,
        top.BlueHorizon ?? BlueHorizon, top.HazeDensity ?? HazeDensity, top.HazeHorizon ?? HazeHorizon,
        top.DensityMultiplier ?? DensityMultiplier, top.DistanceMultiplier ?? DistanceMultiplier, top.MaxY ?? MaxY,
        top.Gamma ?? Gamma, top.CloudShadow ?? CloudShadow);

    internal SkySettings ApplyTo(SkySettings frame) => IsEmpty ? frame : SkySettings.Create(SunRotation ?? frame.SunRotation, MoonRotation ?? frame.MoonRotation,
        SunlightColor ?? frame.SunlightColor, MoonBrightness ?? frame.MoonBrightness, Ambient ?? frame.Ambient, BlueDensity ?? frame.BlueDensity,
        BlueHorizon ?? frame.BlueHorizon, HazeDensity ?? frame.HazeDensity, HazeHorizon ?? frame.HazeHorizon,
        DensityMultiplier ?? frame.DensityMultiplier, DistanceMultiplier ?? frame.DistanceMultiplier, MaxY ?? frame.MaxY,
        Gamma ?? frame.Gamma, CloudShadow ?? frame.CloudShadow);
}

internal sealed record WaterOverlay(Vec3? FogColor = null, double? FogDensity = null) {
    internal bool IsEmpty => FogColor == null && FogDensity == null;
    internal WaterSettings ApplyTo(WaterSettings frame) => IsEmpty ? frame : WaterSettings.Create(FogColor ?? frame.FogColor, FogDensity ?? frame.FogDensity);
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
                water = new WaterOverlay(
                    values["water_fog_color"] is { } color ? DayCycle.Color(color) : null,
                    values["water_fog_density"] is { } density ? DayCycle.Real(density) : null);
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
            Real(values, "max_y"), Real(values, "gamma"), Real(values, "cloud_shadow"));
    }
}
