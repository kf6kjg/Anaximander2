// OBBRenderer.Drape.cs
//
// The 3D tileset's drape (ADR 0058): the region's ground as the 2D tile draws it before any prim, through the very same passes. Nothing here
// decides how ground looks: the terrain pass, the environment's water fog (E1), light grade (E2), terrain-only shadows (E4) and water surface (E7)
// run exactly as for a region tile, with an empty prim list, so no prim is drawn and none casts a shadow. Only the overhead haze (E3) is skipped,
// because it models the map's overhead camera and a 3D view looks from any angle. The lighting is baked into these pixels (KHR_materials_unlit).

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
			await RenderDrapeAsync(terrain, region.Location.Value, bitmap, cancellationToken, environment, lights).ConfigureAwait(false);
			return terrain;
		}

		/// <summary>The drape of a terrain at a grid location (see the file comment); a null field is the classic MapTileInfo path.</summary>
		internal async Task<DirectBitmap> RenderDrapeAsync(Terrain terrain, Vector2 location, DirectBitmap bitmap, CancellationToken cancellationToken,
				EnvironmentField environment = null, IEnumerable<PrimLight> lights = null) {
			var pixels = environment == null ? null : new PixelEnvironment(environment, bitmap.Width, bitmap.Height);
			var terrainColors = pixels == null ? null : new SkiaSharp.SKColor[checked(bitmap.Width * bitmap.Height)];
			await TerrainToBitmapAsync(terrain, location, bitmap, cancellationToken, pixels, terrainColors).ConfigureAwait(false);
			await DrawObjectsAsync(Array.Empty<Prim>(), terrain, bitmap, cancellationToken, pixels, terrainColors, lights, location, overheadHaze: false)
				.ConfigureAwait(false);
			return bitmap;
		}
	}
}
