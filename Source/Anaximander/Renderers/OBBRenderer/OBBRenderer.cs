// OBBRenderer.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2017 Richard Curtice
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using System;
using System.Collections.Generic;
using System.Drawing;
using SkiaSharp;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using DataReader;
using Anaximander.Configuration;
using LibreMetaverse;
using Anaximander.Geometry;

namespace Anaximander {
	public class OBBRenderer : IRegionRenderer {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

		private readonly Color _waterColor;
		private readonly Color _beachColor;
		private readonly Color[,] _waterOverlay;

		private static readonly Guid BlankTextureId = new(Texture.BLANK_TEXTURE_ID);
		private static readonly HashSet<Guid> InvisibleTextureIds = new() {
			new("e97cf410-8e61-7005-ec06-629eba4cd1fb"), // Legacy viewer invisiprim.
			new("38b86f85-2575-52a9-a531-23108d8da837"), // Legacy viewer invisiprim.
			new("3a367d1c-bef1-6d43-7595-e88c1e3aadb3"), // Viewer invisible / Halcyon default alpha layer.
			new("8dcd4a48-2d37-4909-9f78-f7a9eb4ef903"), // Halcyon default transparent texture.
		};

		private readonly TextureCache _textures;
		private readonly ParametricMesher _mesher = new();
		private readonly AssetGeometryCache _assetGeometry;

		public OBBRenderer(AppConfiguration config, TextureCache textures) {
			_textures = textures;
			_assetGeometry = new AssetGeometryCache((id, ct) => _textures.GetSculptMapAsync(id, ct));
			var tileInfo = config.MapTileInfo;

			_waterColor = Color.FromArgb(
				tileInfo.OceanColorRed,
				tileInfo.OceanColorGreen,
				tileInfo.OceanColorBlue
			);
			_beachColor = Color.FromArgb(
				tileInfo.BeachColorRed,
				tileInfo.BeachColorGreen,
				tileInfo.BeachColorBlue
			);

			var waterOverlayPath = tileInfo.WaterOverlay;

			var pixelScale = tileInfo.PixelScale;

			if (!string.IsNullOrWhiteSpace(waterOverlayPath)) {
				try {
					using var overlay = Imaging.Decode(waterOverlayPath);
					using var scaled = Imaging.Resize(overlay, pixelScale, pixelScale);
					_waterOverlay = new Color[pixelScale, pixelScale];
					for (int y = 0; y < pixelScale; ++y)
						for (int x = 0; x < pixelScale; ++x) {
							var c = scaled.GetPixel(x, y);
							_waterOverlay[x, y] = Color.FromArgb(c.Alpha,
								c.Red * c.Alpha / 255, c.Green * c.Alpha / 255, c.Blue * c.Alpha / 255);
						}
				}
				catch (Exception e) {
					LOG.Warn($"Error loading water overlay '{waterOverlayPath}', skipping.", e);
				}
			}
		}

		public async Task<DirectBitmap> RenderTileFromAsync(Region region, DirectBitmap bitmap, CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			var terrain = await region.GetTerrainAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Terrain read failed for {region.Id}.");
			cancellationToken.ThrowIfCancellationRequested();
			var prims = await region.GetPrimsAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Prim read failed for {region.Id}.");
			cancellationToken.ThrowIfCancellationRequested();
			return await RenderAsync(terrain, region.Location.Value, prims, bitmap, cancellationToken).ConfigureAwait(false);
		}

		// The same production render path is used by synthetic pixel/geometry fixtures without DB I/O.
		internal async Task<DirectBitmap> RenderAsync(Terrain terrain, Vector2 location, IEnumerable<Prim> prims,
				DirectBitmap bitmap, CancellationToken cancellationToken = default) {
			await TerrainToBitmapAsync(terrain, location, bitmap, cancellationToken).ConfigureAwait(false);
			await DrawObjectsAsync(prims, terrain, bitmap, cancellationToken).ConfigureAwait(false);
			return bitmap;
		}

		private async Task TerrainToBitmapAsync(Terrain terrain, Vector2 location, DirectBitmap mapbmp, CancellationToken cancellationToken) {
			var ids = new[] { terrain.TerrainTexture1, terrain.TerrainTexture2, terrain.TerrainTexture3, terrain.TerrainTexture4 };
			var defaults = new[] { Texture.TERRAIN_TEXTURE_1_COLOR, Texture.TERRAIN_TEXTURE_2_COLOR, Texture.TERRAIN_TEXTURE_3_COLOR, Texture.TERRAIN_TEXTURE_4_COLOR };
			var textures = new Texture[4];
			for (int i = 0; i < 4; ++i) {
				cancellationToken.ThrowIfCancellationRequested();
				try { textures[i] = await _textures.GetAsync(ids[i], defaults[i], cancellationToken).ConfigureAwait(false); }
				catch (TextureDecodeException error) {
					LOG.Warn($"Corrupt terrain texture {ids[i]}; using fallback color without caching the failure.", error);
					textures[i] = new Texture(defaults[i]);
				}
			}

			// the four terrain colors as HSVs for interpolation
			var hsv1 = new HSV(textures[0].AverageColor);
			var hsv2 = new HSV(textures[1].AverageColor);
			var hsv3 = new HSV(textures[2].AverageColor);
			var hsv4 = new HSV(textures[3].AverageColor);

			for (int x = 0; x < mapbmp.Width; x++) {
				cancellationToken.ThrowIfCancellationRequested();
				var columnRatio = (double)x / (mapbmp.Width - 1); // 0 - 1, for interpolation

				for (int y = 0; y < mapbmp.Height; y++) {
					var rowRatio = (double)y / (mapbmp.Height - 1); // 0 - 1, for interpolation

					// Y flip the cordinates for the bitmap: hf origin is lower left, bm origin is upper left
					var yr = (mapbmp.Height - 1) - y;

					var heightvalue = mapbmp.Width == 256 ?
						terrain.GetBlendedHeight(x, y) :
						terrain.GetBlendedHeight(255 * columnRatio, 255 * rowRatio)
					;

					if (double.IsInfinity(heightvalue) || double.IsNaN(heightvalue)) {
						heightvalue = 0d;
					}

					var tileScalarX = 256f / mapbmp.Width; // Used to hack back in those constants that were hand-tuned to 256px tiles.
					var tileScalarY = 256f / mapbmp.Height; // Used to hack back in those constants that were hand-tuned to 256px tiles.

					// add a bit noise for breaking up those flat colors:
					// - a large-scale noise, for the "patches" (using an doubled s-curve for sharper contrast)
					// - a small-scale noise, for bringing in some small scale variation
					//float bigNoise = (float)TerrainUtil.InterpolatedNoise(x / 8.0, y / 8.0) * .5f + .5f; // map to 0.0 - 1.0
					//float smallNoise = (float)TerrainUtil.InterpolatedNoise(x + 33, y + 43) * .5f + .5f;
					//float hmod = heightvalue + smallNoise * 3f + S(S(bigNoise)) * 10f;
					var hmod =
						heightvalue +
						TerrainUtil.InterpolatedNoise(tileScalarX * (x + 33 + (int)location.X * mapbmp.Width), tileScalarY * (y + 43 + (int)location.Y * mapbmp.Height)) * 1.5f + 1.5f + // 0 - 3
						MathUtilities.SCurve(MathUtilities.SCurve(TerrainUtil.InterpolatedNoise(tileScalarX * (x + (int)location.X * mapbmp.Width) / 8.0, tileScalarY * (y + (int)location.Y * mapbmp.Height) / 8.0) * .5f + .5f)) * 10f; // 0 - 10

					// find the low/high values for this point (interpolated bilinearily)
					// (and remember, x=0,y=0 is SW)
					var low = terrain.ElevationSWLow * (1f - rowRatio) * (1f - columnRatio) +
						terrain.ElevationSELow * (1f - rowRatio) * columnRatio +
						terrain.ElevationNWLow * rowRatio * (1f - columnRatio) +
						terrain.ElevationNELow * rowRatio * columnRatio
					;
					var high = terrain.ElevationSWHigh * (1f - rowRatio) * (1f - columnRatio) +
						terrain.ElevationSEHigh * (1f - rowRatio) * columnRatio +
						terrain.ElevationNWHigh * rowRatio * (1f - columnRatio) +
						terrain.ElevationNEHigh * rowRatio * columnRatio
					;
					if (high < low) {
						// someone tried to fool us. High value should be higher than low every time
						var tmp = high;
						high = low;
						low = tmp;
					}

					Color result;
					if (heightvalue > terrain.WaterHeight) {
						HSV hsv;
						// Above water
						if (hmod <= low) {
							hsv = hsv1; // too low
						}
						else if (hmod >= high) {
							hsv = hsv4; // too high
						}
						else {
							// HSV-interpolate along the colors
							// first, rescale h to 0.0 - 1.0
							hmod = (hmod - low) / (high - low);
							// now we have to split: 0.00 => color1, 0.33 => color2, 0.67 => color3, 1.00 => color4
							if (hmod < 1d / 3d) {
								hsv = hsv1.InterpolateHSV(ref hsv2, (float)(hmod * 3d));
							}
							else if (hmod < 2d / 3d) {
								hsv = hsv2.InterpolateHSV(ref hsv3, (float)((hmod * 3d) - 1d));
							}
							else {
								hsv = hsv3.InterpolateHSV(ref hsv4, (float)((hmod * 3d) - 2d));
							}
						}

						result = hsv.ToColor();
					}
					else {
						// Under water.
						var deepwater = new HSV(_waterColor);
						var beachwater = new HSV(_beachColor);

						var water = deepwater.InterpolateHSV(ref beachwater, (float)MathUtilities.SCurve(heightvalue / terrain.WaterHeight));

						if (_waterOverlay == null) {
							result = water.ToColor();
						}
						else {
							// Overlay the water image
							var baseColor = water.ToColor();

							var overlayColor = _waterOverlay[x, y];

							var resultR = overlayColor.R + (baseColor.R * (255 - overlayColor.A) / 255);
							var resultG = overlayColor.G + (baseColor.G * (255 - overlayColor.A) / 255);
							var resultB = overlayColor.B + (baseColor.B * (255 - overlayColor.A) / 255);

							result = Color.FromArgb(resultR, resultG, resultB);
						}
					}

					// Shade the terrain for shadows
					//if (x < (mapbmp.Width - 1) && y < (mapbmp.Height - 1)) {
					//	var hfvaluecompare = getHeight(region.heightmapData, (x + 1) / (mapbmp.Width - 1), (y + 1) / (mapbmp.Height - 1)); // light from north-east => look at land height there
					//	if (Double.IsInfinity(hfvaluecompare) || Double.IsNaN(hfvaluecompare))
					//		hfvaluecompare = 0d;
					//
					//	var hfdiff = heightvalue - hfvaluecompare;  // => positive if NE is lower, negative if here is lower
					//	hfdiff *= 0.06d; // some random factor so "it looks good"
					//	if (hfdiff > 0.02d) {
					//		var highlightfactor = 0.18d;
					//		// NE is lower than here
					//		// We have to desaturate and lighten the land at the same time
					//		hsv.s = (hsv.s - (hfdiff * highlightfactor) > 0d) ? (float)(hsv.s - (hfdiff * highlightfactor)) : 0f;
					//		hsv.v = (hsv.v + (hfdiff * highlightfactor) < 1d) ? (float)(hsv.v + (hfdiff * highlightfactor)) : 1f;
					//	}
					//	else if (hfdiff < -0.02f) {
					//		var highlightfactor = 1.0d;
					//		// here is lower than NE:
					//		// We have to desaturate and blacken the land at the same time
					//		hsv.s = (hsv.s + (hfdiff * highlightfactor) > 0f) ? (float)(hsv.s + (hfdiff * highlightfactor)) : 0f;
					//		hsv.v = (hsv.v + (hfdiff * highlightfactor) > 0f) ? (float)(hsv.v + (hfdiff * highlightfactor)) : 0f;
					//	}
					//}

					mapbmp.Bitmap.SetPixel(x, yr, result.ToSkia());
				}
			}

		}

		private async Task DrawObjectsAsync(IEnumerable<Prim> prims, Terrain terrain, DirectBitmap mapbmp, CancellationToken cancellationToken) {
			var rasterizer = new SurfaceRasterizer(mapbmp.Width, mapbmp.Height);

			// Issue #23: keep the existing altitude filter for locally owned prim centers.
			double maxPrimHeight = terrain.TerrainHeightMin + 256.0;
			foreach (var prim in prims) {
				cancellationToken.ThrowIfCancellationRequested();
				if (prim.Rotation is not Quaternion localRotation || !IsUsable(localRotation)
					|| prim.RootRotation is Quaternion rootRotation && !IsUsable(rootRotation)) continue;
				if (prim.GroupPosition is not Vector3 pos || !IsFinite(pos)
					|| !IsFinite(prim.Scale) || prim.Scale.X <= 0 || prim.Scale.Y <= 0 || prim.Scale.Z <= 0)
					continue;
				var rot = Normalize(localRotation);
				if (prim.RootRotation is Quaternion root) {
					if (prim.Position is not Vector3 offset || !IsFinite(offset)) continue;
					root = Normalize(root);
					pos += offset * root;
					rot = Normalize(root * rot);
				}
				if (!IsFinite(pos)) continue;
				if (pos.X >= 0f && pos.X < 256f && pos.Y >= 0f && pos.Y < 256f && pos.Z >= maxPrimHeight)
					continue;

				if (!ExtraParams.TryRead(prim.ExtraParams, out var assetShape)) continue;
				GeometryMesh mesh;
				Primitive.TextureEntry entry = null;
				var faceTextures = new Dictionary<int, FaceTextureSampler>();
				if (assetShape is SculptReference sculpt) {
					// Types 1-4 are coarse sculpt maps. Type 5 meshes are a later stage and, like every
					// invalid, missing or failed sculpt, are omitted: never a box or parametric fallback.
					if (sculpt.Type == 5 || prim.Shape == null || prim.Shape.PCode != 9) continue;
					// A sculpt's local extent is at most half its scale diagonal from the center; skip the
					// asset read when even that sphere lies wholly outside the region (the exact mesh bounds
					// below are tighter, so this never changes a rendered result).
					float reach = prim.Scale.Length() * 0.5f;
					if (pos.X + reach <= 0 || pos.X - reach >= 256 || pos.Y + reach <= 0 || pos.Y - reach >= 256) continue;
					// Cheap omissions come before the expensive asset read: a malformed texture entry, or a
					// sculpt face that is invisible (alpha, invisiprim, unusable texture), never loads its map.
					if (!HasValidTextureEntry(prim.Texture)) continue;
					entry = new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);
					var face0 = await GetFaceTextureAsync(prim, 0, entry.GetFace(0), cancellationToken).ConfigureAwait(false);
					if (face0 == null) continue;
					faceTextures.Add(0, face0);
					// Grid detail follows the projected top-down footprint at this render resolution, so
					// small sculpts cost few triangles (the rasterizer aborts a tile over its triangle budget).
					mesh = await _assetGeometry.GetSculptAsync(sculpt, SculptMesher.SidesForFootprint(FootprintPixels(prim.Scale, rot, mapbmp)),
						cancellationToken).ConfigureAwait(false);
				}
				else mesh = _mesher.GetMesh(prim.Shape, cancellationToken);
				if (mesh == null) continue;
				var vertices = mesh.Vertices.Select(vertex => {
					var p = vertex.Position;
					return new Vector3(p.X * prim.Scale.X, p.Y * prim.Scale.Y, p.Z * prim.Scale.Z) * rot + pos;
				}).ToArray();
				if (Array.Exists(vertices, vertex => !IsFinite(vertex))) continue;
				float minX = vertices.Min(v => v.X), maxX = vertices.Max(v => v.X);
				float minY = vertices.Min(v => v.Y), maxY = vertices.Max(v => v.Y);
				if (minX >= 256 || maxX <= 0 || minY >= 256 || maxY <= 0) continue;
				if (!HasValidTextureEntry(prim.Texture)) continue;

				entry ??= new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);
				foreach (var triangle in mesh.Triangles) {
					cancellationToken.ThrowIfCancellationRequested();
					var (a, b, c, face) = triangle;
					if (MathUtilities.ZOfCrossDiff(ref vertices[a], ref vertices[b], ref vertices[c]) <= 0)
						continue;
					if (!faceTextures.TryGetValue(face, out var sampler)) {
						sampler = await GetFaceTextureAsync(prim, (uint)face, entry.GetFace((uint)face), cancellationToken).ConfigureAwait(false);
						faceTextures.Add(face, sampler);
					}
					cancellationToken.ThrowIfCancellationRequested();
					if (sampler != null) rasterizer.AddTriangle(vertices[a], vertices[b], vertices[c],
                        sampler.Transform(mesh.Vertices[a], prim.Scale), sampler.Transform(mesh.Vertices[b], prim.Scale),
                        sampler.Transform(mesh.Vertices[c], prim.Scale), sampler);
				}
			}

			rasterizer.Draw(terrain, mapbmp, cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
		}

		/// <summary>Larger horizontal extent of the rotated scale box, in pixels of the render bitmap.</summary>
		private static double FootprintPixels(Vector3 scale, Quaternion rotation, DirectBitmap bitmap) {
			var x = Vector3.UnitX * rotation; var y = Vector3.UnitY * rotation; var z = Vector3.UnitZ * rotation;
			double halfX = 0.5 * (Math.Abs((double)x.X) * scale.X + Math.Abs((double)y.X) * scale.Y + Math.Abs((double)z.X) * scale.Z);
			double halfY = 0.5 * (Math.Abs((double)x.Y) * scale.X + Math.Abs((double)y.Y) * scale.Y + Math.Abs((double)z.Y) * scale.Z);
			return Math.Max(2 * halfX * bitmap.Width / 256d, 2 * halfY * bitmap.Height / 256d);
		}

		private static bool IsFinite(Vector3 value) =>
			float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

		private static bool IsUsable(Quaternion value) {
			double normSquared = (double)value.X * value.X + (double)value.Y * value.Y
				+ (double)value.Z * value.Z + (double)value.W * value.W;
			// Vector rotation assumes unit quaternions. Persisted float rounding is
			// tolerated, but arbitrary scale must never lift buried geometry.
			return double.IsFinite(normSquared) && Math.Abs(normSquared - 1d) <= 0.001d;
		}

		private static Quaternion Normalize(Quaternion value) {
			double inverse = 1d / Math.Sqrt((double)value.X * value.X + (double)value.Y * value.Y
				+ (double)value.Z * value.Z + (double)value.W * value.W);
			return new Quaternion((float)(value.X * inverse), (float)(value.Y * inverse),
				(float)(value.Z * inverse), (float)(value.W * inverse));
		}

		// LibreMetaverse's reader tolerates truncated optional fields. Validate framing before handing it the original bytes.
		private static bool HasValidTextureEntry(ReadOnlySpan<byte> bytes) {
			ReadOnlySpan<byte> fieldWidths = [16, 4, 4, 4, 2, 2, 2, 1, 1];
			foreach (int width in fieldWidths)
				if (!ReadTextureField(ref bytes, width, mayEnd: false)) return false;

			// Glow is the last required field. Legacy material and render material UUID groups may follow.
			if (!ReadTextureField(ref bytes, 1, mayEnd: true)) return false;
			for (int i = 0; i < 2 && !bytes.IsEmpty; ++i)
				if (!ReadTextureField(ref bytes, 16, mayEnd: true)) return false;
			return bytes.IsEmpty;
		}

		private static bool ReadTextureField(ref ReadOnlySpan<byte> bytes, int width, bool mayEnd) {
			if (bytes.Length < width) return false;
			bytes = bytes[width..];
			ulong seenFaces = 0;
			while (!bytes.IsEmpty) {
				if (bytes[0] == 0) {
					bytes = bytes[1..];
					return true;
				}
				if (bytes[0] == 0x80) return false; // Noncanonical leading zero in a continuing mask.

				ulong mask = 0;
				byte value;
				do {
					if (bytes.IsEmpty || mask >= 1UL << (Primitive.TextureEntry.MAX_FACES - 7)) return false;
					value = bytes[0];
					bytes = bytes[1..];
					mask = (mask << 7) | (uint)(value & 0x7f);
				} while ((value & 0x80) != 0);

				if ((seenFaces & mask) != 0 || bytes.Length < width) return false;
				seenFaces |= mask;
				bytes = bytes[width..];
			}
			return mayEnd;
		}

		#region Utility Helpers

		internal static Vector3[] ComputeVertices(Vector3 pos, Quaternion rot, Vector3 scale) {
			var vertices = new Vector3[8];
			var radial_scale = scale * 0.5f;
			Vector3 rotated_radial_scale;

			/* * * * * * * * * * * * * * * * * * */
			// OBB VERTEX COMPUTATION
			/* * * * * * * * * * * * * * * * * * */

			/*
			Vertex pattern:
			# XYZ
			0 --+
			1 +-+
			2 +++
			3 -++
			4 ---
			5 +--
			6 ++-
			7 -+-
			*/
			rotated_radial_scale = new Vector3(-radial_scale.X, -radial_scale.Y, radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[0] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(radial_scale.X, -radial_scale.Y, radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[1] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(radial_scale.X, radial_scale.Y, radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[2] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(-radial_scale.X, radial_scale.Y, radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[3] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(-radial_scale.X, -radial_scale.Y, -radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[4] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(radial_scale.X, -radial_scale.Y, -radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[5] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(radial_scale.X, radial_scale.Y, -radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[6] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			rotated_radial_scale = new Vector3(-radial_scale.X, radial_scale.Y, -radial_scale.Z);
			rotated_radial_scale *= rot;
			vertices[7] = new Vector3(pos.X + rotated_radial_scale.X, pos.Y + rotated_radial_scale.Y, pos.Z + rotated_radial_scale.Z);

			return vertices;
		}

		private async Task<FaceTextureSampler> GetFaceTextureAsync(Prim prim, uint face, Primitive.TextureEntryFace faceTexture,
				CancellationToken cancellationToken) {
			var tint = faceTexture.RGBA;
			var id = faceTexture.TextureID.Guid;
			if (id == Guid.Empty || InvisibleTextureIds.Contains(id)
				|| !UnitChannel(tint.R) || !UnitChannel(tint.G) || !UnitChannel(tint.B) || !UnitChannel(tint.A)
				|| tint.A <= SurfaceRasterizer.InvisibleAlpha / 255f
				|| !float.IsFinite(faceTexture.RepeatU) || !float.IsFinite(faceTexture.RepeatV)
				|| !float.IsFinite(faceTexture.OffsetU) || !float.IsFinite(faceTexture.OffsetV)
				|| !float.IsFinite(faceTexture.Rotation)
                || faceTexture.TexMapType is not (MappingType.Default or MappingType.Planar))
				return default;

			Texture texture;
			try {
				texture = id == BlankTextureId ? Texture.DEFAULT
					: await _textures.GetAsync(id, Color.Transparent, cancellationToken).ConfigureAwait(false);
			}
			catch (TextureDecodeException error) {
				LOG.Warn($"Cannot decode texture {id} on face {face} of prim {prim.Id} in region {prim.RegionId}; omitting the face.", error);
				return default;
			}

			var sampler = new FaceTextureSampler(texture, faceTexture);
			return sampler.IsInvisible ? null : sampler;
		}

		private static bool UnitChannel(float value) => value >= 0 && value <= 1;

		#endregion
	}
}

