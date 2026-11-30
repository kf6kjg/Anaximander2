using System.Collections.Immutable;

namespace Anaximander.Eep;

/// <summary>
/// PROVISIONAL, not verified against a live Halcyon. The parameter values Anaximander2 needs from Halcyon's shipped default
/// day cycle, which a NULL <c>region_environment.day_cycle</c> stands for and which the database never contains.
/// <para>
/// Source: Halcyon <c>DefaultEnvironments.DefaultDayCycle()</c> as shipped in <c>bin/assets/EnvironmentPresetsAssetSet/halcyon-day.llsd</c>
/// (asset <c>daycycle:halcyon-day:2</c>, id <see cref="AssetId"/>) at Halcyon <c>d881bc44cd9d010b3a6a43bf8859d4a487c60a95</c>,
/// read 2026-11-28 (docs/execution/brief-04-eep-evidence.md section 1). Only the numbers of the keys a map uses are
/// transcribed, as values; no Halcyon code or file is copied. Halcyon is BSD-3-Clause (Copyright (c) 2015, InWorldz Inc.).
/// </para>
/// Halcyon's rule is that a changed default gets a new asset id; a NULL row cannot reveal that, so a newer Halcyon default is
/// not followed until these values and <see cref="AssetId"/> are updated together (and <see cref="EnvironmentFrame.SchemaVersion"/>
/// raised).
/// </summary>
internal static class HalcyonDefaultEnvironment {
    internal const string AssetId = "44928d3b-c6de-5c5f-8d76-7c349e8cf782";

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
    /// Halcyon Calm Water: fog colour and density as above, and the surface keys of <c>bin/assets/EnvironmentAssetSet/calm-water.llsd</c>
    /// and <c>DefaultEnvironments.CalmWater()</c> at Halcyon <c>b8677802</c> (unchanged at <c>df93e6fd</c>), in <see cref="WaterWaves.HalcyonCalm"/>:
    /// blur_multiplier 0.04, fresnel_offset 0.5, fresnel_scale 0.4, normal_map <c>60c1bc21-3363-5e73-a52b-06e527c48a78</c>, normal_scale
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
