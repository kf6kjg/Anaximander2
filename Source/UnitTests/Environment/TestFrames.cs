using System;
using Anaximander.Eep;

namespace UnitTests.Eep;

/// <summary>Frames for the E2/E3 tests, built from the default model so a frame differs from the default only where a test says so.</summary>
internal static class TestFrames {
    /// <summary>The default day cycle with an edit applied to every sky (and water) keyframe: the midday blend, and so the sun, stay the default's.</summary>
    internal static EnvironmentFrame Edited(Func<SkySettings, SkySettings> sky = null, Func<WaterSettings, WaterSettings> water = null) {
        var cycle = HalcyonDefaultEnvironment.DayCycle.WithFrames(w => water?.Invoke(w) ?? w, s => sky?.Invoke(s) ?? s);
        return Finish(EnvironmentFrame.FromCycle(cycle, EnvironmentInputs.None.Hash(), false));
    }

    /// <summary>A frame with exactly one sky (a fixed sun), starting from the default clear day.</summary>
    internal static EnvironmentFrame Fixed(Func<SkySettings, SkySettings> sky, Func<WaterSettings, WaterSettings> water = null) {
        var cycle = new DayCycle(
            new[] { new Keyframe<WaterSettings>(0, water?.Invoke(HalcyonDefaultEnvironment.CalmWater) ?? HalcyonDefaultEnvironment.CalmWater) },
            new[] { new Keyframe<SkySettings>(0, sky(HalcyonDefaultEnvironment.ClearDay)) });
        return Finish(EnvironmentFrame.FromCycle(cycle, EnvironmentInputs.None.Hash(), false));
    }

    private static EnvironmentFrame Finish(EnvironmentFrame frame) => frame.With(isDefault: frame.HasSameValues(EnvironmentFrame.Default));

    internal static Quat Sun(double elevationDegrees) => TestNotation.SunAt(elevationDegrees);

    internal static double ElevationOf(Vec3 direction) => Math.Asin(direction.Z) * 180 / Math.PI;

    /// <summary>The sun straight over the default's elevation but at another azimuth: flat ground is lit exactly as in the default, slopes are not.</summary>
    internal static EnvironmentFrame DefaultElevationOtherAzimuth() {
        double elevation = ElevationOf(EnvironmentFrame.Default.LightDirection);
        return Fixed(sky => sky with {
            SunRotation = Sun(elevation), SunlightColor = EnvironmentFrame.Default.SunlightColor, Ambient = EnvironmentFrame.Default.Ambient,
            CloudShadow = EnvironmentFrame.Default.CloudShadow, BlueDensity = EnvironmentFrame.Default.BlueDensity,
            HazeDensity = EnvironmentFrame.Default.HazeDensity, DensityMultiplier = EnvironmentFrame.Default.DensityMultiplier,
            MaxY = EnvironmentFrame.Default.MaxY, Gamma = EnvironmentFrame.Default.Gamma, MoonBrightness = EnvironmentFrame.Default.MoonBrightness,
        });
    }

    /// <summary>A night with the sun and moon below the horizon and nothing lit: sunlight, ambient, moon brightness and cloud shadow (which brightens the ambient light in the viewer) all zero.</summary>
    internal static EnvironmentFrame PitchBlack() => Fixed(sky => sky with {
        SunRotation = Sun(-40), MoonRotation = Sun(-70), SunlightColor = default, Ambient = default, MoonBrightness = 0, CloudShadow = 0,
        BlueHorizon = new Vec3(0.02, 0.02, 0.04), HazeHorizon = 0.1,
    });

    /// <summary>A dim moonlit night: the moon 40 degrees up in the east.</summary>
    internal static EnvironmentFrame Moonlit(double brightness = 0.5) => Fixed(sky => sky with {
        SunRotation = Sun(-40), MoonRotation = Sun(40), SunlightColor = new Vec3(0.4, 0.45, 0.7), Ambient = new Vec3(0.02, 0.025, 0.05),
        MoonBrightness = brightness, CloudShadow = 0,
    });

    /// <summary>The default sky with the haze fields set so the air is dense: little but the haze colour survives.</summary>
    internal static EnvironmentFrame DenseFog(double densityMultiplier = 0.01, double hazeDensity = 4, double hazeHorizon = 0.6) => Edited(sky => sky with {
        HazeDensity = hazeDensity, HazeHorizon = hazeHorizon, DensityMultiplier = densityMultiplier, DistanceMultiplier = 2,
    });
}
