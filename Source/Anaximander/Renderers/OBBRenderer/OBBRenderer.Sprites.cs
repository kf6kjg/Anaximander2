// OBBRenderer.Sprites.cs
//
// Anax-rendered live sprites (ADR 0056): a linkset's prim rows, in its root's frame, drawn through the same per-prim path as a region
// tile (OBBRenderer.Prims.cs) onto a transparent canonical north-facing bitmap. Nothing here decides how a prim looks; this file only
// bounds the work, fits the result into at most 64 x 64 pixels and records the root pivot and the image's size in meters.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using Anaximander.Geometry;
using Anaximander.Sprites;
using DataReader;
using LibreMetaverse;
using SkiaSharp;

namespace Anaximander {
	public partial class OBBRenderer {
		internal const int SpriteMaxPrims = 64;
		internal const int SpriteMaxPixels = 64;
		internal const int SpriteMaxTriangles = 8192;
		internal const int SpriteMaxAssetReads = 8;
		internal const double SpriteMaxPixelsPerMeter = 4;

		private readonly record struct SpriteTriangle(Vector3 A, Vector3 B, Vector3 C, TextureCoordinate UvA, TextureCoordinate UvB, TextureCoordinate UvC,
			FaceTextureSampler Sampler, bool Emissive, (Vector3 A, Vector3 B, Vector3 C) Normals);

		/// <summary>
		/// Draws one linkset, its root at the origin, as a sprite at the lower of the region tile's density and four pixels per meter, fitted
		/// uniformly into <see cref="SpriteMaxPixels"/> square. Over-budget input or an empty picture throws <see cref="InvalidDataException"/>.
		/// </summary>
		/// <param name="tilePixels">The region tile's width in pixels (pixels per 256 m).</param>
		/// <param name="environment">
		/// The region's resolved environment, which lit the tile beneath, or null when tiles are drawn without one. With it the sprite is lit
		/// for every heading at once and carries its height and the light's direction for the viewer's ground shadow (ADR 0057).
		/// </param>
		internal async Task<SpriteImage> RenderSpriteAsync(IReadOnlyList<Prim> prims, int tilePixels, EnvironmentFrame environment,
				CancellationToken cancellationToken) {
			if (prims is not { Count: > 0 and <= SpriteMaxPrims } || tilePixels < 1) throw new InvalidDataException();
			double density = Math.Min(tilePixels / 256d, SpriteMaxPixelsPerMeter);
			var reads = new HashSet<Guid>();
			// The linkset's lowest point, where it meets the ground: from every placed vertex, as only upward faces are drawn.
			double floor = double.PositiveInfinity;
			var triangles = new List<SpriteTriangle>();
			PrimPass pass = null;
			pass = new PrimPass(this, (a, b, c, uvA, uvB, uvC, sampler, emissive) => {
				if (triangles.Count >= SpriteMaxTriangles) throw new InvalidDataException();
				triangles.Add(new SpriteTriangle(a, b, c, uvA, uvB, uvC, sampler, emissive, pass.VertexNormals));
			}, density * 256, density * 256, regionBounded: false) {
				AssetTriangleShare = SpriteMaxTriangles,
				Placed = vertices => { foreach (var v in vertices) floor = Math.Min(floor, v.Z); },
				ChargeRead = Charge, ReadNormals = environment != null,
			};
			void Charge(Guid id) {
				cancellationToken.ThrowIfCancellationRequested();
				// Without an asset source (the simulator-free demonstration) only the built-in blank texture can be drawn.
				if (_textures == null || (reads.Add(id) && reads.Count > SpriteMaxAssetReads)) throw new InvalidDataException();
			}
			// An animated object's sprite is its rest pose, by the tile's own path (ADR 0092): a snapshot says nothing about animations.
			await PoseAnimeshAsync(prims, cancellationToken, Charge, smallest: 0, everywhere: true).ConfigureAwait(false);
			foreach (var prim in prims) {
				cancellationToken.ThrowIfCancellationRequested();
				if (prim?.Pose is AnimeshPose { Omitted: true }) continue; // omitted alone, as a mesh that cannot be read is
				// A Linden plant is never part of a linkset; a prim the tile would not place is not drawn here either.
				if (prim == null || prim.IsPlant || prim.IsNeverDrawn || !TryPlace(prim, out var pos, out var rot)) throw new InvalidDataException();
				await pass.AddAsync(prim, pos, rot, cancellationToken).ConfigureAwait(false);
			}
			if (triangles.Count == 0) throw new InvalidDataException();

			// Include the rotation origin so an off-centre linkset keeps its true pivot.
			double left = 0, bottom = 0, right = 0, top = 0;
			void Include(Vector3 v) {
				left = Math.Min(left, v.X); bottom = Math.Min(bottom, v.Y);
				right = Math.Max(right, v.X); top = Math.Max(top, v.Y);
			}
			foreach (var t in triangles) { Include(t.A); Include(t.B); Include(t.C); }
			density = Math.Min(density, SpriteMaxPixels / Math.Max(right - left, top - bottom));
			if (!double.IsFinite(density) || density <= 0) throw new InvalidDataException();
			// Mesh corners carry float and trigonometric roundoff of a few micrometres, which at four pixels per meter must not add a pixel:
			// an extent is rounded up only when it passes a whole pixel by more than a thousandth of one.
			int Pixels(double extent) => Math.Clamp((int)Math.Ceiling(extent * density - 0.001), 1, SpriteMaxPixels);
			int width = Pixels(right - left), height = Pixels(top - bottom);
			double widthM = width / density, heightM = height / density;
			left = (left + right - widthM) / 2;
			top = (top + bottom + heightM) / 2;
			// The rasterizer projects a 256-unit square onto its bitmap, as for a region.
			Vector3 Project(Vector3 v) => new((float)((v.X - left) / widthM * 256), (float)((1 - (top - v.Y) / heightM) * 256), v.Z);
			var raster = new SurfaceRasterizer(width, height);
			foreach (var t in triangles) {
				cancellationToken.ThrowIfCancellationRequested();
				// Lit by the linkset's own metres: the picture's stretch would lay every slope nearly flat.
				raster.AddTriangle(Project(t.A), Project(t.B), Project(t.C), t.UvA, t.UvB, t.UvC, t.Sampler, t.Emissive, t.Normals, (t.A, t.B, t.C));
			}
			// ADR 0057: the light that graded the tile, averaged over headings; no scene lights, cast shadows or water, which belong to places.
			var look = PixelEnvironment.Uniform(environment, width, height);
			look?.BuildLooks(SceneLights.None, yawAveraged: true);
			var grade = look?.LightAt(0, 0);
			// The top surface above the linkset's lowest point, for the ground shadow the viewer turns with the object.
			float[] field = null;
			if (grade?.Sky.CanCastShadows == true) {
				field = new float[width * height];
				raster.BuildHeightField(null, field, floor, cancellationToken);
			}
			using var bitmap = new DirectBitmap(width, height);
			raster.Draw(null, bitmap, cancellationToken, environment: look);
			look?.ApplyHaze(bitmap.Bitmap, cancellationToken);
			if (!bitmap.Bitmap.Pixels.Any(p => p.Alpha > SurfaceRasterizer.InvisibleAlpha)) throw new InvalidDataException();
			using var image = SKImage.FromBitmap(bitmap.Bitmap);
			using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
			cancellationToken.ThrowIfCancellationRequested();
			byte[] png = encoded.ToArray();
			if (field != null) png = WithGroundShadow(png, field, floor, grade);
			return new SpriteImage(png, widthM, heightM, Math.Clamp(-left / widthM, 0, 1), Math.Clamp(top / heightM, 0, 1));
		}

		/// <summary>
		/// The sprite's ground shadow inputs (ADR 0057): heights above the base, the direction toward the light and how dark the tile's own
		/// cast shadows are. The darkness is the shadowed share of the light on flat open ground, which E4 removes from a shadowed tile pixel,
		/// carried as the opacity of black over sRGB with a 2.2 gamma: a viewer's canvas blends there, not in linear light.
		/// </summary>
		private static byte[] WithGroundShadow(byte[] png, float[] field, double floor, LightGrade grade) {
			double tallest = 0;
			foreach (float top in field) tallest = Math.Max(tallest, top - floor);
			var heights = new byte[field.Length];
			if (tallest > 0)
				for (int i = 0; i < field.Length; ++i) heights[i] = (byte)Math.Round(Math.Clamp((field[i] - floor) / tallest, 0, 1) * 255);
			static double Luminance(Vec3 v) => SkyLight.LuminanceWeights.X * v.X + SkyLight.LuminanceWeights.Y * v.Y + SkyLight.LuminanceWeights.Z * v.Z;
			double lit = Luminance(grade.Irradiance(new SurfacePoint(0, 0, 0, SurfacePoint.Up, false, 0)));
			double shaded = Luminance(grade.Irradiance(new SurfacePoint(0, 0, 0, SurfacePoint.Up, false, 1)));
			double ratio = lit > 0 ? Math.Clamp(shaded / lit, 0, 1) : 1;
			byte alpha = (byte)Math.Round((1 - Math.Pow(ratio, 1 / 2.2)) * 255);
			var sun = grade.Sky.Direction;
			return SpritePng.WithLight(png, sun.X, sun.Y, sun.Z, alpha, tallest, heights);
		}
	}
}
