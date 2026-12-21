using System;
using System.Collections.Immutable;
using System.IO;
using System.Runtime.InteropServices;
using Anaximander.Eep;
using SkiaSharp;

namespace Anaximander.Tiles3D.Plants {
	/// <summary>
	/// A species model's baked light (ADR 0080, after ADR 0057; split for the light grids of ADR 0082): its species texture as shipped (<see cref="Png"/>,
	/// lit when <see cref="Ratios"/> is not null) and the light tables its vertex colours are read from. The texture is lit under the reference normal
	/// (the brightest of the table's normals in full sun) and each table holds, for normals whose up component runs from -1 to 1 in <see cref="Steps"/>
	/// steps, the share of that light each channel keeps (bytes, 255 = all): <see cref="Ratios"/> in full sun, <see cref="Ambient"/> with the sun (or
	/// moon) shadowed, so the sun's share is their difference and a light grid's visibility scales it alone. One look serves every heading of the plant,
	/// as the light is averaged over headings. <see cref="Mask"/> is the shipped texture's alpha (opaque or clear), which shadows are traced through.
	/// </summary>
	internal sealed class PlantLook {
		/// <summary>The table's entries: up components -1, -1 + 2/32, ..., 1.</summary>
		internal const int Steps = 33;
		/// <summary>The largest side of a shipped species texture. Linden plant textures are the species' library textures, not user data (ADR 0080),
		/// so they ship as pictures; 256 texels keeps a leaf cluster of a few metres at a few centimetres a texel.</summary>
		internal const int MaxSide = TextureMipBuilder.PlantPictureAxis;
		/// <summary>How many texels outward the colour of the opaque texels is spread into the clear ones, so filtering and mipmaps do not bring the
		/// clear texels' colour into a leaf's edge.</summary>
		internal const int Bleed = 8;

		internal byte[] Png { get; }
		/// <summary>The light table in full sun, <see cref="Steps"/> RGB triples; null for an unlit look (environments disabled), whose models carry no vertex colours.</summary>
		internal byte[] Ratios { get; }
		/// <summary>The light table with the light body shadowed (sky only), as <see cref="Ratios"/>; null when unlit, or for a look read from a content
		/// written before the light grids.</summary>
		internal byte[] Ambient { get; }
		internal int Width { get; }
		internal int Height { get; }
		internal bool[] Mask { get; }
		/// <summary>What the light grids' local light is computed with (the bake only; null for a look read back or an unlit one).</summary>
		internal PlantLookLight Light { get; }

		internal PlantLook(byte[] png, byte[] ratios, int width, int height, bool[] mask, byte[] ambient = null, PlantLookLight light = null) {
			Png = png; Ratios = ratios; Width = width; Height = height; Mask = mask; Ambient = ambient; Light = light;
		}

		/// <summary>Whether two looks are the same (same picture and tables): their models can be one mesh.</summary>
		internal bool SameAs(PlantLook other) => other != null && Png.AsSpan().SequenceEqual(other.Png) && Same(Ratios, other.Ratios) && Same(Ambient, other.Ambient);

		private static bool Same(byte[] a, byte[] b) => a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);

		/// <summary>The vertex colour (0..1 per channel) in full sun of a face whose unit normal has up component <paramref name="up"/>; white for an unlit look.</summary>
		internal (float R, float G, float B) Colour(double up) => Read(Ratios, up);

		/// <summary>The vertex colour (0..1 per channel) with the light body shadowed; as <see cref="Colour"/> where the look has no such table.</summary>
		internal (float R, float G, float B) AmbientColour(double up) => Read(Ambient ?? Ratios, up);

		private static (float R, float G, float B) Read(byte[] table, double up) {
			if (table == null) return (1, 1, 1);
			double at = Math.Clamp((up + 1) / 2 * (Steps - 1), 0, Steps - 1);
			int i = Math.Min((int)Math.Floor(at), Steps - 2);
			double f = at - i;
			float Channel(int c) => (float)((table[3 * i + c] * (1 - f) + table[3 * (i + 1) + c] * f) / 255);
			return (Channel(0), Channel(1), Channel(2));
		}

		/// <summary>Whether the shipped texture is opaque at (<paramref name="u"/>, <paramref name="v"/>) (image rows, wrapped), nearest texel.</summary>
		internal bool Opaque(double u, double v) {
			if (!double.IsFinite(u) || !double.IsFinite(v)) return false;
			int x = Math.Clamp((int)Math.Floor((u - Math.Floor(u)) * Width), 0, Width - 1), y = Math.Clamp((int)Math.Floor((v - Math.Floor(v)) * Height), 0, Height - 1);
			return Mask[y * Width + x];
		}

		/// <summary>
		/// The level a species picture ships at: the finest of <paramref name="levels"/> (a chain coarsest first, as every chain is: level 0 is the
		/// 1 x 1 mean) at most <see cref="MaxSide"/> on a side. Earlier the first level that fitted was taken, the 1 x 1 mean (fixed in ADR 0082).
		/// </summary>
		internal static TextureMip ShippedLevel(ImmutableArray<TextureMip> levels) {
			for (int i = levels.Length - 1; i >= 0; --i)
				if (Math.Max(levels[i].Width, levels[i].Height) <= MaxSide) return levels[i];
			throw new InvalidDataException("A plant texture has no level small enough to ship.");
		}

		/// <summary>The look of a species texture's chain under <paramref name="frame"/> (null: unlit); see <see cref="Of(ImmutableArray{TextureMip}, EnvironmentFrame, byte)"/>.</summary>
		internal static PlantLook Of(Texture texture, EnvironmentFrame frame, byte cutoff) => Of(texture.Levels, frame, cutoff);

		/// <summary>
		/// The look of a species texture under <paramref name="frame"/> (null: unlit). The chain's finest level at most <see cref="MaxSide"/> on a side
		/// is used (<see cref="ShippedLevel"/>), its alpha cut at <paramref name="cutoff"/> as the 2D mask cuts it. Lit: the grade is the one renderer's E2
		/// under the frame (ADR 0049), averaged over headings (ADR 0057; no scene lights, cast shadows or fog, which belong to places: the light grids
		/// carry the places' shadow and local light, ADR 0082), then the frame's display step, as the structures' texels take it; the page hazes. The
		/// texels are lit under the reference normal exactly; a face's vertex colour then scales them by the share the mean opaque colour keeps at the
		/// face's normal (an approximation for other colours, as the grade is not a product of colour and light).
		/// </summary>
		internal static PlantLook Of(ImmutableArray<TextureMip> levels, EnvironmentFrame frame, byte cutoff) {
			var level = ShippedLevel(levels);
			int width = level.Width, height = level.Height, count = width * height;
			var pixels = level.Pixels.AsSpan();
			var mask = new bool[count];
			long red = 0, green = 0, blue = 0, opaque = 0;
			for (int i = 0; i < count; ++i) {
				if (pixels[4 * i + 3] < cutoff) continue;
				mask[i] = true;
				red += pixels[4 * i]; green += pixels[4 * i + 1]; blue += pixels[4 * i + 2]; ++opaque;
			}
			var rgba = new byte[count * 4];
			byte[] ratios = null, ambient = null;
			PlantLookLight light = null;
			if (frame == null) {
				for (int i = 0; i < count; ++i)
					if (mask[i]) { rgba[4 * i] = pixels[4 * i]; rgba[4 * i + 1] = pixels[4 * i + 1]; rgba[4 * i + 2] = pixels[4 * i + 2]; rgba[4 * i + 3] = 255; }
			}
			else {
				var mean = opaque == 0 ? new SKColor(128, 128, 128) : new SKColor((byte)((red + opaque / 2) / opaque), (byte)((green + opaque / 2) / opaque), (byte)((blue + opaque / 2) / opaque));
				light = new PlantLookLight(frame, mean);
				var shown = new SKColor[Steps];
				int reference = 0;
				double Luminance(SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
				for (int k = 0; k < Steps; ++k) {
					shown[k] = light.Lit(mean, -1 + 2.0 * k / (Steps - 1), 0);
					if (Luminance(shown[k]) > Luminance(shown[reference])) reference = k;
				}
				double referenceUp = -1 + 2.0 * reference / (Steps - 1);
				light.Reference = shown[reference];
				ratios = new byte[Steps * 3];
				ambient = new byte[Steps * 3];
				for (int k = 0; k < Steps; ++k) {
					var dark = light.Lit(mean, -1 + 2.0 * k / (Steps - 1), 1);
					for (int c = 0; c < 3; ++c) {
						ratios[3 * k + c] = PlantLookLight.Ratio(Channel(shown[k], c), Channel(shown[reference], c));
						ambient[3 * k + c] = PlantLookLight.Ratio(Channel(dark, c), Channel(shown[reference], c));
					}
				}
				for (int i = 0; i < count; ++i) {
					if (!mask[i]) continue;
					var lit = light.Lit(new SKColor(pixels[4 * i], pixels[4 * i + 1], pixels[4 * i + 2]), referenceUp, 0);
					rgba[4 * i] = lit.Red; rgba[4 * i + 1] = lit.Green; rgba[4 * i + 2] = lit.Blue; rgba[4 * i + 3] = 255;
				}
			}
			BleedInto(rgba, mask, width, height);
			return new PlantLook(Encode(rgba, width, height), ratios, width, height, mask, ambient, light);
		}

		private static byte Channel(SKColor colour, int c) => c == 0 ? colour.Red : c == 1 ? colour.Green : colour.Blue;

		/// <summary>Gives each clear texel within <see cref="Bleed"/> texels of an opaque one the colour of its nearest (4-neighbour rings, fixed order); alpha stays 0.</summary>
		private static void BleedInto(byte[] rgba, bool[] mask, int width, int height) {
			var filled = (bool[])mask.Clone();
			var next = new System.Collections.Generic.List<int>();
			for (int pass = 0; pass < Bleed; ++pass) {
				next.Clear();
				for (int y = 0; y < height; ++y)
					for (int x = 0; x < width; ++x) {
						int i = y * width + x;
						if (filled[i]) continue;
						int from = x > 0 && filled[i - 1] ? i - 1 : x + 1 < width && filled[i + 1] ? i + 1 : y > 0 && filled[i - width] ? i - width : y + 1 < height && filled[i + width] ? i + width : -1;
						if (from < 0) continue;
						rgba[4 * i] = rgba[4 * from]; rgba[4 * i + 1] = rgba[4 * from + 1]; rgba[4 * i + 2] = rgba[4 * from + 2];
						next.Add(i);
					}
				if (next.Count == 0) break;
				foreach (int i in next) filled[i] = true;
			}
		}

		private static byte[] Encode(byte[] rgba, int width, int height) {
			using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
			Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
			using var image = SKImage.FromBitmap(bitmap);
			using var encoded = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException("Skia cannot encode PNG.");
			return encoded.ToArray();
		}

		/// <summary>A look read back from a plant content (a parent composes its children's): its picture and tables; the mask is decoded from the picture.</summary>
		internal static PlantLook Read(byte[] png, byte[] ratios, byte[] ambient = null) {
			if (ratios != null && ratios.Length != Steps * 3 || ambient != null && (ambient.Length != Steps * 3 || ratios == null))
				throw new InvalidDataException("A plant light table is malformed.");
			using var stream = new SKMemoryStream(png);
			using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("A plant texture is not an image.");
			if (codec.EncodedFormat != SKEncodedImageFormat.Png) throw new InvalidDataException("A plant texture is not a PNG.");
			int width = codec.Info.Width, height = codec.Info.Height;
			if (width < 1 || height < 1 || width > MaxSide || height > MaxSide) throw new InvalidDataException("A plant texture has an unexpected size.");
			var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
			var pixels = new byte[width * height * 4];
			var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
			try { if (codec.GetPixels(info, handle.AddrOfPinnedObject()) != SKCodecResult.Success) throw new InvalidDataException("A plant texture cannot be decoded."); }
			finally { handle.Free(); }
			var mask = new bool[width * height];
			for (int i = 0; i < mask.Length; ++i) mask[i] = pixels[4 * i + 3] >= 128;
			return new PlantLook(png, ratios, width, height, mask, ambient);
		}
	}

	/// <summary>
	/// A lit look's light (ADR 0080, 0082): the frame turned so its lighting body is in the east (<see cref="EnvironmentFrame.TurnedToEast"/>, so the
	/// yaw-averaged light is a function of the body's height alone), its yaw-averaged grade and display step, the texture's mean opaque colour and the
	/// displayed colour the texels are lit to (<see cref="Reference"/>). The light grids' local light is the change it makes to that mean colour, as a
	/// share of the reference (<see cref="LocalShare"/>).
	/// </summary>
	internal sealed class PlantLookLight {
		internal LightGrade Grade { get; }
		internal DisplayStep Display { get; }
		internal SKColor Mean { get; }
		internal SKColor Reference { get; set; }

		internal PlantLookLight(EnvironmentFrame frame, SKColor mean) {
			var east = frame.TurnedToEast();
			Grade = new LightGrade(east, SceneLights.None, yawAveraged: true);
			Display = new DisplayStep(east);
			Mean = mean;
		}

		/// <summary>An albedo under the yaw-averaged grade at a normal whose up component is <paramref name="up"/>, the body's light taken away by
		/// <paramref name="shadow"/> (0 lit, 1 shadowed), displayed.</summary>
		internal SKColor Lit(SKColor albedo, double up, double shadow) => Display.Apply(Grade.Shade(albedo, Point(up, shadow)));

		private static SurfacePoint Point(double up, double shadow) {
			double side = Math.Sqrt(Math.Max(0, 1 - up * up));
			return new SurfacePoint(0, 0, 0, new Vec3(side, 0, up), false, shadow);
		}

		internal static byte Ratio(byte value, byte of) => of == 0 ? (byte)255 : (byte)Math.Clamp((int)Math.Round(255.0 * value / of), 0, 255);

		/// <summary>
		/// A submerged plant's tint (ADR 0087): per channel, the mean colour on a side face (up 0, as <see cref="LocalShare"/>) lit
		/// <paramref name="depth"/> metres under the water (the refracted sun with its beam, the sun's and the sky's legs through the water: the one
		/// renderer's light, <see cref="SkyLight.Irradiance(Vec3, double, double)"/>), its body's light scaled by <paramref name="visibility"/>, over the
		/// same colour above the water, both displayed (in doubles, so a dark colour's ratio is not lost to 8-bit steps); as the bytes R, G, B, 255. A
		/// derived value: no fog field ships.
		/// </summary>
		internal byte[] WaterTint(double visibility, double depth) {
			var dry = Point(0, 1 - Math.Clamp(double.IsNaN(visibility) ? 1 : visibility, 0, 1));
			var above = Shown(Grade.ShadeLinear(Mean, dry));
			var under = Shown(Grade.ShadeLinear(Mean, dry with { Depth = depth }));
			static byte Share(double value, double of) => of > 0 ? (byte)Math.Clamp((int)Math.Round(255 * value / of), 0, 255) : (byte)255;
			return [Share(under.X, above.X), Share(under.Y, above.Y), Share(under.Z, above.Z), 255];
		}

		/// <summary>A lit linear colour as <see cref="Display"/> shows it (encoded, then the frame's display step), unquantized.</summary>
		private Vec3 Shown(Vec3 linear) {
			var clamped = linear.Clamp(0, 1);
			if (Display.Hdr) return DisplayTransform.DisplayHdr(clamped);
			double gamma = Grade.Sky.Frame.Gamma;
			return clamped.Map(c => DisplayTransform.LegacyGamma(WaterFog.LinearToSrgb(c), gamma));
		}

		/// <summary>
		/// What local light adds to the plant, per channel, as a share of the reference colour (0 and up, not clamped): the mean colour on a side face
		/// (up 0, the crossed leaves' own) under the sky, its body's light scaled by <paramref name="visibility"/>, with and without the local
		/// irradiance <paramref name="local"/> (linear, the lights' units before the sky's light scale), each graded and displayed.
		/// </summary>
		internal Vec3 LocalShare(double visibility, Vec3 local) {
			if (!(local.X > 0 || local.Y > 0 || local.Z > 0)) return default;
			var point = Point(0, 1 - visibility);
			var sky = Grade.Irradiance(point);
			var without = Display.Apply(LightGrade.ShadeUnder(Mean, sky));
			var with = Display.Apply(LightGrade.ShadeUnder(Mean, sky + local * Grade.Sky.LightScale));
			double Share(byte w, byte o, byte r) => Math.Max(0, (w - o) / (double)Math.Max(r, (byte)1));
			return new Vec3(Share(with.Red, without.Red, Reference.Red), Share(with.Green, without.Green, Reference.Green), Share(with.Blue, without.Blue, Reference.Blue));
		}
	}
}
