using System.Collections.Immutable;

namespace Anaximander.Eep;

/// <summary>
/// The built-in FALLBACK for the grid's default day cycle (ADR 0066). The grid is the source: Halcyon serves its default day cycle as a library
/// asset under a fixed id (<see cref="AssetId"/>), which <see cref="GridDefaultEnvironment"/> reads through the asset server, so a region with
/// no environment row resolves to what the grid says. These values are used only when that asset cannot be read (no asset source, missing,
/// unreadable or unusable), and every such use logs a warning naming why.
/// <para>
/// Transcribed from Halcyon <c>DefaultEnvironments.DefaultDayCycle()</c> as shipped in <c>bin/assets/EnvironmentPresetsAssetSet/halcyon-day.llsd</c>
/// (asset <c>daycycle:halcyon-day</c>, id <see cref="AssetId"/>) at Halcyon <c>d1dbe379d</c>, read 2026-12-15 (every sky and water value
/// unchanged since the first transcription of 2026-11-28, docs/evidence/environment-settings.md section 1; only the ids changed, in Halcyon
/// <c>a908d62ee</c>, 2026-11-30, which dropped the revision from every asset name: the day cycle <c>44928d3b-...</c> is now
/// <see cref="AssetId"/> and the water normal map <c>60c1bc21-...</c> is <see cref="WaterWaves.HalcyonNormalMap"/>). Only the numbers of the keys a
/// map uses are transcribed, as values; no Halcyon code or file is copied. Halcyon is BSD-3-Clause (Copyright (c) 2015, InWorldz Inc.).
/// </para>
/// A fallback cannot follow a changed Halcyon default: when these values or <see cref="AssetId"/> change, update them together and raise
/// <see cref="EnvironmentFrame.SchemaVersion"/>.
/// </summary>
internal static class HalcyonDefaultEnvironment {
    /// <summary>Halcyon's default day cycle asset (<c>DefaultEnvironments.DayCycleAssetId</c>, a version 5 UUID of a fixed name inside Halcyon's namespace,
    /// so it is the same on every grid and every build). It is also the <c>day_asset</c> Halcyon reports for a region with no day cycle of its own.</summary>
    internal const string AssetId = "9d9d1bce-5423-5afe-b01a-ef4cef2cca61";

    private static SkySettings Sky(Quat sun, Quat moon, double moonBrightness, Vec3 sunlight, Vec3 ambient, Vec3 blueDensity,
            Vec3 blueHorizon, double hazeDensity, double hazeHorizon) =>
        // Shared by all four frames: density_multiplier 0.0002, distance_multiplier 0.8, max_y 1500, gamma 1, cloud_shadow 0.2699, glow (4, 0.002, -0.45), reflection_probe_ambiance 0.
        SkySettings.Create(sun, moon, sunlight, moonBrightness, ambient, blueDensity, blueHorizon, hazeDensity, hazeHorizon,
            0.0002, 0.8, 1500, 1, 0.2699) with { ProbeAmbiance = 0, ProbePresent = true, Glow = HalcyonGlow };

    /// <summary>Every sky of the default day stores <c>glow</c> (4, 0.002, -0.45) and <c>reflection_probe_ambiance</c> 0 (Halcyon
    /// <c>DefaultEnvironments.cs</c> 328 and 342, <c>halcyon-day.llsd</c>).</summary>
    internal static readonly Vec3 HalcyonGlow = new(4, 0.002, -0.45);

    internal static readonly SkySettings Sunrise = Sky(new(0, -0.045681, 0.173574, 0.983761), new(0, 0.25038, -0.951365, 0.179484), 0.2,
        new(1.45, 0.95, 0.6), new(0.55, 0.45, 0.45), new(0.3, 0.38, 0.62), new(0.7, 0.52, 0.45), 0.8, 0.3);
    internal static readonly SkySettings ClearDay = Sky(new(0, -0.589396, 0.067153, 0.805048), new(0, 0.799873, -0.091134, 0.593209), 0,
        new(0.95, 0.94, 0.9), new(0.82, 0.88, 1), new(0.22, 0.42, 0.76), new(0.42, 0.56, 0.82), 0.7, 0.2);
    internal static readonly SkySettings Sunset = Sky(new(0, -0.25038, -0.951365, 0.179484), new(0, 0.045681, 0.173574, 0.983761), 0.2,
        new(1.4, 0.8, 0.45), new(0.5, 0.4, 0.45), new(0.28, 0.33, 0.58), new(0.72, 0.45, 0.38), 0.8, 0.32);
    internal static readonly SkySettings Night = Sky(new(0, 0.707107, 0, 0.707107), new(0, -0.707107, 0, 0.707107), 0.5,
        new(0.1, 0.12, 0.22), new(0.08, 0.1, 0.2), new(0.03, 0.05, 0.12), new(0.05, 0.07, 0.16), 0.4, 0.1);
    /// <summary>
    /// Halcyon Calm Water: fog colour and density as above, and the surface keys of <c>bin/assets/EnvironmentPresetsAssetSet/calm-water.llsd</c>
    /// and <c>DefaultEnvironments.CalmWater()</c> at Halcyon <c>d1dbe379d</c> (the same values at <c>b8677802</c>), in <see cref="WaterWaves.HalcyonCalm"/>:
    /// blur_multiplier 0.04, fresnel_offset 0.5, fresnel_scale 0.4, normal_map <see cref="WaterWaves.HalcyonNormalMap"/>, normal_scale
    /// (2, 2, 2), scale_above 0.03, wave1_direction (1.05, -0.42), wave2_direction (1.1, -1.16). <c>underwater_fog_mod</c>, <c>scale_below</c>
    /// and <c>transparent_texture</c> only matter under water or for opaque water and are not used by a map (ADR 0050).
    /// </summary>
    internal static readonly WaterSettings CalmWater = WaterSettings.Create(new(0.03, 0.18, 0.28), 2, WaterWaves.HalcyonCalm);

    /// <summary>Water track: one keyframe at 0. Ground track: sunrise 0, clear day 0.25, sunset 0.5, night 0.75.</summary>
    /// <remarks>The tracks are <see cref="ImmutableArray{T}"/>, so this shared static cannot be altered through its lists.</remarks>
    internal static readonly DayCycle DayCycle = new(
        ImmutableArray.Create(new Keyframe<WaterSettings>(0, CalmWater)),
        ImmutableArray.Create(new Keyframe<SkySettings>(0, Sunrise), new Keyframe<SkySettings>(0.25, ClearDay),
            new Keyframe<SkySettings>(0.5, Sunset), new Keyframe<SkySettings>(0.75, Night)));
}
