using System;
using System.Globalization;
using System.Linq;
using Anaximander.Configuration;

namespace Anaximander;

/// <summary>
/// <c>[MapTileInfo] DetailCellSize</c> (ADR 0093, 0091). <c>auto</c> (the default value) bakes 3D structures at 0.25 m inside the fixed budgets of ADR 0024,
/// 0026, 0029, 0030, 0034, 0036, 0039, 0047, 0060, 0063 and 0080, which coarsen or thin out a crowded region. A size in metres is exact: every region
/// bakes at it, no budget omits, coarsens or aborts anything in 2D or 3D, and work waits for memory instead (<see cref="MemoryGate"/>).
/// </summary>
internal readonly record struct DetailCell {
    internal const string Key = "MapTileInfo.DetailCellSize";
    /// <summary>The sizes the bake supports, metres: its voxels from 0.25 m, each twice the one before, to the largest (ADR 0060).</summary>
    private static readonly double[] Sizes = [0.25, 0.5, 1, 2, 4, 8];
    internal static readonly string Allowed = "auto or a size in metres out of " + string.Join(", ", Sizes.Select(Text));

    // 0 is auto, so default(DetailCell) is auto.
    private readonly double _metres;
    private DetailCell(double metres) => _metres = metres;

    internal static DetailCell Auto => default;
    internal bool IsAuto => _metres == 0;
    /// <summary>A size was asked for: it is exact, and the detail budgets are lifted.</summary>
    internal bool IsExact => _metres > 0;
    /// <summary>The voxel of a region's 3D structures, metres: the size asked for, or the 0.25 m that auto starts from.</summary>
    internal double Metres => IsAuto ? Sizes[0] : _metres;
    /// <summary>How many times <see cref="Metres"/> is twice 0.25 m: the bake's level.</summary>
    internal int Level => Array.IndexOf(Sizes, Metres);
    /// <summary><c>auto</c> or the size, as the setting, the reuse records and the index's version write it.</summary>
    internal string Name => IsAuto ? "auto" : Text(_metres);

    private static string Text(double metres) => metres.ToString(CultureInfo.InvariantCulture);

    /// <summary>Accepts <c>auto</c> in any case, or one of the sizes as a plain decimal number with a point, whatever the culture is.</summary>
    internal static bool TryParse(string text, out DetailCell cell) {
        cell = default;
        if (string.Equals(text?.Trim(), "auto", StringComparison.OrdinalIgnoreCase)) return true;
        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out double metres)
            || Array.IndexOf(Sizes, metres) < 0) return false;
        cell = new DetailCell(metres);
        return true;
    }

    /// <summary>The configured cell; any other value throws <see cref="ConfigurationException"/> (validation reports it first).</summary>
    internal static DetailCell Of(AppConfiguration config) =>
        TryParse(config.MapTileInfo.DetailCellSize, out var cell) ? cell : throw new ConfigurationException($"{Key} must be {Allowed}.");

    /// <summary>The startup log line.</summary>
    internal string Describe() => IsAuto
        ? $"{Key} is auto: 3D structures are baked at 0.25 m, coarser where a region passes its budget, and the fixed detail budgets apply."
        : $"{Key} is {Name}: every region's 3D structures are baked at exactly {Name} m. No triangle, light, texel or memory budget omits or coarsens anything, in 2D or 3D, "
            + "RenderTimeoutSeconds stops no drawing and no 3D bake, and work waits for memory instead. Round prims have at most the viewer's finest 24 sides, and textures at most "
            + "their own resolution." + (_metres == Sizes[0] ? " Expect more time and memory, larger files and a heavier 3D page than with auto." : "");
}
