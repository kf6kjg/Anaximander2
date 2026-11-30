// OBBRenderer.Plants.cs
//
// Linden trees on the map (Brief 05 stage T2, ADR 0039). A tree prim becomes the committed species template (bark mesh plus leaf cards that
// turn about their branch axes to face up), placed from the prim's position, rotation and |scale|, and is fed to the same rasterizer as every
// other surface. Its faces use the species texture as ADR 0030 alpha masks (cutoff 128), so ragged leaf edges show the terrain and opaque
// texels cast shadows through the existing height field. Grass (stage T3) is one flat card per blade of a fixed 32-blade layout, lying on the terrain.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using Anaximander.Geometry;
using Anaximander.Plants;
using DataReader;
using LibreMetaverse;

namespace Anaximander {
	public partial class OBBRenderer {
		/// <summary>The viewer draws plants as alpha masks with minimum alpha 0.5 (lldrawpooltree.cpp lines 62 and 125): a source alpha of 128 or more passes.</summary>
		internal const byte PlantAlphaCutoff = 128;

		/// <summary>Per-render triangle share of all plants: a quarter of the raster triangle budget (65,536 of 262,144).</summary>
		/// <remarks>
		/// Sculpt and mesh prims keep their own half (<see cref="DefaultAssetTriangleShare"/>), so a render may hold 196,608 asset and plant triangles at most
		/// and parametric prims, which have no share of their own, keep at least the remaining quarter. A tree that would pass its share is omitted, in query
		/// order, never simplified; the 8192-triangle cap of one template (<see cref="TreeTemplateBuilder.MaximumTriangles"/>) is separate.
		/// </remarks>
		internal static readonly int DefaultPlantTriangleShare = RasterTriangleBudget / 4;
		/// <summary>Per-render pixel-test share of all plants: a quarter of the rasterizer's pixel-test budget, so one huge tree cannot abort the tile.</summary>
		internal const long DefaultPlantPixelShare = SurfaceRasterizer.MaxPixelTests / 4;
		/// <summary>Per-render triangle share of all grass: an eighth of the raster triangle budget (32,768), apart from the trees' quarter so a meadow cannot starve the trees (rows come in GroupPositionZ order)
		/// and the trees cannot starve a meadow. With the assets' half, trees and grass leave parametric prims, which have no share, at least the remaining eighth.</summary>
		internal static readonly int DefaultGrassTriangleShare = RasterTriangleBudget / 8;
		/// <summary>Per-render pixel-test share of all grass: an eighth of the rasterizer's pixel-test budget.</summary>
		internal const long DefaultGrassPixelShare = SurfaceRasterizer.MaxPixelTests / 8;

		/// <summary>Test seam: the plant triangle share applied by this renderer.</summary>
		internal int PlantTriangleShare { get; set; } = DefaultPlantTriangleShare;
		/// <summary>Test seam: the plant pixel-test share applied by this renderer.</summary>
		internal long PlantPixelShare { get; set; } = DefaultPlantPixelShare;
		/// <summary>Test seam: the grass triangle share applied by this renderer.</summary>
		internal int GrassTriangleShare { get; set; } = DefaultGrassTriangleShare;
		/// <summary>Test seam: the grass pixel-test share applied by this renderer.</summary>
		internal long GrassPixelShare { get; set; } = DefaultGrassPixelShare;
		/// <summary>Test seam: the triangle cap of one tree template (an over-cap species is omitted).</summary>
		internal int PlantTemplateTriangleCap { get; set; } = TreeTemplateBuilder.MaximumTriangles;
		/// <summary>Test/diagnostic: what the most recent render did with plants (last writer wins, like <see cref="LastAssetShare"/>).</summary>
		internal PlantRenderStats LastPlants { get; private set; }

		/// <summary>What one render did with plants: plants drawn (of which grass objects), rasterized triangles they counted (trees and grass; <c>GrassTriangles</c> is the grass part), and the plants left out by reason;
		/// <c>GrassBladesOmitted</c> counts blades of drawn grass left out for lying off the region or over terrain with no height.</summary>
		internal readonly record struct PlantRenderStats(int Drawn, long Triangles, int OmittedForScale, int OmittedForTexture, int OmittedForBudget,
			int OmittedOffTile, int OmittedForTemplate, int GrassDrawn, int TemplateBuilds, int GrassBladesOmitted = 0, long GrassTriangles = 0);

		/// <summary>
		/// One render's plants. Everything it keeps (template cache, texture memo, counters) dies with the render; nothing is static. The render
		/// loop is sequential, so only the template cache needs to be thread-safe, and it is.
		/// </summary>
		private sealed class PlantPass {
			private readonly OBBRenderer _owner;
			private readonly SurfaceRasterizer _rasterizer;
			private readonly DirectBitmap _bitmap;
			private readonly TreeTemplateCache _templates;
			// Render-local: the one sampler every face of a species' trees shares, or null once the species texture was found unusable in THIS render
			// (missing, undecodable, or no texel reaches the cutoff). It stops N trees of one species costing N reads and N warnings; it is never a cache of success across renders.
			private readonly Dictionary<Guid, FaceTextureSampler> _samplers = new();
			private readonly PrimMaterials _noMaterials = new(null);
			private readonly Terrain _terrain;
			private long _triangles, _pixelTests, _grassTriangles, _grassPixelTests;
			private int _drawn, _omittedScale, _omittedTexture, _omittedBudget, _omittedOffTile, _omittedTemplate, _grass, _grassBladesOmitted;

			/// <summary>The render's projector shadow collector (ADR 0047, P2), or null: a drawn plant can shadow a projector like any prim.</summary>
			internal ProjectorCasters Casters { get; set; }

			internal PlantPass(OBBRenderer owner, SurfaceRasterizer rasterizer, DirectBitmap bitmap, Terrain terrain) {
				_owner = owner; _rasterizer = rasterizer; _bitmap = bitmap; _terrain = terrain;
				_templates = new TreeTemplateCache(owner.PlantTemplateTriangleCap);
			}

			/// <summary>Draws one tree prim at its world position and rotation, or omits it (never a colour fallback, never a simplified shape).</summary>
			internal async Task AddTreeAsync(Prim prim, Vector3 position, Quaternion rotation, CancellationToken cancellationToken) {
				var species = LindenPlantTable.ResolveTree(prim.State ?? 0);
				var bounds = TreeTemplateBuilder.GetBounds(species.Species);
				if (bounds == null) { ++_omittedTemplate; return; } // The full-detail template is over the triangle cap.
				float radius = PlantPlacement.Radius(prim.Scale);
				if (!(radius > 0)) { ++_omittedScale; return; }
				var size = PlantPlacement.RenderedSize(bounds.Value, radius);
				if (!PlantPlacement.PassesScaleFilter(prim.Scale, size)) { ++_omittedScale; return; }
				// Every tree is judged first on what its template says; no asset is read for a tree that cannot be drawn.
				if (_triangles >= _owner.PlantTriangleShare || _pixelTests >= _owner.PlantPixelShare) { ++_omittedBudget; return; }
				var template = _templates.Get(species.Species, TreeTemplateBuilder.SidesForFootprint(FootprintPixels(size, rotation, _bitmap)));
				if (template == null) { ++_omittedTemplate; return; }
				var placed = PlantPlacement.Place(template, rotation, radius, position);
				var vertices = placed.Positions();
				if (Array.Exists(vertices, vertex => !IsFinite(vertex))) { ++_omittedOffTile; return; }
				float minX = float.PositiveInfinity, maxX = float.NegativeInfinity, minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
				foreach (var v in vertices) { minX = Math.Min(minX, v.X); maxX = Math.Max(maxX, v.X); minY = Math.Min(minY, v.Y); maxY = Math.Max(maxY, v.Y); }
				if (minX >= 256 || maxX <= 0 || minY >= 256 || maxY <= 0) { ++_omittedOffTile; return; }

				var sampler = await SamplerAsync(prim, species.Texture, cancellationToken).ConfigureAwait(false);
				if (sampler == null) { ++_omittedTexture; return; }
				int counted = CountRasterized(placed.Triangles, vertices, _bitmap.Width, _bitmap.Height, out long pixelTests);
				if (_triangles + counted > _owner.PlantTriangleShare || _pixelTests + pixelTests > _owner.PlantPixelShare) { ++_omittedBudget; return; }
				_triangles += counted; _pixelTests += pixelTests; ++_drawn;
				Rasterize(prim, placed, vertices, sampler, cancellationToken);
			}

			/// <summary>
			/// Draws one grass prim (PCode 95): the species by State (an undefined one falls back as the viewer does), a fixed 32-blade layout scaled by the prim's scale around its X and Y
			/// (rotation and Z ignored, as the viewer ignores them), each blade a flat card at the terrain height under it plus half its height. Terrain heights are the very
			/// samples the terrain pass and the depth test use; a blade outside the region or over a terrain sample with no finite height is left out, never placed at a guessed height.
			/// </summary>
			internal async Task AddGrassAsync(Prim prim, Vector3 position, CancellationToken cancellationToken) {
				var species = LindenPlantTable.ResolveGrass(prim.State ?? 0);
				var size = GrassPlacement.RenderedSize(species, prim.Scale);
				if (!PlantPlacement.PassesScaleFilter(prim.Scale, size)) { ++_omittedScale; return; }
				if (_grassTriangles >= _owner.GrassTriangleShare || _grassPixelTests >= _owner.GrassPixelShare) { ++_omittedBudget; return; }
				var placed = GrassPlacement.Place(species, prim.Scale, position, (x, y) => GrassPlacement.GroundAt(_terrain, x, y), out int omittedBlades);
				if (placed == null) { ++_omittedOffTile; _grassBladesOmitted += omittedBlades; return; }
				var vertices = placed.Positions();
				var sampler = await SamplerAsync(prim, species.Texture, cancellationToken).ConfigureAwait(false);
				if (sampler == null) { ++_omittedTexture; return; }
				int counted = CountRasterized(placed.Triangles, vertices, _bitmap.Width, _bitmap.Height, out long pixelTests);
				if (_grassTriangles + counted > _owner.GrassTriangleShare || _grassPixelTests + pixelTests > _owner.GrassPixelShare) { ++_omittedBudget; return; }
				_grassTriangles += counted; _grassPixelTests += pixelTests; ++_drawn; ++_grass; _grassBladesOmitted += omittedBlades;
				Rasterize(prim, placed, vertices, sampler, cancellationToken);
			}

			private void Rasterize(Prim prim, PlacedPlant placed, Vector3[] vertices, FaceTextureSampler sampler, CancellationToken cancellationToken) {
				int[] shadowing = null;
				if (Casters != null) {
					var min = new Vec3(vertices.Min(v => v.X), vertices.Min(v => v.Y), vertices.Min(v => v.Z));
					var max = new Vec3(vertices.Max(v => v.X), vertices.Max(v => v.Y), vertices.Max(v => v.Z));
					shadowing = Casters.Reaching(min, max);
				}
				foreach (var (a, b, c, _) in placed.Triangles) {
					cancellationToken.ThrowIfCancellationRequested();
					var seeing = shadowing == null ? null : Casters.Seeing(shadowing, ToVec3(vertices[a]), ToVec3(vertices[b]), ToVec3(vertices[c]));
					if (seeing != null)
						Casters.Add(seeing, prim.Id, ToVec3(vertices[a]), ToVec3(vertices[b]), ToVec3(vertices[c]), sampler,
							sampler.Transform(placed.Vertices[a], Vector3.One), sampler.Transform(placed.Vertices[b], Vector3.One), sampler.Transform(placed.Vertices[c], Vector3.One));
					if (MathUtilities.ZOfCrossDiff(ref vertices[a], ref vertices[b], ref vertices[c]) <= 0) continue;
					// Every face is the species texture with the identity transform; a plant is never emissive.
					_rasterizer.AddTriangle(vertices[a], vertices[b], vertices[c], sampler.Transform(placed.Vertices[a], Vector3.One),
						sampler.Transform(placed.Vertices[b], Vector3.One), sampler.Transform(placed.Vertices[c], Vector3.One), sampler, false);
				}
			}

			// The synthesized texture entry (ADR 0039): the species texture, white, full alpha, no material, no fullbright or glow, for every face.
			// It goes through the one per-face sampler path with the alpha-mask material, so the processed store's mask variants are reused.
			private async Task<FaceTextureSampler> SamplerAsync(Prim prim, UUID texture, CancellationToken cancellationToken) {
				var id = texture.Guid;
				if (_samplers.TryGetValue(id, out var known)) return known;
				var entry = new Primitive.TextureEntry(texture);
				var face = entry.DefaultTexture;
				face.RGBA = Color4.White; face.RepeatU = 1; face.RepeatV = 1; face.OffsetU = 0; face.OffsetV = 0; face.Rotation = 0;
				face.Fullbright = false; face.Glow = 0; face.MaterialID = UUID.Zero; face.TexMapType = MappingType.Default;
				var sampler = await _owner.GetFaceTextureAsync(prim, TreeTemplateBuilder.LeafFace, entry.GetFace(TreeTemplateBuilder.LeafFace), _noMaterials,
					cancellationToken, new FaceMaterial(FaceMaterialKind.Mask, PlantAlphaCutoff, MaterialOmission.None)).ConfigureAwait(false);
				if (sampler == null) LOG.Warn($"Omitting the plants of species texture {id} in this render: the texture is missing, cannot be decoded or has no texel at alpha {PlantAlphaCutoff} or more.");
				_samplers[id] = sampler;
				return sampler;
			}

			internal void Finish() {
				_owner.LastPlants = new PlantRenderStats(_drawn, _triangles + _grassTriangles, _omittedScale, _omittedTexture, _omittedBudget, _omittedOffTile, _omittedTemplate, _grass, _templates.Builds, _grassBladesOmitted, _grassTriangles);
				if (_omittedBudget > 0)
					LOG.Warn($"{_omittedBudget} tree(s) were omitted because the plants of this render reached their share of {_owner.PlantTriangleShare} triangles or {_owner.PlantPixelShare} pixel tests.");
			}
		}
	}
}
