using Anaximander.Configuration;

namespace Anaximander;

/// <summary>
/// <c>[MapTileInfo] DetailLimits</c> (ADR 0091): whether a render may leave out or coarsen detail to stay inside fixed budgets.
/// </summary>
internal enum DetailMode {
    /// <summary>The fixed budgets of ADR 0024, 0026, 0029, 0030, 0034, 0036, 0039, 0047, 0060, 0063 and 0080 apply (the default).</summary>
    Standard,
    /// <summary>No budget omits, coarsens or aborts anything; work waits for memory instead (<see cref="MemoryGate"/>).</summary>
    Unlimited,
}

internal static class DetailModes {
    internal const string Key = "MapTileInfo.DetailLimits";

    /// <summary>Accepts exactly <c>standard</c> and <c>unlimited</c>, in any case.</summary>
    internal static bool TryParse(string text, out DetailMode mode) {
        mode = DetailMode.Standard;
        switch (text?.Trim().ToLowerInvariant()) {
            case "standard": return true;
            case "unlimited": mode = DetailMode.Unlimited; return true;
            default: return false;
        }
    }

    /// <summary>The configured mode; an unknown value throws <see cref="ConfigurationException"/> (validation reports it first).</summary>
    internal static DetailMode Of(AppConfiguration config) =>
        TryParse(config.MapTileInfo.DetailLimits, out var mode) ? mode : throw new ConfigurationException($"{Key} must be standard or unlimited.");

    /// <summary>The startup log line.</summary>
    internal static string Describe(DetailMode mode) => mode == DetailMode.Unlimited
        ? $"{Key} is unlimited: no triangle, light, texel or memory budget omits or coarsens anything, RenderTimeoutSeconds stops no drawing and no 3D bake, "
            + "and work waits for memory instead. Expect more time and memory, larger files and a heavier 3D page."
        : $"{Key} is standard: the fixed detail budgets apply.";
}
