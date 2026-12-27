// OBBRenderer.PbrTerrain.cs
//
// PBR terrain (ADR 0086): the region's region_terrain_materials row read beside its terrain, and its four materials made ready to
// draw (ViewerTerrain.PbrTerrain). The viewer draws the materials as soon as one of them loads and the legacy textures only when none does
// (llvlcomposition.cpp, LLTerrainMaterials::getMaterialType and makeMaterialsReady, non-strict; ADR 0086's 2026-12-19 amendment):
// a slot whose material is missing or unreadable is the glTF default material, a missing or undecodable texture is white (a flat normal map), and
// only a region with no usable material draws its legacy textures, with one warning repeated only when the reason changes.
// Transport failures, the read deadline and cancellation propagate, as for every asset (ADR 0024).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.ViewerTerrain;
using DataReader;

namespace Anaximander {
	public partial class OBBRenderer {
		/// <summary>Test seam: where a region's terrain material row comes from (production: <see cref="Region.GetTerrainMaterialsAsync"/>, SELECT only).</summary>
		internal Func<Region, CancellationToken, Task<TerrainMaterialsRow>> TerrainMaterialsSource { get; set; } = (region, ct) => region.GetTerrainMaterialsAsync(ct);

		/// <summary>Where the PBR terrain fallback warning goes (tests); null logs it.</summary>
		internal Action<string> TerrainWarning { get; set; }

		private readonly ConcurrentDictionary<Guid, string> _terrainWarned = new();

		/// <summary>The region's terrain material set, or null when it uses its legacy textures (no table, no row, a null id).</summary>
		internal async Task<TerrainMaterialSet> ReadTerrainMaterialsAsync(Region region, CancellationToken cancellationToken) {
			var row = await TerrainMaterialsSource(region, cancellationToken).ConfigureAwait(false)
				?? throw new InvalidOperationException($"Terrain material read failed for {region.Id}.");
			cancellationToken.ThrowIfCancellationRequested();
			return TerrainMaterialSet.From(region.Id, row);
		}

		/// <summary>
		/// The set's four terrain materials with their textures, drawn as the viewer draws them (ADR 0086; <c>llvlcomposition.cpp</c>
		/// <c>makeMaterialsReady</c> non-strict, <c>lldrawpoolterrain.cpp</c> <c>renderFullShaderPBR</c>, <c>llfetchedgltfmaterial.cpp</c>): a slot whose material is
		/// missing or not readable is <c>LLGLTFMaterial::sDefault</c> (white, metallic 1, roughness 1, no textures) with no override, a texture that is
		/// missing or cannot be decoded is white (flat for a normal map), and the legacy textures (null) only when no material of the four loads. An
		/// overrides blob that cannot be read is no overrides at all, as a viewer whose query of the region fails applies none (<c>llviewerregion.cpp</c>,
		/// <c>LLPBRTerrainFeatures::queryRegionCoro</c>); the override-to-none id is a valid override that removes the texture. A material or texture
		/// that is missing is noted for a 3D bake's reuse record, so it is drawn again once the asset exists.
		/// </summary>
		internal async Task<PbrTerrain> LoadPbrTerrainAsync(TerrainMaterialSet set, CancellationToken cancellationToken) {
			if (set == null || _textures == null) return null;
			var faults = new List<string>();
			PbrOverrideSet overrides = PbrOverrideSet.None;
			string overridesFault = null;
			if (set.OverridesOversizeBytes is long oversize) overridesFault = $"its terrain overrides are {oversize} bytes, over the {TerrainMaterialsRow.MaxOverrideBytes}-byte limit";
			else if (set.Overrides != null) {
				overrides = PbrOverrideBlob.ReadTerrain(set.Overrides, ct: cancellationToken);
				if (!overrides.IsUsable) { overridesFault = $"its terrain overrides cannot be read ({overrides.Reason})"; overrides = PbrOverrideSet.None; }
			}
			if (overridesFault != null) faults.Add(overridesFault + ", so it is drawn without them");
			var materials = new PbrTerrainMaterial[4];
			int loaded = 0;
			for (int slot = 0; slot < 4; ++slot) {
				var id = set.Materials[slot];
				var read = await _textures.GetMaterialAsync(id, cancellationToken).ConfigureAwait(false);
				cancellationToken.ThrowIfCancellationRequested();
				if (read.Status != PbrMaterialStatus.Ok) {
					AssetMisses.Note(AssetMissKind.Material, id);
					faults.Add($"terrain material {slot + 1} ({id}) {(read.Status == PbrMaterialStatus.Missing ? "is missing" : "is not readable: " + read.Reason)}");
					materials[slot] = DefaultTerrainMaterial();
					continue;
				}
				var values = PbrMaterialMerge.Apply(read.Values, overrides.TryGet(slot, out var over) ? over : null);
				if (values.Transforms.Any(t => !float.IsFinite(t.OffsetX) || !float.IsFinite(t.OffsetY) || !float.IsFinite(t.ScaleX) || !float.IsFinite(t.ScaleY) || !float.IsFinite(t.Rotation))) {
					faults.Add($"terrain material {slot + 1} ({id}) has a texture transform that is not finite");
					materials[slot] = DefaultTerrainMaterial();
					continue;
				}
				++loaded;
				async Task<Texture> Load(int textureSlot, string what) {
					var textureId = values.TextureIds[textureSlot];
					if (textureId == Guid.Empty) return null;
					try {
						var texture = await _textures.GetTerrainDetailIfPresentAsync(textureId, cancellationToken).ConfigureAwait(false);
						if (texture != null) return texture;
						AssetMisses.Note(AssetMissKind.Texture, textureId);
						faults.Add($"the {what} texture {textureId} of terrain material {slot + 1} ({id}) is missing");
					}
					catch (TextureDecodeException error) {
						AssetMisses.Note(AssetMissKind.Texture, textureId);
						LOG.Debug($"Cannot decode terrain material texture {textureId}.", error);
						faults.Add($"the {what} texture {textureId} of terrain material {slot + 1} ({id}) cannot be decoded");
					}
					return null;
				}
				var baseTexture = await Load(PbrMaterialValues.BaseColorSlot, "base colour").ConfigureAwait(false);
				var orm = await Load(PbrMaterialValues.MetallicRoughnessSlot, "metallic-roughness").ConfigureAwait(false);
				var emissive = await Load(PbrMaterialValues.EmissiveSlot, "emissive").ConfigureAwait(false);
				var normal = await Load(PbrMaterialValues.NormalSlot, "normal").ConfigureAwait(false);
				materials[slot] = new PbrTerrainMaterial(values, baseTexture, orm, emissive, normal);
			}
			cancellationToken.ThrowIfCancellationRequested();
			if (loaded == 0) {
				Warn(set.Region, $"Region {set.Region}: no terrain material of its four loads ({string.Join("; ", faults)}); drawing its legacy terrain textures, as the viewer does until a terrain material loads.");
				return null;
			}
			if (faults.Count > 0)
				Warn(set.Region, $"Region {set.Region}: drawing its terrain materials, as the viewer does while some of them are unusable: {string.Join("; ", faults)}.");
			else _terrainWarned.TryRemove(set.Region, out _);
			return new PbrTerrain(materials);
		}

		/// <summary>The viewer's <c>LLGLTFMaterial::sDefault</c> as a terrain slot: base white, metallic 1, roughness 1, no emissive, no textures.</summary>
		private static PbrTerrainMaterial DefaultTerrainMaterial() => new(new PbrMaterialValues(), null, null, null, null);

		// One warning per region and reason: repeated renders of an unchanged fault stay quiet, a changed fault speaks again.
		private void Warn(Guid region, string message) {
			if (_terrainWarned.TryGetValue(region, out var last) && last == message) return;
			_terrainWarned[region] = message;
			if (TerrainWarning != null) TerrainWarning(message); else LOG.Warn(message);
		}
	}
}
