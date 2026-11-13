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
using Nini.Config;
using LibreMetaverse;

namespace Anaximander {
	public class OBBRenderer : IRegionRenderer {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

		private readonly Color _waterColor;
		private readonly Color _beachColor;
		private readonly Color[,] _waterOverlay;

		public struct DrawStruct {
			public float SortOrder;
			public Color Color;
			public Point[] Vertices;
		}

		private readonly TextureCache _textures;

		public OBBRenderer(IConfigSource config, TextureCache textures) {
			_textures = textures;
			var tileInfo = config.Configs["MapTileInfo"];

			_waterColor = Color.FromArgb(
				tileInfo?.GetInt("OceanColorRed", Constants.OceanColor.R) ?? Constants.OceanColor.R,
				tileInfo?.GetInt("OceanColorGreen", Constants.OceanColor.G) ?? Constants.OceanColor.G,
				tileInfo?.GetInt("OceanColorBlue", Constants.OceanColor.B) ?? Constants.OceanColor.B
			);
			_beachColor = Color.FromArgb(
				tileInfo?.GetInt("BeachColorRed", Constants.BeachColor.R) ?? Constants.BeachColor.R,
				tileInfo?.GetInt("BeachColorGreen", Constants.BeachColor.G) ?? Constants.BeachColor.G,
				tileInfo?.GetInt("BeachColorBlue", Constants.BeachColor.B) ?? Constants.BeachColor.B
			);

			var waterOverlayPath = tileInfo?.GetString("WaterOverlay", Constants.WaterOverlay) ?? Constants.WaterOverlay;

			var pixelScale = tileInfo?.GetInt("PixelScale", Constants.PixelScale) ?? Constants.PixelScale;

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

		private async Task<DirectBitmap> DrawObjectsAsync(IEnumerable<Prim> prims, Terrain terrain, DirectBitmap mapbmp, CancellationToken cancellationToken) {
			var scale_factor = mapbmp.Height / 256f;

			var drawdata_for_sorting = new List<DrawStruct>();

			// Skip prim Z at or above 256m above the minimum terrain height in the region.
			// Will still cause discrepencies when the terrain changes height drastically between regions and the prim is in the high "iffy" area. See Issue #23 on GitHub.
			var maxPrimHeight = terrain.TerrainHeightMin + 256.0;

			// Get all the faces for valid prims and prep them for drawing.
			foreach (var prim in prims) {
				cancellationToken.ThrowIfCancellationRequested();
				DrawStruct drawdata;

				var vertices = new Vector3[8];

				var pos_nullable = prim.ComputeWorldPosition();
				var rot_nullable = prim.ComputeWorldRotation();
				if (pos_nullable == null || rot_nullable == null) {
					return null;
				}

				var pos = (Vector3)pos_nullable;
				var rot = (Quaternion)rot_nullable;

				if (
					// skip prim in non-finite position
					float.IsNaN(pos.X) || float.IsNaN(pos.Y) ||
					float.IsInfinity(pos.X) || float.IsInfinity(pos.Y) ||
					// Ship prims that are out-of-bounds.
					(pos.X >= 0f && pos.X < 256f && pos.Y >= 0f && pos.Y < 256f && pos.Z >= maxPrimHeight)
				) {
					return null;
				}

				vertices = ComputeVertices(pos, rot, prim.Scale);

				/* * * * * * * * * * * * * * * * * * */
				// ISSUE #22 Megaprim blockage solver
				/* * * * * * * * * * * * * * * * * * */ {
					var minVec = new Vector2(vertices[0].X, vertices[0].Y);
					var maxVec = new Vector2(vertices[0].X, vertices[0].Y);
					for (var index = 1; index < 8; ++index) {
						var curVec = vertices[index];
						if (curVec.X < minVec.X) {
							minVec = new Vector2(curVec.X, minVec.Y);
						}
						if (curVec.Y < minVec.Y) {
							minVec = new Vector2(minVec.X, curVec.Y);
						}
						if (curVec.X > maxVec.X) {
							maxVec = new Vector2(curVec.X, maxVec.Y);
						}
						if (curVec.Y > maxVec.Y) {
							maxVec = new Vector2(maxVec.X, curVec.Y);
						}
					}

					if (
						maxVec.X - minVec.X >= 200 /* Number chosen from hipshot based on map observations. */
						&& maxVec.Y - minVec.Y >= 200
					) {
						// Skip oversized area covers.
						continue;
					}
				}

				/* * * * * * * * * * * * * * * * * * */
				// SORT HEIGHT CALC
				/* * * * * * * * * * * * * * * * * * */
				drawdata.SortOrder =
					Math.Max(vertices[0].Z,
						Math.Max(vertices[1].Z,
							Math.Max(vertices[2].Z,
								Math.Max(vertices[3].Z,
									Math.Max(vertices[4].Z,
										Math.Max(vertices[5].Z,
											Math.Max(vertices[6].Z,
												vertices[7].Z
											)
										)
									)
								)
							)
						)
					)
				;

				/* * * * * * * * * * * * * * * * * * */
				// OBB DRAWING PREPARATION PASS
				/* * * * * * * * * * * * * * * * * * */

				// Compute face 0 of OBB and add if facing up.
				if (MathUtilities.ZOfCrossDiff(ref vertices[0], ref vertices[1], ref vertices[3]) > 0) {
					drawdata.Color = await GetFaceColorAsync(prim, 0, cancellationToken).ConfigureAwait(false);

					drawdata.Vertices = new Point[4];
					drawdata.Vertices[0].X = (int)(vertices[0].X * scale_factor);
					drawdata.Vertices[0].Y = mapbmp.Height - (int)(vertices[0].Y * scale_factor);

					drawdata.Vertices[1].X = (int)(vertices[1].X * scale_factor);
					drawdata.Vertices[1].Y = mapbmp.Height - (int)(vertices[1].Y * scale_factor);

					drawdata.Vertices[2].X = (int)(vertices[2].X * scale_factor);
					drawdata.Vertices[2].Y = mapbmp.Height - (int)(vertices[2].Y * scale_factor);

					drawdata.Vertices[3].X = (int)(vertices[3].X * scale_factor);
					drawdata.Vertices[3].Y = mapbmp.Height - (int)(vertices[3].Y * scale_factor);

					drawdata_for_sorting.Add(drawdata);
				}

				// Compute face 1 of OBB and add if facing up.
				if (MathUtilities.ZOfCrossDiff(ref vertices[4], ref vertices[5], ref vertices[0]) > 0) {

					drawdata.Color = await GetFaceColorAsync(prim, 1, cancellationToken).ConfigureAwait(false);

					drawdata.Vertices = new Point[4];
					drawdata.Vertices[0].X = (int)(vertices[4].X * scale_factor);
					drawdata.Vertices[0].Y = mapbmp.Height - (int)(vertices[4].Y * scale_factor);

					drawdata.Vertices[1].X = (int)(vertices[5].X * scale_factor);
					drawdata.Vertices[1].Y = mapbmp.Height - (int)(vertices[5].Y * scale_factor);

					drawdata.Vertices[2].X = (int)(vertices[1].X * scale_factor);
					drawdata.Vertices[2].Y = mapbmp.Height - (int)(vertices[1].Y * scale_factor);

					drawdata.Vertices[3].X = (int)(vertices[0].X * scale_factor);
					drawdata.Vertices[3].Y = mapbmp.Height - (int)(vertices[0].Y * scale_factor);

					drawdata_for_sorting.Add(drawdata);
				}

				// Compute face 2 of OBB and add if facing up.
				if (MathUtilities.ZOfCrossDiff(ref vertices[5], ref vertices[6], ref vertices[1]) > 0) {
					drawdata.Color = await GetFaceColorAsync(prim, 2, cancellationToken).ConfigureAwait(false);

					drawdata.Vertices = new Point[4];
					drawdata.Vertices[0].X = (int)(vertices[5].X * scale_factor);
					drawdata.Vertices[0].Y = mapbmp.Height - (int)(vertices[5].Y * scale_factor);

					drawdata.Vertices[1].X = (int)(vertices[6].X * scale_factor);
					drawdata.Vertices[1].Y = mapbmp.Height - (int)(vertices[6].Y * scale_factor);

					drawdata.Vertices[2].X = (int)(vertices[2].X * scale_factor);
					drawdata.Vertices[2].Y = mapbmp.Height - (int)(vertices[2].Y * scale_factor);

					drawdata.Vertices[3].X = (int)(vertices[1].X * scale_factor);
					drawdata.Vertices[3].Y = mapbmp.Height - (int)(vertices[1].Y * scale_factor);

					drawdata_for_sorting.Add(drawdata);
				}

				// Compute face 3 of OBB and add if facing up.
				if (MathUtilities.ZOfCrossDiff(ref vertices[6], ref vertices[7], ref vertices[2]) > 0) {
					drawdata.Color = await GetFaceColorAsync(prim, 3, cancellationToken).ConfigureAwait(false);

					drawdata.Vertices = new Point[4];
					drawdata.Vertices[0].X = (int)(vertices[6].X * scale_factor);
					drawdata.Vertices[0].Y = mapbmp.Height - (int)(vertices[6].Y * scale_factor);

					drawdata.Vertices[1].X = (int)(vertices[7].X * scale_factor);
					drawdata.Vertices[1].Y = mapbmp.Height - (int)(vertices[7].Y * scale_factor);

					drawdata.Vertices[2].X = (int)(vertices[3].X * scale_factor);
					drawdata.Vertices[2].Y = mapbmp.Height - (int)(vertices[3].Y * scale_factor);

					drawdata.Vertices[3].X = (int)(vertices[2].X * scale_factor);
					drawdata.Vertices[3].Y = mapbmp.Height - (int)(vertices[2].Y * scale_factor);

					drawdata_for_sorting.Add(drawdata);
				}

				// Compute face 4 of OBB and add if facing up.
				if (MathUtilities.ZOfCrossDiff(ref vertices[7], ref vertices[4], ref vertices[3]) > 0) {
					drawdata.Color = await GetFaceColorAsync(prim, 4, cancellationToken).ConfigureAwait(false);

					drawdata.Vertices = new Point[4];
					drawdata.Vertices[0].X = (int)(vertices[7].X * scale_factor);
					drawdata.Vertices[0].Y = mapbmp.Height - (int)(vertices[7].Y * scale_factor);

					drawdata.Vertices[1].X = (int)(vertices[4].X * scale_factor);
					drawdata.Vertices[1].Y = mapbmp.Height - (int)(vertices[4].Y * scale_factor);

					drawdata.Vertices[2].X = (int)(vertices[0].X * scale_factor);
					drawdata.Vertices[2].Y = mapbmp.Height - (int)(vertices[0].Y * scale_factor);

					drawdata.Vertices[3].X = (int)(vertices[3].X * scale_factor);
					drawdata.Vertices[3].Y = mapbmp.Height - (int)(vertices[3].Y * scale_factor);

					drawdata_for_sorting.Add(drawdata);
				}

				// Compute face 5 of OBB and add if facing up.
				if (MathUtilities.ZOfCrossDiff(ref vertices[7], ref vertices[6], ref vertices[4]) > 0) {
					drawdata.Color = await GetFaceColorAsync(prim, 5, cancellationToken).ConfigureAwait(false);

					drawdata.Vertices = new Point[4];
					drawdata.Vertices[0].X = (int)(vertices[7].X * scale_factor);
					drawdata.Vertices[0].Y = mapbmp.Height - (int)(vertices[7].Y * scale_factor);

					drawdata.Vertices[1].X = (int)(vertices[6].X * scale_factor);
					drawdata.Vertices[1].Y = mapbmp.Height - (int)(vertices[6].Y * scale_factor);

					drawdata.Vertices[2].X = (int)(vertices[5].X * scale_factor);
					drawdata.Vertices[2].Y = mapbmp.Height - (int)(vertices[5].Y * scale_factor);

					drawdata.Vertices[3].X = (int)(vertices[4].X * scale_factor);
					drawdata.Vertices[3].Y = mapbmp.Height - (int)(vertices[4].Y * scale_factor);

					drawdata_for_sorting.Add(drawdata);
				}
			}

			// Sort faces by Z position
			drawdata_for_sorting.Sort((h1, h2) => h1.SortOrder.CompareTo(h2.SortOrder));

			// Draw the faces
			using (var canvas = new SKCanvas(mapbmp.Bitmap))
			using (var paint = new SKPaint { BlendMode = SKBlendMode.Src, IsAntialias = false, Style = SKPaintStyle.Fill }) {
				foreach (var face in drawdata_for_sorting) {
					cancellationToken.ThrowIfCancellationRequested();
					using var path = new SKPath { FillType = SKPathFillType.EvenOdd };
					path.AddPoly(face.Vertices.Select(p => new SKPoint(p.X, p.Y)).ToArray(), close: true);
					paint.Color = face.Color.ToSkia();
					canvas.DrawPath(path, paint);
				}
			}

			return mapbmp;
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

		private async Task<Color> GetFaceColorAsync(Prim prim, uint face, CancellationToken cancellationToken) {
			// Block sillyness that would cause an exception.
			if (face >= Primitive.TextureEntry.MAX_FACES) {
				return Color.Black;
			}

			var textures = new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);

			var facetexture = textures.GetFace(face);
			// GetFace throws a generic exception if the parameter is greater than MAX_FACES.

			// Compute a color from the texture data AND the color applied.  The operation is "Multiplication" aka per-pixel (A*B)/255 or if float in domain 0-1: (A*B)
			Texture texture = null;

			try {
				texture = await _textures.GetAsync(facetexture.TextureID.Guid, cancellationToken: cancellationToken).ConfigureAwait(false);
			}
			catch (TextureDecodeException e) {
				var location = prim.ComputeWorldPosition();
				LOG.Warn($"Error decoding image asset {facetexture.TextureID} on face {face} of prim {prim.Id} named '{prim.Name}' at {location} in region {prim.RegionId}, continuing using default texture.", e);
			}

			if (texture == null) {
				texture = Texture.DEFAULT;
			}

			return Color.FromArgb(
				Math.Max(0, Math.Min(255, (int)(facetexture.RGBA.R * 255f) * texture.AverageColor.R / 255)),
				Math.Max(0, Math.Min(255, (int)(facetexture.RGBA.G * 255f) * texture.AverageColor.G / 255)),
				Math.Max(0, Math.Min(255, (int)(facetexture.RGBA.B * 255f) * texture.AverageColor.B / 255))
			);
			// FromARGB can throw an exception if a parameter is outside 0-255, but that is prevented.
		}

		#endregion
	}
}

