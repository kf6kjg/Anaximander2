using System;
using System.Collections.Generic;

namespace Anaximander.Eep;

/// <summary>
/// Viewer day-cycle playback at one position (Firestorm 26.5.0 <c>llenvironment.cpp</c> track blending, re-implemented from
/// its described semantics): <c>before</c> is the last keyframe at or below the position (wrapping to the last), <c>after</c>
/// the first above it (wrapping to the first); the span wraps across 1; one keyframe plays alone.
/// </summary>
internal static class DayCycleBlender {
    /// <summary>Grid of the midday search (owner decision, Brief 04: about 256 samples, ties to the lowest position).</summary>
    internal const int MiddaySamples = 256;
    /// <summary>The position used when the ground-track sun never rises or never moves (the Windlight convention).</summary>
    internal const double FallbackPosition = 0.5;
    /// <summary>A sun whose vertical component varies by no more than this over the cycle "never moves".</summary>
    internal const double FixedSunSpread = 1e-9;

    internal static T At<T>(IReadOnlyList<Keyframe<T>> track, double position, Func<T, T, double, T> blend) {
        if (track.Count == 0) throw new ArgumentException("Empty track.", nameof(track));
        if (track.Count == 1) return track[0].Frame;
        // Defaults are the wrapped bracket: below the first keyframe, before is the last; above the last, after is the first.
        int before = track.Count - 1, after = 0;
        for (int i = 0; i < track.Count; ++i) {
            if (track[i].Position <= position) before = i;
            else { after = i; break; }
        }
        double start = track[before].Position, end = track[after].Position;
        double span = start < end ? end - start : start > end ? 1 - (start - end) : 1;
        double offset = position < start ? position + 1 - start : position - start;
        return blend(track[before].Frame, track[after].Frame, offset / span);
    }

    internal static SkySettings Sky(DayCycle cycle, double position) => At(cycle.Sky, position, SkySettings.Blend);
    internal static WaterSettings Water(DayCycle cycle, double position) => At(cycle.Water, position, WaterSettings.Blend);

    /// <summary>
    /// The midday position: the sample of <c>i / 256</c> where the ground track's interpolated sun is highest, the lowest such
    /// position on ties, or 0.5 when the sun is never up (always below the horizon) or never moves. The rotation alone is
    /// interpolated for the search; the other keys follow the chosen position.
    /// </summary>
    internal static double MiddayPosition(DayCycle cycle) {
        double best = double.NegativeInfinity, lowest = double.PositiveInfinity, bestPosition = FallbackPosition;
        for (int i = 0; i < MiddaySamples; ++i) {
            double position = (double)i / MiddaySamples;
            var rotation = At(cycle.Sky, position, (a, b, t) => a with { SunRotation = Quat.Slerp(a.SunRotation, b.SunRotation, t) }).SunRotation;
            double z = rotation.RotatedXAxis().Z;
            if (z > best) { best = z; bestPosition = position; }
            lowest = Math.Min(lowest, z);
        }
        if (best < 0 || best - lowest <= FixedSunSpread) return FallbackPosition;
        return bestPosition;
    }
}
