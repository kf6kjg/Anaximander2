using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Anaximander.Eep;

namespace UnitTests.Eep;

/// <summary>Test-only LLSD notation writer in Halcyon's stored style (no header, no whitespace, single quotes, r reals).</summary>
internal static class TestNotation {
    internal sealed class Map : List<KeyValuePair<string, object>> {
        internal void Add(string key, object value) => Add(new KeyValuePair<string, object>(key, value));
    }

    internal static string Write(object value) {
        var builder = new StringBuilder();
        Append(builder, value);
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, object value) {
        switch (value) {
            case null: builder.Append('!'); break;
            case Map map:
                builder.Append('{');
                for (int i = 0; i < map.Count; ++i) {
                    if (i > 0) builder.Append(',');
                    Quoted(builder, map[i].Key); builder.Append(':'); Append(builder, map[i].Value);
                }
                builder.Append('}');
                break;
            case string text: Quoted(builder, text); break;
            case double real: builder.Append('r').Append(real.ToString("R", CultureInfo.InvariantCulture)); break;
            case int integer: builder.Append('i').Append(integer.ToString(CultureInfo.InvariantCulture)); break;
            case bool flag: builder.Append(flag ? '1' : '0'); break;
            case Guid id: builder.Append('u').Append(id.ToString("D")); break;
            case System.Collections.IEnumerable items:
                builder.Append('[');
                bool first = true;
                foreach (var item in items) { if (!first) builder.Append(','); first = false; Append(builder, item); }
                builder.Append(']');
                break;
            default: throw new ArgumentException($"Unsupported {value.GetType()}");
        }
    }

    private static void Quoted(StringBuilder builder, string text) =>
        builder.Append('\'').Append(text.Replace("\\", "\\\\").Replace("'", "\\'")).Append('\'');

    internal static object[] Vector(Vec3 v, bool alpha = false) => alpha ? new object[] { v.X, v.Y, v.Z, 0d } : new object[] { v.X, v.Y, v.Z };
    internal static object[] Rotation(Quat q) => new object[] { q.X, q.Y, q.Z, q.W };

    internal static Map Sky(string name, SkySettings sky) {
        var map = new Map {
            { "type", "sky" }, { "name", name }, { "sun_rotation", Rotation(sky.SunRotation) }, { "moon_rotation", Rotation(sky.MoonRotation) },
            { "moon_brightness", sky.MoonBrightness }, { "sunlight_color", Vector(sky.SunlightColor, alpha: true) },
            { "gamma", sky.Gamma }, { "max_y", sky.MaxY }, { "cloud_shadow", sky.CloudShadow }, { "glow", Vector(sky.Glow, alpha: true) },
            { "legacy_haze", new Map {
                { "ambient", Vector(sky.Ambient) }, { "blue_density", Vector(sky.BlueDensity) }, { "blue_horizon", Vector(sky.BlueHorizon) },
                { "density_multiplier", sky.DensityMultiplier }, { "distance_multiplier", sky.DistanceMultiplier },
                { "haze_density", sky.HazeDensity }, { "haze_horizon", sky.HazeHorizon } } },
        };
        // The viewer erases the key from a sky it can auto-adjust (llsettingssky.cpp 1267-1269): written only when the sky has it.
        if (sky.ProbePresent) map.Add("reflection_probe_ambiance", sky.ProbeAmbiance);
        return map;
    }

    internal static Map Water(string name, WaterSettings water) => new() {
        { "type", "water" }, { "name", name }, { "water_fog_color", Vector(water.FogColor) }, { "water_fog_density", water.FogDensity },
    };

    internal static Map Keyframe(double position, string name) => new() { { "key_keyframe", position }, { "key_name", name } };

    /// <summary>A whole day cycle of the given model: frames named by index, empty tracks 2 to 4.</summary>
    internal static Map Cycle(DayCycle cycle, string name = "Test Day") {
        var frames = new Map();
        var water = cycle.Water.Select((k, i) => { frames.Add($"water:{i}", Water($"w{i}", k.Frame)); return Keyframe(k.Position, $"water:{i}"); }).ToArray();
        var sky = cycle.Sky.Select((k, i) => { frames.Add($"sky:{i}", Sky($"s{i}", k.Frame)); return Keyframe(k.Position, $"sky:{i}"); }).ToArray();
        return new Map {
            { "type", "daycycle" }, { "name", name },
            { "tracks", new object[] { water, sky, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<object>() } },
            { "frames", frames },
        };
    }

    internal static Quat SunAt(double elevationDegrees) {
        double half = elevationDegrees * Math.PI / 360;
        return new Quat(0, -Math.Sin(half), 0, Math.Cos(half));
    }
}
