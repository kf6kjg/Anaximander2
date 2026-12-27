// OBBRenderer.Rows.cs
//
// Everything a region's tiles are drawn from, read in one place (ADR 0100): the 2D tile and the 3D bake draw from these rows, and the region's change digests are made
// of the same rows, so an input that is read here and left out of the digests can be found by looking at one record.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using DataReader;

namespace Anaximander {
	/// <summary>The rows one region's tiles are drawn from.</summary>
	/// <param name="Prims">The region's prims, then its adjacent regions' shifted into its frame, posed (ADR 0092) as the 2D tile poses them.</param>
	/// <param name="Environment">The resolved environment field; null with environments disabled.</param>
	/// <param name="Lights">The light query's rows; null with environments disabled.</param>
	/// <param name="TerrainMaterials">The region's PBR terrain set (ADR 0086); null for the legacy textures.</param>
	/// <param name="Adjacent">The adjacent regions' terrains, which only the 3D bake uses; null when it does not run.</param>
	/// <param name="Scripted">Which of the prims a script can change.</param>
	internal sealed record RegionRows(Terrain Terrain, IReadOnlyList<Prim> Prims, EnvironmentField Environment, IReadOnlyList<PrimLight> Lights,
		ViewerTerrain.TerrainMaterialSet TerrainMaterials, IReadOnlyList<AdjacentTerrain> Adjacent, ScriptedObjects Scripted);

	public partial class OBBRenderer {
		/// <summary>Test seam: where a region's rows come from; null reads its database.</summary>
		internal Func<Region, CancellationToken, Task<RegionRows>> RowSource { get; set; }
		/// <summary>Receives why the scripted objects could not be read, once a cause; null logs it.</summary>
		internal Action<string> ScriptedWarning { get; set; }
		private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _scriptedWarned = new();

		/// <param name="adjacentTerrain">Read the adjacent regions' terrains too, for the 3D bake.</param>
		internal async Task<RegionRows> ReadRowsAsync(Region region, bool adjacentTerrain, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			RegionRows rows;
			if (RowSource != null) rows = await RowSource(region, cancellationToken).ConfigureAwait(false);
			else {
				// Before the prims: an object that comes or goes in between then differs from what the next run reads, and is drawn.
				var scripted = await region.GetScriptedObjectsAsync(cancellationToken).ConfigureAwait(false);
				var terrain = await region.GetTerrainAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Terrain read failed for {region.Id}.");
				var prims = await region.GetPrimsAsync(cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException($"Prim read failed for {region.Id}.");
				var environment = await ResolveEnvironmentFieldAsync(region, cancellationToken).ConfigureAwait(false);
				var lights = await ResolveFieldLightsAsync(region, environment, cancellationToken).ConfigureAwait(false);
				var terrainMaterials = await ReadTerrainMaterialsAsync(region, cancellationToken).ConfigureAwait(false);
				var adjacent = adjacentTerrain ? await region.GetAdjacentTerrainsAsync(cancellationToken).ConfigureAwait(false) : null;
				if (scripted.Failure is { } failure && _scriptedWarned.TryAdd(failure, true)) {
					string message = $"The scripts of region {region.Id} or one of its neighbours cannot be read ({failure}); its objects count as unscripted, so any change to them is drawn.";
					if (ScriptedWarning != null) ScriptedWarning(message); else LOG.Warn(message);
				}
				rows = new RegionRows(terrain, prims, environment, lights, terrainMaterials, adjacent, scripted);
			}
			cancellationToken.ThrowIfCancellationRequested();
			await PoseAnimeshAsync(rows.Prims, cancellationToken).ConfigureAwait(false);
			return rows;
		}

		/// <summary>Draws a region's 2D tile from rows already read.</summary>
		internal Task<DirectBitmap> RenderTileFromAsync(Region region, RegionRows rows, DirectBitmap bitmap, CancellationToken cancellationToken) {
			NotePaths(region.Id, rows.Environment);
			return RenderAsync(rows.Terrain, region.Location.Value, rows.Prims, bitmap, cancellationToken, rows.Environment, rows.Lights, rows.TerrainMaterials);
		}
	}
}
