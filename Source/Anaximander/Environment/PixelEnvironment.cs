using System;
using System.Threading;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// An <see cref="EnvironmentField"/> laid over one render's tile (ADR 0036): for each image pixel (row 0 north) the frame it shows and,
/// per frame, what the stages need. A pixel finds its frame through the 4 m cell holding its centre, so the lookup costs two small arrays
/// of the tile's width and height plus the 4096-cell table; nothing is allocated per pixel. Every frame has a look and, when its light body is up,
/// a shadow (ADR 0043), and every frame fogs its own water, the default's included (ADR 0049): no pixel of an environment render keeps the
/// configured ocean/beach palette.
/// Hard seams: no pixel mixes two frames.
/// <para>
/// Built in three steps by the renderer: the map and water frames (before the terrain pass), the looks (after the prims, which fix the lights)
/// and the shadows (after the caster field). A <see cref="Uniform"/> single-frame environment answers every pixel from index 0.
/// </para>
/// </summary>
internal sealed class PixelEnvironment {
    private readonly byte[] _cellFrame;
    private readonly int[] _column;
    private readonly int[] _rowBase;
    private readonly EnvironmentLook[] _looks;
    private readonly ISunShadow[] _shadows;
    private readonly WaterSurface[] _surfaces;

    internal EnvironmentField Field { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal PixelEnvironment(EnvironmentField field, int width, int height) {
        ArgumentNullException.ThrowIfNull(field);
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width));
        Field = field; Width = width; Height = height;
        int count = field.Frames.Count;
        _looks = new EnvironmentLook[count];
        _shadows = new ISunShadow[count];
        _surfaces = new WaterSurface[count];
        if (field.IsUniform) return;
        var cells = new byte[ParcelBitmap.CellCount];
        for (int y = 0; y < ParcelBitmap.CellsPerSide; ++y)
            for (int x = 0; x < ParcelBitmap.CellsPerSide; ++x) cells[y * ParcelBitmap.CellsPerSide + x] = (byte)field.FrameOfCell(x, y);
        _cellFrame = cells;
        _column = new int[width];
        for (int x = 0; x < width; ++x) _column[x] = ParcelBitmap.CellColumn(x, width);
        _rowBase = new int[height];
        for (int y = 0; y < height; ++y) _rowBase[y] = ParcelBitmap.CellRow(y, height) * ParcelBitmap.CellsPerSide;
    }

    /// <summary>One frame everywhere: the single-frame pipeline of ADR 0033 to 0035.</summary>
    internal static PixelEnvironment Uniform(EnvironmentFrame frame, int width, int height) =>
        frame == null ? null : new PixelEnvironment(EnvironmentField.Uniform(frame), width, height);

    /// <summary>The table index of the frame at image pixel (x, y).</summary>
    internal int IndexAt(int x, int y) => _cellFrame == null ? 0 : _cellFrame[_rowBase[y] + _column[x]];

    /// <summary>The frame whose water fog applies at a pixel: the pixel's own frame, whichever it is (ADR 0049).</summary>
    internal EnvironmentFrame WaterAt(int x, int y) => Field.Frames[IndexAt(x, y)];
    /// <summary>The look at a pixel (null before <see cref="BuildLooks"/>).</summary>
    internal EnvironmentLook LookAt(int x, int y) => _looks[IndexAt(x, y)];
    /// <summary>The light grade at a pixel (null before <see cref="BuildLooks"/>).</summary>
    internal LightGrade LightAt(int x, int y) => _looks[IndexAt(x, y)]?.Light;
    /// <summary>The cast shadow at a pixel, or null.</summary>
    internal ISunShadow ShadowAt(int x, int y) => _shadows[IndexAt(x, y)];

    /// <summary>The water surface at a pixel (null before <see cref="BuildWaterSurfaces"/>).</summary>
    internal WaterSurface SurfaceAt(int x, int y) => _surfaces[IndexAt(x, y)];

    /// <summary>E7 (ADR 0050): the water surface of every frame, built once its normal maps are bound.</summary>
    internal void BuildWaterSurfaces(Func<EnvironmentFrame, WaterSurface> build) {
        for (int i = 0; i < _surfaces.Length; ++i) _surfaces[i] = build(Field.Frames[i]);
    }

    /// <summary>Step 2: the look of every frame, the default's included, all with the same lights.</summary>
    /// <param name="yawAveraged">Light for a surface that turns about the vertical (a live sprite, ADR 0057).</param>
    internal void BuildLooks(SceneLights lights, bool yawAveraged = false) {
        for (int i = 0; i < _looks.Length; ++i) _looks[i] = new EnvironmentLook(Field.Frames[i], lights, yawAveraged);
    }

    /// <summary>Frames that need a shadow sweep (their look casts) in group <paramref name="group"/> of <see cref="EnvironmentField.ShadowDirections"/>.</summary>
    internal bool GroupCasts(int group) {
        for (int i = 0; i < _looks.Length; ++i) if (Field.ShadowGroupOf(i) == group && _looks[i]?.Light.CastsShadows == true) return true;
        return false;
    }

    /// <summary>Whether the frame at image pixel (x, y) is lit with shadows from group <paramref name="group"/>'s direction: the pixels
    /// <see cref="SetShadow"/> would give that group's sweep to.</summary>
    internal bool OwnsShadow(int x, int y, int group) {
        int i = IndexAt(x, y);
        return Field.ShadowGroupOf(i) == group && _looks[i]?.Light.CastsShadows == true;
    }

    /// <summary>Step 3: gives every frame of a group the sweep of its direction (null when the sweep is empty).</summary>
    internal void SetShadow(int group, ISunShadow shadow) {
        for (int i = 0; i < _shadows.Length; ++i)
            if (Field.ShadowGroupOf(i) == group && _looks[i]?.Light.CastsShadows == true) _shadows[i] = shadow;
    }

    /// <summary>
    /// The display step alone for every pixel, each with its own frame's: the 3D drape, which skips the overhead haze. Frames
    /// whose step is the identity (gamma-1 legacy and classic skies) leave their pixels untouched, so such a drape is byte for byte what it was.
    /// </summary>
    internal void ApplyDisplay(SKBitmap bitmap, CancellationToken cancellationToken) {
        var steps = new DisplayStep[_looks.Length];
        bool any = false;
        for (int i = 0; i < steps.Length; ++i) {
            steps[i] = _looks[i]?.Display;
            any |= steps[i] is { IsIdentity: false };
        }
        if (!any) return;
        // Rows in parallel, each pixel read and replaced in one step (ADR 0085); the steps were all built above.
        var pixels = new PixelAccess(bitmap, write: true);
        RenderParallelism.For(0, pixels.Height, cancellationToken, y => {
            var row = pixels.Row(y);
            for (int x = 0; x < row.Length; ++x) {
                var step = steps[IndexAt(x, y)];
                if (step == null || step.IsIdentity) continue;
                row[x] = pixels.Write(step.Apply(pixels.Read(row[x])));
            }
        });
        pixels.Changed();
    }

    /// <summary>E3 and the display step for every pixel, each with its own frame's. A single-frame environment runs one whole-tile pass.</summary>
    internal void ApplyHaze(SKBitmap bitmap, CancellationToken cancellationToken) {
        if (_cellFrame == null) { _looks[0]?.Haze.Apply(bitmap, cancellationToken); return; }
        // Rows in parallel, each pixel read and replaced in one step (ADR 0085); the looks are built and their haze tables immutable.
        var pixels = new PixelAccess(bitmap, write: true);
        RenderParallelism.For(0, pixels.Height, cancellationToken, y => {
            var row = pixels.Row(y);
            for (int x = 0; x < row.Length; ++x) {
                var look = _looks[IndexAt(x, y)];
                if (look == null) continue;
                row[x] = pixels.Write(look.Haze.Apply(pixels.Read(row[x])));
            }
        });
        pixels.Changed();
    }
}
