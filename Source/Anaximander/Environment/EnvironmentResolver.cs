using System;
using System.Threading;

namespace Anaximander.Eep;

/// <summary>
/// Resolves a region's environment row to one frame (ADR 0033). Untrusted text never fails a tile: an unusable day cycle is
/// replaced by the grid's default (as Halcyon itself reads a stored cycle that fails its check as NULL; ADR 0066: the default is the grid's,
/// <see cref="DefaultEnvironment"/>, the built-in transcription when the grid's cannot be read), an unusable
/// override layer is ignored, each with a warning. Only cancellation propagates.
/// </summary>
internal static class EnvironmentResolver {
    /// <param name="defaults">The grid's default environment: what no row stands for and what an unusable stored cycle is replaced by; the built-in
    /// transcription when null.</param>
    internal static EnvironmentFrame Resolve(EnvironmentInputs inputs, Action<string> warn, CancellationToken cancellationToken = default,
            DefaultEnvironment defaults = null) {
        cancellationToken.ThrowIfCancellationRequested();
        inputs ??= EnvironmentInputs.None;
        defaults ??= DefaultEnvironment.BuiltIn;
        if (inputs.IsEmpty) return defaults.Frame;
        byte[] hash = inputs.Hash();

        var cycle = defaults.Cycle;
        if (inputs.DayCycleOversizeBytes is long cycleBytes)
            warn($"The stored day cycle is {cycleBytes} bytes, over the {LlsdLimits.Settings.MaxBytes}-byte limit; using the default day cycle.");
        else if (inputs.DayCycle != null) cycle = TryRead(inputs.DayCycle, "day cycle", "the default day cycle", warn, cancellationToken,
            root => DayCycle.FromLlsd(root, cancellationToken)) ?? cycle;

        return Finish(inputs, hash, cycle, defaults, warn, cancellationToken);
    }

    /// <summary>
    /// A parcel's frame from the text of its <c>parcel_environment</c> row (E5, ADR 0036). A parcel's cycle that is missing, oversized or
    /// unusable is not the shipped default: Halcyon reads such a row as having no environment of its own, so the parcel shows
    /// <paramref name="region"/>'s, which is returned (with a warning for the unusable cases). Script overrides layer on the parcel's own cycle
    /// and, being unusable, are ignored with a warning, as for the region. Only cancellation propagates.
    /// </summary>
    internal static EnvironmentFrame ResolveParcel(EnvironmentInputs inputs, EnvironmentFrame region, Action<string> warn, CancellationToken cancellationToken = default,
            DefaultEnvironment defaults = null) {
        cancellationToken.ThrowIfCancellationRequested();
        if (inputs.DayCycleOversizeBytes is long cycleBytes) {
            warn($"The stored day cycle is {cycleBytes} bytes, over the {LlsdLimits.Settings.MaxBytes}-byte limit; using the region's environment.");
            return region;
        }
        if (inputs.DayCycle == null) return region;
        var cycle = TryRead(inputs.DayCycle, "day cycle", "the region's environment", warn, cancellationToken, root => DayCycle.FromLlsd(root, cancellationToken));
        if (cycle == null) return region;
        return Finish(inputs, inputs.Hash(), cycle, defaults ?? DefaultEnvironment.BuiltIn, warn, cancellationToken);
    }

    // Overrides, the midday frame and the default flag: shared by the region and parcel resolutions.
    private static EnvironmentFrame Finish(EnvironmentInputs inputs, byte[] hash, DayCycle cycle, DefaultEnvironment defaults, Action<string> warn,
            CancellationToken cancellationToken) {
        var overrides = ScriptOverrides.None;
        if (inputs.ScriptOverridesOversizeBytes is long overrideBytes)
            warn($"The stored script overrides are {overrideBytes} bytes, over the {LlsdLimits.Settings.MaxBytes}-byte limit; ignoring them.");
        else if (inputs.ScriptOverrides != null) overrides = TryRead(inputs.ScriptOverrides, "script overrides", "none", warn, cancellationToken,
            ScriptOverrides.FromLlsd) ?? overrides;

        cancellationToken.ThrowIfCancellationRequested();
        EnvironmentFrame frame;
        try {
            // Overrides are layered on every keyframe before the midday search, which therefore reads an overridden sun.
            frame = EnvironmentFrame.FromCycle(overrides.ApplyTo(cycle), hash, overridesApplied: !overrides.IsEmpty);
        } catch (EnvironmentFormatException error) {
            // Only an override that produces an unusable frame reaches here; the cycle alone was validated.
            warn($"Ignoring script overrides that cannot be applied: {error.Message}");
            frame = EnvironmentFrame.FromCycle(cycle, hash, overridesApplied: false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return frame.With(isDefault: frame.HasSameValues(defaults.Frame));
    }

    private static T TryRead<T>(string text, string what, string fallback, Action<string> warn, CancellationToken cancellationToken, Func<LlsdValue, T> read)
            where T : class {
        try {
            return read(LlsdNotation.Parse(text, LlsdLimits.Settings, cancellationToken));
        } catch (LlsdFormatException error) {
            warn($"Unreadable stored {what}: {error.Message} Using {fallback}.");
        } catch (EnvironmentFormatException error) {
            warn($"Invalid stored {what}: {error.Message} Using {fallback}.");
        } catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException) {
            // Defensive: a reader defect must cost the environment, never the tile.
            warn($"Unexpected {error.GetType().Name} reading the stored {what}; using {fallback}.");
        }
        return null;
    }
}
