// TerrainDetail.cs
//
// The viewer's terrain detail textures at map scale (ADR 0065): planar and top-down at 12 m per repeat (RenderTerrainScale), wrapped,
// in global grid metres so the pattern continues across region edges. The image's bottom row is at the south (the viewer's decoded row 0),
// so a texture is upright on a north-up map. Each pixel samples bilinearly, with wrap, the area-averaged level whose texel is closest to the
// pixel's footprint (in log scale, ties to the coarser): a repeat smaller than a pixel reads the 1 x 1 mean, and source detail finer than the
// chosen level is averaged away, never point sampled. The chains are built with alpha ignored (plain area averages), as the viewer ignores
// terrain alpha (ADR 0065).

using System;
using System.Threading;
using Chattel.Stratus;

namespace Anaximander.ViewerTerrain {
	internal static class TerrainDetail {
		/// <summary>Metres per repeat of a detail texture (the viewer's RenderTerrainScale default).</summary>
		internal const double RepeatMetres = 12;
		/// <summary>The terrain slots' mip cap per axis; prim textures keep <see cref="TextureMipBuilder.MaximumAxis"/>.</summary>
		internal const int MaximumAxis = 64;

		/// <summary>
		/// A terrain slot's detail chain: mips up to <see cref="MaximumAxis"/> per axis, plain area averages of the stored colour with alpha ignored,
		/// as the viewer ignores terrain alpha (a transparent texel shows its stored colour, never black). Throws <see cref="TextureDecodeException"/>.
		/// </summary>
		internal static Texture FromAsset(StratusAsset asset, CancellationToken cancellationToken) =>
			Texture.FromAsset(asset, cancellationToken, MaximumAxis, ignoreAlpha: true);

		/// <summary>As <see cref="FromAsset"/>, from decoded RGBA (tests).</summary>
		internal static Texture FromRgba(int width, int height, ReadOnlySpan<byte> rgba, CancellationToken cancellationToken = default) =>
			Texture.FromRgba(width, height, rgba, cancellationToken, MaximumAxis, ignoreAlpha: true);

		/// <summary>The index in <paramref name="texture"/>'s levels (0 is 1 x 1) whose texel is closest to <paramref name="footprint"/> metres.</summary>
		internal static int LevelFor(Texture texture, double footprint) {
			int best = 0; double bestDistance = double.PositiveInfinity;
			double logFootprint = Math.Log2(footprint);
			for (int i = 0; i < texture.Levels.Length; ++i) {
				var level = texture.Levels[i];
				double distance = Math.Abs(Math.Log2(RepeatMetres / Math.Max(level.Width, level.Height)) - logFootprint);
				if (distance < bestDistance) { best = i; bestDistance = distance; }
			}
			return best;
		}

		/// <summary>The level's colour at grid position (<paramref name="gridX"/>, <paramref name="gridY"/>) metres, as stored sRGB values 0 to 255.</summary>
		internal static (double R, double G, double B) Sample(TextureMip level, double gridX, double gridY) {
			int width = level.Width, height = level.Height;
			double u = gridX / RepeatMetres, v = gridY / RepeatMetres;
			u -= Math.Floor(u); v -= Math.Floor(v);
			double tx = u * width - 0.5, ty = (1 - v) * height - 0.5; // ty counts rows from the image's top, which is north
			double fx = Math.Floor(tx), fy = Math.Floor(ty);
			double ax = tx - fx, ay = ty - fy;
			int x0 = Wrap((int)fx, width), x1 = Wrap((int)fx + 1, width), y0 = Wrap((int)fy, height), y1 = Wrap((int)fy + 1, height);
			var pixels = level.Pixels;
			int p00 = (y0 * width + x0) * 4, p10 = (y0 * width + x1) * 4, p01 = (y1 * width + x0) * 4, p11 = (y1 * width + x1) * 4;
			double Channel(int c) {
				double top = pixels[p00 + c] + (pixels[p10 + c] - pixels[p00 + c]) * ax;
				double bottom = pixels[p01 + c] + (pixels[p11 + c] - pixels[p01 + c]) * ax;
				return top + (bottom - top) * ay;
			}
			return (Channel(0), Channel(1), Channel(2));
		}

		private static int Wrap(int index, int size) { int m = index % size; return m < 0 ? m + size : m; }
	}
}
