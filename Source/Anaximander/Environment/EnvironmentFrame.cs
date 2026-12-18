using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Anaximander.Eep;

/// <summary>
/// One region's environment resolved for a still map: the ground sky track (1) and the water track (0) blended at the
/// cycle's midday position, after script overrides. Immutable; directions are unit vectors in region axes (x east, y north,
/// z up); colours are the settings' linear values. See ADR 0033.
/// </summary>
internal sealed class EnvironmentFrame {
    /// <summary>Version of this contract: the fields, their meaning and the resolution rules (midday, overrides, defaults).</summary>
    /// <para>2: the water surface keys (E7, ADR 0050) joined the frame.</para>
    /// <para>3: the sky's <c>reflection_probe_ambiance</c> (value and presence) and <c>glow</c> joined the frame (ADR 0049 amendment).</para>
    /// <para>4: the default frame is the grid's own default day cycle, read from the asset server, with the built-in transcription as its fallback; the fallback now names Halcyon's current ids (ADR 0066).</para>
    internal const int SchemaVersion = 4;
    /// <summary>Two frames whose every value differs by no more than this render the same.</summary>
    internal const double ValueTolerance = 1e-6;

    /// <summary>SHA-256 of the inputs (<see cref="EnvironmentInputs.Hash"/>); identifies what the frame was resolved from. Copied on
    /// construction and immutable, so the shared <see cref="Default"/> frame cannot be changed through it.</summary>
    internal ImmutableArray<byte> SourceHash { get; init; }
    /// <summary>The frame equals Halcyon's shipped default (or nothing was set). Diagnostic only: it changes no pixel (ADR 0049).</summary>
    internal bool IsDefault { get; init; }
    internal Vec3 SunDirection { get; init; }
    internal Vec3 MoonDirection { get; init; }
    internal bool SunUp { get; init; }
    internal bool MoonUp { get; init; }
    /// <summary>The lighting body: the sun if up, else the moon if up, else straight down.</summary>
    internal Vec3 LightDirection { get; init; }
    internal Vec3 SunlightColor { get; init; }
    internal double MoonBrightness { get; init; }
    internal Vec3 Ambient { get; init; }
    internal double Gamma { get; init; }
    internal double CloudShadow { get; init; }
    internal Vec3 BlueDensity { get; init; }
    internal Vec3 BlueHorizon { get; init; }
    internal double HazeDensity { get; init; }
    internal double HazeHorizon { get; init; }
    internal double DensityMultiplier { get; init; }
    internal double DistanceMultiplier { get; init; }
    internal double MaxY { get; init; }
    internal Vec3 WaterFogColor { get; init; }
    internal double WaterFogDensity { get; init; }
    /// <summary>The water surface keys at midday (E7, ADR 0050), the normal maps' blend included.</summary>
    internal WaterWaves WaterWaves { get; init; } = WaterWaves.HalcyonCalm;
    /// <summary>The sky's <c>reflection_probe_ambiance</c> at midday (0 when absent) and whether the sky stores the key.</summary>
    internal double ProbeAmbiance { get; init; }
    internal bool ProbePresent { get; init; } = true;
    /// <summary>The sky's <c>glow</c> (size, unused, focus).</summary>
    internal Vec3 Glow { get; init; } = SkySettings.DefaultGlow;
    /// <summary>Which of the viewer's lighting and display paths this sky takes (ADR 0049 amendment).</summary>
    internal LightingPath Path => !ProbePresent ? LightingPath.Classic : ProbeAmbiance > 0 ? LightingPath.Hdr : LightingPath.Legacy;
    /// <summary>Diagnostic: the day-cycle position used.</summary>
    internal double DayPosition { get; init; }
    /// <summary>Diagnostic: always 1, the ground track.</summary>
    internal int SkyTrack { get; init; } = 1;
    /// <summary>Diagnostic: script overrides contributed.</summary>
    internal bool OverridesApplied { get; init; }

    private static readonly Lazy<EnvironmentFrame> DefaultFrame = new(() => {
        var frame = FromCycle(HalcyonDefaultEnvironment.DayCycle, EnvironmentInputs.None.Hash(), overridesApplied: false);
        return frame.With(isDefault: true);
    });

    /// <summary>The embedded provisional default: Halcyon's shipped default cycle resolved by the same rules (ADR 0033).</summary>
    internal static EnvironmentFrame Default => DefaultFrame.Value;

    internal static EnvironmentFrame FromCycle(DayCycle cycle, byte[] sourceHash, bool overridesApplied) {
        double position = DayCycleBlender.MiddayPosition(cycle);
        var sky = DayCycleBlender.Sky(cycle, position);
        var water = DayCycleBlender.Water(cycle, position);
        var sun = sky.SunRotation.RotatedXAxis();
        var moon = sky.MoonRotation.RotatedXAxis();
        bool sunUp = sun.Z >= 0, moonUp = moon.Z >= 0;
        var frame = new EnvironmentFrame {
            SourceHash = ImmutableArray.Create(sourceHash), SunDirection = sun, MoonDirection = moon, SunUp = sunUp, MoonUp = moonUp,
            LightDirection = sunUp ? sun : moonUp ? moon : new Vec3(0, 0, -1),
            SunlightColor = sky.SunlightColor, MoonBrightness = sky.MoonBrightness, Ambient = sky.Ambient, Gamma = sky.Gamma,
            CloudShadow = sky.CloudShadow, BlueDensity = sky.BlueDensity, BlueHorizon = sky.BlueHorizon, HazeDensity = sky.HazeDensity,
            HazeHorizon = sky.HazeHorizon, DensityMultiplier = sky.DensityMultiplier, DistanceMultiplier = sky.DistanceMultiplier,
            MaxY = sky.MaxY, WaterFogColor = water.FogColor, WaterFogDensity = water.FogDensity, WaterWaves = water.Waves, DayPosition = position,
            ProbeAmbiance = sky.ProbeAmbiance, ProbePresent = sky.ProbePresent, Glow = sky.Glow,
            OverridesApplied = overridesApplied,
        };
        return frame;
    }

    internal EnvironmentFrame With(bool isDefault) => With(isDefault, 0);

    /// <summary>
    /// This frame with its sun and moon turned about the vertical so the lighting body stands in the east (ADR 0080): a yaw-averaged grade
    /// (ADR 0057) of it is the same whatever the body's azimuth, to the bit, so a plant's light is a function of the body's height alone.
    /// </summary>
    internal EnvironmentFrame TurnedToEast() {
        double turn = LightDirection.X == 0 && LightDirection.Y == 0 ? 0 : -Math.Atan2(LightDirection.Y, LightDirection.X);
        return turn == 0 ? this : With(IsDefault, turn);
    }

    private EnvironmentFrame With(bool isDefault, double turn) => new() {
        SourceHash = SourceHash, IsDefault = isDefault, SunDirection = Turn(SunDirection, turn), MoonDirection = Turn(MoonDirection, turn), SunUp = SunUp,
        MoonUp = MoonUp, LightDirection = Turn(LightDirection, turn), SunlightColor = SunlightColor, MoonBrightness = MoonBrightness, Ambient = Ambient,
        Gamma = Gamma, CloudShadow = CloudShadow, BlueDensity = BlueDensity, BlueHorizon = BlueHorizon, HazeDensity = HazeDensity,
        HazeHorizon = HazeHorizon, DensityMultiplier = DensityMultiplier, DistanceMultiplier = DistanceMultiplier, MaxY = MaxY,
        WaterFogColor = WaterFogColor, WaterFogDensity = WaterFogDensity, WaterWaves = WaterWaves, DayPosition = DayPosition, SkyTrack = SkyTrack,
        ProbeAmbiance = ProbeAmbiance, ProbePresent = ProbePresent, Glow = Glow,
        OverridesApplied = OverridesApplied,
    };

    private static Vec3 Turn(Vec3 v, double turn) {
        if (turn == 0) return v;
        double c = Math.Cos(turn), s = Math.Sin(turn);
        return new Vec3(v.X * c - v.Y * s, v.X * s + v.Y * c, v.Z);
    }

    /// <summary>Every value that affects rendering agrees within <see cref="ValueTolerance"/>. Hash, position and diagnostics are
    /// not compared: two cycles that resolve to the same values render the same.</summary>
    internal bool HasSameValues(EnvironmentFrame other) {
        const double e = ValueTolerance;
        static bool Near(double a, double b) => Math.Abs(a - b) <= e;
        return SunDirection.Near(other.SunDirection, e) && MoonDirection.Near(other.MoonDirection, e) && SunUp == other.SunUp
            && MoonUp == other.MoonUp && LightDirection.Near(other.LightDirection, e) && SunlightColor.Near(other.SunlightColor, e)
            && Near(MoonBrightness, other.MoonBrightness) && Ambient.Near(other.Ambient, e) && Near(Gamma, other.Gamma)
            && Near(CloudShadow, other.CloudShadow) && BlueDensity.Near(other.BlueDensity, e) && BlueHorizon.Near(other.BlueHorizon, e)
            && Near(HazeDensity, other.HazeDensity) && Near(HazeHorizon, other.HazeHorizon)
            && Near(DensityMultiplier, other.DensityMultiplier) && Near(DistanceMultiplier, other.DistanceMultiplier)
            && Near(MaxY, other.MaxY) && WaterFogColor.Near(other.WaterFogColor, e) && Near(WaterFogDensity, other.WaterFogDensity)
            && WaterWaves.Near(other.WaterWaves, e) && Near(ProbeAmbiance, other.ProbeAmbiance) && ProbePresent == other.ProbePresent
            && Glow.Near(other.Glow, e);
    }
}

/// <summary>The region row's text inputs. A column that was NULL, or over the size limit and not transferred, has null text.</summary>
internal sealed record EnvironmentInputs(string DayCycle, string ScriptOverrides, long? DayCycleOversizeBytes = null, long? ScriptOverridesOversizeBytes = null) {
    internal static readonly EnvironmentInputs None = new(null, null);

    internal bool IsEmpty => DayCycle == null && ScriptOverrides == null && DayCycleOversizeBytes == null && ScriptOverridesOversizeBytes == null;

    /// <summary>
    /// SHA-256 of the schema version and each input's state and exact text. Content is hashed, not <c>env_version</c> or
    /// <c>updated</c>, which change without changing the picture and can fall after a restored backup. <c>day_length</c> and
    /// <c>day_offset</c> do not affect a midday frame and are excluded; <c>track_alt*</c> are excluded while track 1 is always used.
    /// </summary>
    internal byte[] Hash() {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes($"anax-eep-region-environment/{EnvironmentFrame.SchemaVersion}\n"));
        Append(hash, DayCycle, DayCycleOversizeBytes);
        Append(hash, ScriptOverrides, ScriptOverridesOversizeBytes);
        return hash.GetHashAndReset();
    }

    private static void Append(IncrementalHash hash, string text, long? oversize) {
        Span<byte> header = stackalloc byte[9];
        if (text != null) {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            header[0] = 1; BinaryPrimitives.WriteInt64LittleEndian(header[1..], bytes.Length);
            hash.AppendData(header); hash.AppendData(bytes);
        } else {
            header[0] = oversize == null ? (byte)0 : (byte)2; BinaryPrimitives.WriteInt64LittleEndian(header[1..], oversize ?? 0);
            hash.AppendData(header);
        }
    }
}

/// <summary>
/// Fixed-layout binary form of a frame, for a cache or published metadata: magic <c>AXEF</c>, schema version, flags, sky
/// track, 34 little-endian doubles, the water surface (two 16-byte map ids and 14 doubles), the probe ambiance and glow (4 doubles; flag 16 is
/// the probe key's presence) and the 32-byte source hash. Decoding validates length, version, finiteness, unit
/// directions, derived flags and ranges; anything else is <see cref="InvalidDataException"/>.
/// </summary>
internal static class EnvironmentFrameCodec {
    internal const int EncodedBytes = 4 + 4 + 1 + 4 + 34 * 8 + 2 * 16 + 14 * 8 + 4 * 8 + 32;
    private static ReadOnlySpan<byte> Magic => "AXEF"u8;

    internal static byte[] Encode(EnvironmentFrame frame) {
        var bytes = new byte[EncodedBytes];
        Magic.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), EnvironmentFrame.SchemaVersion);
        bytes[8] = (byte)((frame.IsDefault ? 1 : 0) | (frame.SunUp ? 2 : 0) | (frame.MoonUp ? 4 : 0) | (frame.OverridesApplied ? 8 : 0) | (frame.ProbePresent ? 16 : 0));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), frame.SkyTrack);
        int offset = 13;
        void Put(double value) { BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset), value); offset += 8; }
        void Put3(Vec3 value) { Put(value.X); Put(value.Y); Put(value.Z); }
        Put(frame.DayPosition); Put3(frame.SunDirection); Put3(frame.MoonDirection); Put3(frame.LightDirection);
        Put3(frame.SunlightColor); Put(frame.MoonBrightness); Put3(frame.Ambient); Put(frame.Gamma); Put(frame.CloudShadow);
        Put3(frame.BlueDensity); Put3(frame.BlueHorizon); Put(frame.HazeDensity); Put(frame.HazeHorizon);
        Put(frame.DensityMultiplier); Put(frame.DistanceMultiplier); Put(frame.MaxY); Put3(frame.WaterFogColor); Put(frame.WaterFogDensity);
        var w = frame.WaterWaves;
        w.NormalMap.TryWriteBytes(bytes.AsSpan(offset)); offset += 16;
        w.NextNormalMap.TryWriteBytes(bytes.AsSpan(offset)); offset += 16;
        Put(w.NormalBlend); Put(w.Wave1.X); Put(w.Wave1.Y); Put(w.Wave2.X); Put(w.Wave2.Y); Put3(w.NormalScale);
        Put(w.FresnelScale); Put(w.FresnelOffset); Put(w.ScaleAbove); Put(w.BlurMultiplier);
        Put(frame.ProbeAmbiance); Put3(frame.Glow);
        if (frame.SourceHash.IsDefault || frame.SourceHash.Length != 32) throw new InvalidDataException("A frame needs a 32-byte source hash.");
        frame.SourceHash.AsSpan().CopyTo(bytes.AsSpan(offset));
        return bytes;
    }

    internal static EnvironmentFrame Decode(ReadOnlySpan<byte> bytes) {
        if (bytes.Length != EncodedBytes || !bytes[..4].SequenceEqual(Magic)) throw new InvalidDataException("Not an environment frame.");
        if (BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != EnvironmentFrame.SchemaVersion) throw new InvalidDataException("Unknown environment frame version.");
        byte flags = bytes[8];
        if ((flags & ~0x1f) != 0) throw new InvalidDataException("Unknown environment frame flags.");
        if (BinaryPrimitives.ReadInt32LittleEndian(bytes[9..]) != 1) throw new InvalidDataException("Unsupported environment sky track.");
        int offset = 13;
        byte[] data = bytes.ToArray();
        double Get() {
            double value = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(offset)); offset += 8;
            if (!double.IsFinite(value)) throw new InvalidDataException("Non-finite environment frame value.");
            return value;
        }
        Vec3 Get3() => new(Get(), Get(), Get());
        Vec3 Unit() {
            var v = Get3();
            if (Math.Abs(v.Length - 1) > 1e-6) throw new InvalidDataException("Environment frame direction is not a unit vector.");
            return v;
        }
        double Range(double value, double min, double max) =>
            value >= min && value <= max ? value : throw new InvalidDataException("Environment frame value out of range.");
        Vec3 Color(Vec3 value, double max) { Range(value.X, 0, max); Range(value.Y, 0, max); Range(value.Z, 0, max); return value; }
        Guid Id() { var id = new Guid(data.AsSpan(offset, 16)); offset += 16; return id; }
        WaterWaves Waves() {
            Guid map = Id(), next = Id();
            double blend = Range(Get(), 0, 1);
            var wave1 = new Vec3(Range(Get(), -20, 20), Range(Get(), -20, 20), 0);
            var wave2 = new Vec3(Range(Get(), -20, 20), Range(Get(), -20, 20), 0);
            return new WaterWaves(map, next, blend, wave1, wave2, Color(Get3(), 10), Range(Get(), 0, 1), Range(Get(), 0, 1), Range(Get(), 0, 3),
                Range(Get(), -0.5, 0.5));
        }

        var frame = new EnvironmentFrame {
            IsDefault = (flags & 1) != 0, SunUp = (flags & 2) != 0, MoonUp = (flags & 4) != 0, OverridesApplied = (flags & 8) != 0,
            DayPosition = Range(Get(), 0, 1), SunDirection = Unit(), MoonDirection = Unit(), LightDirection = Unit(),
            SunlightColor = Color(Get3(), 3), MoonBrightness = Range(Get(), 0, 1), Ambient = Color(Get3(), 3), Gamma = Range(Get(), 0, 20),
            CloudShadow = Range(Get(), 0, 1), BlueDensity = Color(Get3(), 3), BlueHorizon = Color(Get3(), 3), HazeDensity = Range(Get(), 0, 5),
            HazeHorizon = Range(Get(), 0, 5), DensityMultiplier = Range(Get(), 0.0000001, 2), DistanceMultiplier = Range(Get(), 0.0001, 1000),
            MaxY = Range(Get(), 0, 10000), WaterFogColor = Color(Get3(), 1), WaterFogDensity = Range(Get(), 0.001, 100),
            WaterWaves = Waves(), ProbePresent = (flags & 16) != 0, ProbeAmbiance = Range(Get(), 0, 10),
            Glow = new Vec3(Range(Get(), 0.2, 40), Get(), Range(Get(), -10, 10)),
            SourceHash = ImmutableArray.Create(data, offset, 32),
        };
        var expectedLight = frame.SunUp ? frame.SunDirection : frame.MoonUp ? frame.MoonDirection : new Vec3(0, 0, -1);
        if (frame.SunUp != frame.SunDirection.Z >= 0 || frame.MoonUp != frame.MoonDirection.Z >= 0 || frame.LightDirection != expectedLight)
            throw new InvalidDataException("Environment frame lighting flags are inconsistent.");
        return frame;
    }
}

/// <summary>
/// The viewer's path for a sky (ADR 0049 amendment), chosen by its <c>reflection_probe_ambiance</c>: <see cref="Classic"/> when the key is absent
/// (<c>canAutoAdjust</c>, <c>llsettingssky.cpp</c> 1177-1185; with the default <c>RenderSkyAutoAdjustLegacy</c> 0 that is classic mode,
/// <c>llsettingsvo.cpp</c> 810), <see cref="Legacy"/> when it is 0 (Halcyon's default skies), <see cref="Hdr"/> above 0.
/// </summary>
internal enum LightingPath { Legacy, Classic, Hdr }
