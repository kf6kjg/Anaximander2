using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Anaximander.Eep;
using SkiaSharp;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// The colour of the water's side panes (review W1-1; ADR 0068): smooth clear material showing the water behind it,
	/// with no wave texture and nothing streaked down from the surface, only the water fog by depth. At depth <c>d</c> below the surface the pane
	/// shows bottomless water (<see cref="WaterFog.Deep"/>) lit by what reaches that depth: the fog colour (linear) times the deep in-scatter
	/// <c>min(kd / (kd + ks), 1)^(1/1.7)</c> times <c>0.98^(kd d)</c>, then the look's display step. Its inputs are the look file's shipped values
	/// (the look's tone table and its water values, decoded), so the baked panes and the page agree, and no setting ships raw.
	/// <para>
	/// The ramp is a PNG with one column per look and <see cref="Rows"/> rows, row <c>r</c> at depth <c>r</c> <see cref="Step"/> (64 m at the
	/// last row; deeper samples clamp to it). Opaque: a pane must write depth so it sorts with the water and the structures in every client.
	/// </para>
	/// </summary>
	internal static class PaneRamp {
		internal const int Rows = 256;
		internal const double Step = 0.25;

		/// <summary>The ramp's texture coordinate (image row 0 at the top) of a depth in metres; past the last row the clamped sampler holds it.</summary>
		internal static double V(double depth) => (Math.Max(double.IsFinite(depth) ? depth : 0, 0) / Step + 0.5) / Rows;

		/// <summary>The texture coordinate of column <paramref name="column"/> of <paramref name="columns"/>.</summary>
		internal static double U(int column, int columns) => (column + 0.5) / columns;

		/// <summary>The displayed sRGB colour (0..1) of a pane at <paramref name="depth"/> metres for a look.</summary>
		internal static Vec3 Displayed(AerialLook look, double depth) {
			var tone = look.Decode();
			var water = look.Water.Decode();
			double kd = water.Thick, ks = 1 / Math.Max(water.Light.X, WaterFog.LightClamp);
			double inScatter = kd + ks > 0 ? Math.Pow(Math.Min(kd / (kd + ks), 1), WaterFog.InScatterExponent) : 0;
			double fade = inScatter * Math.Pow(WaterFog.Falloff, kd * Math.Max(depth, 0));
			double Channel(double fog) => tone.ToneForward(WaterFog.LinearToSrgb(Math.Clamp(WaterFog.SrgbToLinear(Math.Clamp(fog, 0, 1)) * fade, 0, 1)));
			return new Vec3(Channel(water.Fog.X), Channel(water.Fog.Y), Channel(water.Fog.Z));
		}

		/// <summary>The ramp PNG for <paramref name="looks"/>, one column each (8-bit RGBA, opaque).</summary>
		internal static byte[] Encode(IReadOnlyList<AerialLook> looks) {
			if (looks == null || looks.Count == 0) throw new ArgumentException("A ramp needs a look.", nameof(looks));
			int width = looks.Count;
			var pixels = new byte[width * Rows * 4];
			for (int column = 0; column < width; ++column)
				for (int row = 0; row < Rows; ++row) {
					var c = Displayed(looks[column], row * Step);
					int i = 4 * (row * width + column);
					pixels[i] = Byte(c.X); pixels[i + 1] = Byte(c.Y); pixels[i + 2] = Byte(c.Z); pixels[i + 3] = 255;
				}
			using var bitmap = new SKBitmap(new SKImageInfo(width, Rows, SKColorType.Rgba8888, SKAlphaType.Opaque));
			Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
			using var image = SKImage.FromBitmap(bitmap);
			using var encoded = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException("Skia cannot encode PNG.");
			return encoded.ToArray();
		}

		private static byte Byte(double c) => (byte)Math.Round(Math.Clamp(double.IsNaN(c) ? 0 : c, 0, 1) * 255, MidpointRounding.AwayFromZero);
	}
}
