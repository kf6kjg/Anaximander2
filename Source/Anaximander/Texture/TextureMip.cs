using System.Collections.Immutable;

namespace Anaximander;

// Straight RGBA, rows from the top of the image. Every level owns its immutable bytes.
internal sealed record TextureMip(int Width, int Height, ImmutableArray<byte> Pixels);
