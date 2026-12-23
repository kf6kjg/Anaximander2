// OBBRenderer.Drape.cs
//
// The 3D tileset's drape (ADR 0058): the region's ground as the 2D tile draws it before any prim, through the very same passes. Nothing here
// decides how ground looks. In order, per texel: (1) the base colour (the terrain pass's unfogged colour), (2) the E2 light grade with the
// sun's shadow and the local lights and projectors, (3) the E1 water fog for a submerged texel, (4) the E7 water surface. No prim is drawn, but
// for the surfaces that lie on the ground (ADR 0097): given the bake's map of them, they are painted over (2) and under (3) by the 2D tile's own fragments.
// Only the overhead haze (E3) is skipped, because it models the map's overhead camera and a 3D view looks from any angle. The lighting is
// baked into these pixels (KHR_materials_unlit). Shadows (ADR 0063, which supersedes 0058's "no prim casts a shadow"): given the structure
// bake's traced shadows, the sun's share is traced from each texel (the bed from the bed, the water surface from the surface; water never
// blocks light) and each projector's along its segment, through the bake's voxel grid and the terrain, instead of the 2D height field and
// depth maps; without them (tests, the classic drape) the passes are the 2D tile's with an empty prim list.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using DataReader;
using LibreMetaverse;

namespace Anaximander {
	public partial class OBBRenderer {
		/// <summary>
		/// Reads the region's terrain, environment and lights and draws its drape into <paramref name="bitmap"/>. Returns the terrain that was drawn,
		/// so the mesh is built from the same heights as the picture.
		/// </summary>
		internal async Task<Terrain> RenderDrapeFromAsync(Region region, DirectBitmap bitmap, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			var terrain = await region.GetTerrainAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Terrain read failed for {region.Id}.");
			cancellationToken.ThrowIfCancellationRequested();
			var environment = await ResolveEnvironmentFieldAsync(region, cancellationToken).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			var lights = await ResolveFieldLightsAsync(region, environment, cancellationToken).ConfigureAwait(false);
			var terrainMaterials = await ReadTerrainMaterialsAsync(region, cancellationToken).ConfigureAwait(false);
			await RenderDrapeAsync(terrain, region.Location.Value, bitmap, cancellationToken, environment, lights, terrainMaterials: terrainMaterials).ConfigureAwait(false);
			return terrain;
		}

		/// <summary>
		/// The region's lights as its 2D tile and drape use them (ADR 0034, 0047): the light query's rows placed and ranked by the same code (the 128
		/// cap, none with a cell size asked for, the reach, the canonical order) with each kept projector's image bound. The 3D structure bake (ADR 0063) grades its texels with
		/// these and binds its own traced projector shadows; nothing here is 3D-specific.
		/// </summary>
		internal async Task<SceneLights> SceneLightsForAsync(Terrain terrain, IEnumerable<PrimLight> lights, CancellationToken cancellationToken) {
			var scene = SceneLights.Create(SceneLightsOf(lights, terrain.TerrainHeightMin + 256.0, cancellationToken), Unlimited);
			return await BindProjectorTexturesAsync(scene, cancellationToken).ConfigureAwait(false);
		}

		/// <summary>
		/// What of this renderer, beyond the region's own rows, can change its drape (ADR 0063, part of the region's 3D reuse key): the classic
		/// water and beach colours, the ocean overlay, and the test seams that switch passes off.
		/// </summary>
		internal void WriteDrapeKey(Tiles3D.Structures.StructureInputKey.Writer w) {
			w.Int(_waterColor.ToArgb()); w.Int(_beachColor.ToArgb());
			// The overlay as the drape draws it (at the region-leaf size, ADR 0067).
			var overlay = OverlayFor(Tiles3D.DrapeDensity.RegionLeafPixels);
			if (overlay == null) w.Int(-1);
			else {
				w.Int(overlay.GetLength(0)); w.Int(overlay.GetLength(1));
				foreach (var c in overlay) w.Int(c.ToArgb());
			}
			w.Int((CastShadows ? 1 : 0) | (CastProjectorShadows ? 2 : 0) | (DrawWaterSurface ? 4 : 0));
		}

		/// <summary>The drape of a terrain at a grid location (see the file comment); a null field is the classic MapTileInfo path. A terrain material set
		/// (ADR 0086) draws PBR terrain, through the same passes as the 2D tile. The surfaces of <paramref name="paint"/> are painted onto it (ADR 0097; null: none).</summary>
		internal async Task<DirectBitmap> RenderDrapeAsync(Terrain terrain, Vector2 location, DirectBitmap bitmap, CancellationToken cancellationToken,
				EnvironmentField environment = null, IEnumerable<PrimLight> lights = null, IDrapeShadows traced = null,
				ViewerTerrain.TerrainMaterialSet terrainMaterials = null, Tiles3D.Structures.GroundPaint paint = null) {
			var pixels = environment == null ? null : new PixelEnvironment(environment, bitmap.Width, bitmap.Height);
			var terrainColors = pixels == null ? null : new SkiaSharp.SKColor[checked(bitmap.Width * bitmap.Height)];
			var pbrTerrain = await LoadPbrTerrainAsync(terrainMaterials, cancellationToken).ConfigureAwait(false);
			var pbrField = await TerrainToBitmapAsync(terrain, location, bitmap, cancellationToken, pixels, terrainColors, pbrTerrain).ConfigureAwait(false);
			await DrawObjectsAsync(Array.Empty<Prim>(), terrain, bitmap, cancellationToken, pixels, terrainColors, lights, location, overheadHaze: false, traced,
				pbrField, paint).ConfigureAwait(false);
			return bitmap;
		}
	}
}
