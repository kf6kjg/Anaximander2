using System;
using System.Threading;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// An <see cref="EnvironmentField"/> laid over one render's tile (ADR 0036): for each image pixel (row 0 north) the frame it shows and,
/// per frame, what the stages need. A pixel finds its frame through the 4 m cell holding its centre, so the lookup costs two small arrays
/// of the tile's width and height plus the 4096-cell table; nothing is allocated per pixel. A frame whose <see cref="EnvironmentFrame.IsDefault"/>
/// is set has no water frame, look or shadow: its pixels take exactly the pipeline of a render without environments, whatever surrounds them.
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
    private readonly EnvironmentFrame[] _water;
    private readonly EnvironmentLook[] _looks;
    private readonly HeightShadow[] _shadows;

    internal EnvironmentField Field { get; }
    internal int Width { get; }
    internal int Height { get; }
    /// <summary>Some frame is not the default's, so the water palette, light or haze may change a pixel (the unfogged terrain colours are needed).</summary>
    internal bool AnyCustom { get; }

    internal PixelEnvironment(EnvironmentField field, int width, int height) {
        ArgumentNullException.ThrowIfNull(field);
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width));
        Field = field; Width = width; Height = height;
        int count = field.Frames.Count;
        _water = new EnvironmentFrame[count];
        _looks = new EnvironmentLook[count];
        _shadows = new HeightShadow[count];
        for (int i = 0; i < count; ++i) if (!field.Frames[i].IsDefault) { _water[i] = field.Frames[i]; AnyCustom = true; }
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

    /// <summary>The frame whose water palette, fog and look apply at a pixel, or null when that pixel's frame is the default's (untouched pipeline).</summary>
    internal EnvironmentFrame WaterAt(int x, int y) => _water[IndexAt(x, y)];
    /// <summary>The look at a pixel, or null when its frame is the default's or neither its light nor its haze changes anything.</summary>
    internal EnvironmentLook LookAt(int x, int y) => _looks[IndexAt(x, y)];
    /// <summary>The light grade at a pixel (possibly neutral), or null.</summary>
    internal LightGrade LightAt(int x, int y) => _looks[IndexAt(x, y)]?.Light;
    /// <summary>The cast shadow at a pixel, or null.</summary>
    internal HeightShadow ShadowAt(int x, int y) => _shadows[IndexAt(x, y)];

    /// <summary>Step 2: the look of every non-default frame, all with the same lights. A frame whose light and haze are both neutral has none
    /// (it is the E1 picture), as in the single-frame path.</summary>
    internal void BuildLooks(SceneLights lights) {
        for (int i = 0; i < _water.Length; ++i) {
            if (_water[i] == null) continue;
            var look = new EnvironmentLook(_water[i], lights);
            _looks[i] = look.Light.IsNeutral && look.Haze.IsNeutral ? null : look;
        }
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
    internal void SetShadow(int group, HeightShadow shadow) {
        for (int i = 0; i < _shadows.Length; ++i)
            if (Field.ShadowGroupOf(i) == group && _looks[i]?.Light.CastsShadows == true) _shadows[i] = shadow;
    }

    /// <summary>Any look with a light grade that changes pixels (the terrain needs the second pass).</summary>
    internal bool AnyLight {
        get { foreach (var look in _looks) if (look != null && !look.Light.IsNeutral) return true; return false; }
    }

    /// <summary>E3 for every pixel, each with its own frame's haze. A single-frame environment runs the whole-tile pass it always did.</summary>
    internal void ApplyHaze(SKBitmap bitmap, CancellationToken cancellationToken) {
        if (_cellFrame == null) { _looks[0]?.Haze.Apply(bitmap, cancellationToken); return; }
        for (int y = 0; y < bitmap.Height; ++y) {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < bitmap.Width; ++x) {
                var look = _looks[IndexAt(x, y)];
                if (look == null || look.Haze.IsNeutral) continue;
                bitmap.SetPixel(x, y, look.Haze.Apply(bitmap.GetPixel(x, y)));
            }
        }
    }
}
