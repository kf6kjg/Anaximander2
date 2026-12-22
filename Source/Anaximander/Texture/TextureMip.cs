using System.Collections.Immutable;

namespace Anaximander;

// Straight RGBA, rows from the top of the image. Every level owns its immutable bytes.
internal sealed record TextureMip(int Width, int Height, ImmutableArray<byte> Pixels) {
    /// <summary>With a cell size asked for (ADR 0093): the part of the picture one cell of a triangle covers, when that is more than a texel. Null reads one texel.</summary>
    internal TextureFootprint Footprint { get; init; }
}
