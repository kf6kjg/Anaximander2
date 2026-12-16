using System;
using System.Linq;
using Anaximander.Eep;

namespace UnitTests.Eep;

/// <summary>The fixed look salt the tests use (the production salt is a private, random, per-installation secret, ADR 0069).</summary>
internal static class TestSalt {
    internal static readonly LookSalt Value = new(Enumerable.Range(1, LookSalt.Size).Select(i => (byte)(i * 7)).ToArray());
    /// <summary>Another salt, to show that the salt matters.</summary>
    internal static readonly LookSalt Other = new(Enumerable.Range(1, LookSalt.Size).Select(i => (byte)(i * 13 + 5)).ToArray());
}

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

    /// <summary>A body at an elevation and an azimuth (degrees, 0 = east, 90 = north, counterclockwise from above): the x axis lifted by the elevation, then turned about z.</summary>
    internal static Quat Body(double elevationDegrees, double azimuthDegrees) {
        var up = Sun(elevationDegrees);
        double half = azimuthDegrees * Math.PI / 360, sin = Math.Sin(half), cos = Math.Cos(half);
        // yaw (0, 0, sin, cos) times up: rotate by up first, then by the yaw.
        return new Quat(
            cos * up.X - sin * up.Y,
            cos * up.Y + sin * up.X,
            cos * up.Z + sin * up.W,
            cos * up.W - sin * up.Z);
    }

    /// <summary>The unit vector toward a body at the given elevation and azimuth (degrees; 0 = east, 90 = north).</summary>
    internal static Vec3 Toward(double elevationDegrees, double azimuthDegrees) {
        double e = elevationDegrees * Math.PI / 180, a = azimuthDegrees * Math.PI / 180;
        return new Vec3(Math.Cos(e) * Math.Cos(a), Math.Cos(e) * Math.Sin(a), Math.Sin(e));
    }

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
