using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using Anaximander.Plants;
using DataReader;
using LibreMetaverse;

namespace Anaximander.Tiles3D.Plants {
	/// <summary>
	/// A region's plants for its 3D tile (ADR 0080): the plant content (level 0 models, lit per the region's environment frames) and the casters of
	/// its shadows. The set is the 2D tile's (ADR 0039): the 2D plant pass decides it with the same scale filter, template cap, budgets and texture
	/// omission, counted at the 2D tile's size, over the same prim rows in the same order. A tree is delivered by the region that owns it (a neighbour's
	/// tree reaching in is the neighbour's), a grass blade by the region its base point is in (the 2D rule, which already leaves the others out); every
	/// kept tree casts. The species pictures are read at up to <see cref="PlantLook.MaxSide"/> texels from the asset itself
	/// (<see cref="OBBRenderer.GetPlantPictureAsync"/>), not from the 2D pass's 32-texel chain.
	/// </summary>
	internal sealed class RegionPlants {
		/// <summary>
		/// The version of the plant content and its shadows: part of a plant region's reuse key only, so a change re-bakes the regions with plants and
		/// leaves the others alone. 2: ADR 0082 (species pictures at their own resolution instead of one texel; the light grids, ADR 0082; plants
		/// cast on the structures).
		/// </summary>
		internal const int Version = 2;

		internal PlantContent Content { get; }
		internal List<(PlantModel Model, PlantLook Look, PlantInstance Instance)> Casters { get; } = new();
		/// <summary>The content's instances with the environment frame each is lit by (index into the field's frames; 0 when unlit), in content order:
		/// what the light grids are baked for (ADR 0082).</summary>
		internal List<(PlantGroup Group, int Index, int Frame)> Delivered { get; } = new();
		/// <summary>What the 2D pass decided (drawn, omitted by reason).</summary>
		internal OBBRenderer.PlantRenderStats Stats { get; private set; }

		private RegionPlants(PlantContent content) => Content = content;

		/// <summary>
		/// Runs the 2D plant decisions over <paramref name="prims"/> (the region's rows, neighbours' included, as the 2D tile reads them) at a tile of
		/// <paramref name="tilePixels"/> pixels and builds the region's plants. <paramref name="field"/> lights them (null: unlit, as the classic drape).
		/// </summary>
		internal static async Task<RegionPlants> BuildAsync(OBBRenderer renderer, Guid regionId, Terrain terrain, IReadOnlyList<Prim> prims, EnvironmentField field,
				int tilePixels, CancellationToken cancellationToken) {
			var plants = new RegionPlants(new PlantContent { Lod = 0 });
			// The pass decides synchronously; the pictures are read after it, so the kept plants are recorded in the pass's order first.
			var kept = new List<(PlantKind Kind, int Species, Guid Texture, int Frame, PlantInstance Instance, bool Delivered)>();
			var samplers = new Dictionary<Guid, FaceTextureSampler>();
			int FrameAt(double x, double y) => field == null ? 0
				: field.FrameOfCell(Math.Clamp((int)Math.Floor(x / ParcelBitmap.CellMetres), 0, ParcelBitmap.CellsPerSide - 1),
					Math.Clamp((int)Math.Floor(y / ParcelBitmap.CellMetres), 0, ParcelBitmap.CellsPerSide - 1));
			var pass = new OBBRenderer.PlantPass(renderer, tilePixels, tilePixels, terrain) {
				TreeDrawn = (prim, species, rotation, radius, position, sampler) => {
					samplers.TryAdd(species.Texture.Guid, sampler);
					var instance = new PlantInstance(position + new Vector3(0, 0, LindenPlantTable.BaseOffsetZ), rotation, new Vector3(radius, radius, radius));
					kept.Add((PlantKind.Tree, species.Species, species.Texture.Guid, FrameAt(position.X, position.Y), instance, prim.RegionId == null || prim.RegionId == regionId));
				},
				GrassDrawn = (prim, species, position, sampler) => {
					samplers.TryAdd(species.Texture.Guid, sampler);
					foreach (var blade in GrassLayout.Blades) {
						// The 2D rule (GrassPlacement.Place): a blade off the region or over no finite terrain is left out.
						float x = position.X + blade.X * prim.Scale.X, y = position.Y + blade.Y * prim.Scale.Y;
						if (!(x >= 0 && x < 256 && y >= 0 && y < 256)) continue;
						double ground = GrassPlacement.GroundAt(terrain, x, y);
						if (!double.IsFinite(ground)) continue;
						var (translation, turn, scale) = PlantModels.Blade(species, blade, x, y, (float)ground);
						kept.Add((PlantKind.Grass, species.Species, species.Texture.Guid, FrameAt(x, y), new PlantInstance(translation, turn, scale), true));
					}
				},
			};
			await OBBRenderer.ForEachRegionPrimAsync(prims, Structures.StructureBake.MaxPrimHeight(terrain),
				(prim, position, rotation) => prim.IsTree ? pass.AddTreeAsync(prim, position, rotation, cancellationToken) : pass.AddGrassAsync(prim, position, cancellationToken),
				(_, _, _) => Task.CompletedTask, cancellationToken).ConfigureAwait(false);
			plants.Stats = pass.Stats;

			// Each species' picture, at its own resolution up to PlantLook.MaxSide. The 2D sampler's chain is the fallback only when the
			// asset cannot be read again (it was just read for the 2D decision, so this is a failure between two reads).
			var levels = new Dictionary<Guid, ImmutableArray<TextureMip>>();
			foreach (var (_, _, texture, _, _, _) in kept) {
				if (levels.ContainsKey(texture)) continue;
				MaskVariant picture = null;
				try { picture = await renderer.GetPlantPictureAsync(texture, cancellationToken).ConfigureAwait(false); }
				catch (TextureDecodeException) { }
				if (picture == null) AssetMisses.Note(AssetMissKind.Texture, texture);
				levels[texture] = picture?.Levels ?? samplers[texture].Texture.Levels;
			}
			var looks = new Dictionary<(Guid Texture, int Frame), PlantLook>();
			foreach (var (kind, species, texture, frame, instance, delivered) in kept) {
				if (!looks.TryGetValue((texture, frame), out var look))
					looks[(texture, frame)] = look = PlantLook.Of(levels[texture], field?.Frames[frame], OBBRenderer.PlantAlphaCutoff);
				plants.Casters.Add((PlantModels.Get(kind, species, 0), look, instance));
				if (!delivered) continue;
				var group = plants.Content.GroupFor(kind, species, look);
				group.Instances.Add(instance);
				plants.Delivered.Add((group, group.Instances.Count - 1, frame));
			}
			return plants;
		}

		/// <summary>
		/// The prim rows the 2D plant pass reads, in query order: every Linden plant the shared prim loop would hand it (placed, not omitted by the
		/// altitude policy). Empty for a region without plants, whose reuse key then stays what it was before plants had a 3D content.
		/// </summary>
		internal static List<Prim> Inputs(IEnumerable<Prim> prims, double maxPrimHeight) {
			var inputs = new List<Prim>();
			foreach (var prim in prims)
				if (prim.IsPlant && OBBRenderer.TryPlace(prim, out var position, out _) && !OBBRenderer.AboveAltitude(position, maxPrimHeight)) inputs.Add(prim);
			return inputs;
		}
	}
}
