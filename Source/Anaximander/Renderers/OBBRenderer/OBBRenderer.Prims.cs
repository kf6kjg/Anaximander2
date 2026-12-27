// OBBRenderer.Prims.cs
//
// The one per-prim geometry path (ADR 0056): placement, the parametric/sculpt/mesh shape, cheap omissions before asset reads, the
// asset triangle share, texture samplers and the triangles a prim submits. Region tiles and Anax-rendered live sprites both draw prims
// through it, so every renderer step reaches both. What only a tile has (the region square, the altitude filter, plants, projector
// shadow casters, the environment's emissive faces) is configured by the caller, not decided here.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using Anaximander.Geometry;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;

namespace Anaximander {
	public partial class OBBRenderer {
		/// <summary>Where one triangle of a prim goes: world vertices in meters (counterclockwise from above), texture coordinates, sampler and emissive flag.</summary>
		internal delegate void PrimTriangleSink(Vector3 a, Vector3 b, Vector3 c, TextureCoordinate uvA, TextureCoordinate uvB, TextureCoordinate uvC,
			FaceTextureSampler sampler, bool emissive);

		/// <summary>
		/// A prim's render position and rotation: a usable rotation (and root rotation), a finite position and a scale the prim kind allows,
		/// a child composed with its root. False omits the prim. Region-only filters (the altitude bound) are the caller's.
		/// A posed prim (ADR 0092) stands where its linkset's root does; a mesh read only for its skeleton is nowhere without a pose.
		/// </summary>
		internal static bool TryPlace(Prim prim, out Vector3 pos, out Quaternion rot) => TryPlace(prim, false, out pos, out rot);

		/// <param name="stored">In the frame of the region that owns the prim, from the position that region stores (<see cref="Prim.StoredGroupPosition"/>): the same bits
		/// whichever region reads it. Add <see cref="Prim.FrameOffset"/>, in double precision, for the reader's frame.</param>
		internal static bool TryPlace(Prim prim, bool stored, out Vector3 pos, out Quaternion rot) {
			pos = default; rot = default;
			if (prim.Pose is AnimeshPose pose) {
				if (pose.Omitted) return false;
				(pos, rot) = (stored ? pose.StoredPosition : pose.Position, pose.Rotation);
				return true;
			}
			if (prim.OnlyWhenPosed) return false;
			if (prim.Rotation is not Quaternion localRotation || !IsUsable(localRotation)
				|| prim.RootRotation is Quaternion rootRotation && !IsUsable(rootRotation)) return false;
			// A Linden plant (ADR 0039) is drawn from its species and |scale| alone, so an axis of zero does not make it unusable.
			bool plant = prim.IsPlant;
			if ((stored ? prim.StoredGroupPosition : prim.GroupPosition) is not Vector3 group || !IsFinite(group) || !IsFinite(prim.Scale)
				|| (plant ? !(prim.Scale.Length() > 0) : prim.Scale.X <= 0 || prim.Scale.Y <= 0 || prim.Scale.Z <= 0))
				return false;
			pos = group;
			rot = Normalize(localRotation);
			if (prim.RootRotation is Quaternion root) {
				if (prim.Position is not Vector3 offset || !IsFinite(offset)) return false;
				root = Normalize(root);
				pos += offset * root;
				rot = Normalize(root * rot);
			}
			return IsFinite(pos);
		}

		/// <summary>
		/// The one prim loop of a region render (ADR 0056, 0060): every prim the query returned, in its order, placed by <see cref="TryPlace"/> and
		/// kept from the altitude policy (issue #23: a locally owned prim centre at or above <paramref name="maxPrimHeight"/> is omitted), goes to
		/// <paramref name="plant"/> when it is a Linden plant and to <paramref name="other"/> otherwise. The 2D tile and the 3D structure bake both
		/// walk their prims through this.
		/// </summary>
		internal static async Task ForEachRegionPrimAsync(IEnumerable<Prim> prims, double maxPrimHeight,
				Func<Prim, Vector3, Quaternion, Task> plant, Func<Prim, Vector3, Quaternion, Task> other, CancellationToken cancellationToken) {
			foreach (var prim in prims) {
				cancellationToken.ThrowIfCancellationRequested();
				// A PCode 111 row (NewTree) is no object in any viewer (ADR 0081): nothing is drawn or cast for it.
				if (prim.IsNeverDrawn) continue;
				if (!TryPlace(prim, out var pos, out var rot)) continue;
				if (AboveAltitude(pos, maxPrimHeight)) continue;
				if (prim.IsPlant) await plant(prim, pos, rot).ConfigureAwait(false);
				else await other(prim, pos, rot).ConfigureAwait(false);
			}
		}

		/// <summary>The altitude policy (issue #23): a prim centre inside the region square at or above <paramref name="maxPrimHeight"/> is omitted.</summary>
		internal static bool AboveAltitude(Vector3 pos, double maxPrimHeight) =>
			pos.X >= 0f && pos.X < 256f && pos.Y >= 0f && pos.Y < 256f && pos.Z >= maxPrimHeight;

		/// <summary>
		/// Repeats a read the 3D structure bake missed (ADR 0060) outside any bake: true when it still gives nothing (the asset is
		/// still absent, or still over a limit or invalid), false when it now gives something. A failed read (a deadline, a transport error) is
		/// false too: unknown, so the caller bakes. The caller's cancellation propagates.
		/// </summary>
		internal async Task<bool> ReadsNothingAsync(AssetMiss miss, CancellationToken cancellationToken) {
			try {
				switch (miss.Kind) {
					case AssetMissKind.Texture: return await _textures.GetIfPresentAsync(miss.Id, cancellationToken).ConfigureAwait(false) == null;
					case AssetMissKind.Mask: return await _textures.GetMaskAsync(miss.Id, (byte)miss.Arg, cancellationToken).ConfigureAwait(false) == null;
					case AssetMissKind.Mesh: return await _assetGeometry.GetMeshAsync(miss.Id, miss.Arg, cancellationToken).ConfigureAwait(false) == null;
					case AssetMissKind.Material: return (await _textures.GetMaterialAsync(miss.Id, cancellationToken).ConfigureAwait(false)).Status != PbrMaterialStatus.Ok;
					case AssetMissKind.Sculpt:
						var (type, mirror, invert, sides) = AssetMiss.SplitSculptArg(miss.Arg);
						return await _assetGeometry.GetSculptAsync(new SculptReference(miss.Id, type, mirror, invert), sides, cancellationToken).ConfigureAwait(false) == null;
					default: return false;
				}
			}
			catch (TextureDecodeException) { return true; } // There, and as unusable as it was.
			catch (Exception) when (!cancellationToken.IsCancellationRequested) { return false; }
		}

		/// <summary>
		/// One render's non-plant prims. Everything it keeps (the omitted-mesh memo, the asset share counters) dies with the render.
		/// The render loop is sequential; the shared asset and mesh caches it reads are the renderer's and are thread-safe.
		/// </summary>
		internal sealed class PrimPass {
			private readonly OBBRenderer _owner;
			private readonly PrimTriangleSink _sink;
			private readonly double _width, _height;
			private readonly bool _regionBounded;
			// Render-local only: (asset, detail) pairs already judged unusable in THIS render. Never persisted, never carried to the
			// next render, never a success cache: it only stops N identical omitted meshes costing N reads, parses and warnings.
			private readonly HashSet<(Guid, int)> _omittedMeshes = new();

			/// <param name="width">Pixels across 256 m at the render's density (a tile's bitmap width), for asset level of detail.</param>
			/// <param name="height">Pixels along 256 m at the render's density.</param>
			/// <param name="regionBounded">Omit prims wholly outside the region square [0, 256)², and skip their asset reads.</param>
			internal PrimPass(OBBRenderer owner, PrimTriangleSink sink, double width, double height, bool regionBounded) {
				_owner = owner; _sink = sink; _width = width; _height = height; _regionBounded = regionBounded;
			}

			/// <summary>Per-render triangle share of asset-derived prims; a prim that would pass it is omitted.</summary>
			internal int AssetTriangleShare { get; init; } = int.MaxValue;
			/// <summary>The triangles of an asset prim counted against <see cref="AssetTriangleShare"/>.</summary>
			internal Func<IReadOnlyList<MeshTriangle>, Vector3[], int> CountAssetTriangles { get; init; } = (drawn, _) => drawn.Count;
			/// <summary>Called whenever an asset prim was counted or omitted after its geometry was known.</summary>
			internal Action ShareChanged { get; init; }
			/// <summary>Called with every asset (sculpt map, mesh or texture) before it is read; it may throw to refuse the read.</summary>
			internal Action<Guid> ChargeRead { get; init; }
			/// <summary>Called with the placed vertices of each prim about to submit triangles, its hidden and downward faces included.</summary>
			internal Action<Vector3[]> Placed { get; init; }
			/// <summary>Read the fullbright and glow fields of each face (an environment grades the picture).</summary>
			internal bool ReadEmissive { get; init; }
			/// <summary>The projector shadow casters collecting this render's triangles, or null.</summary>
			internal ProjectorCasters Casters { get; set; }
			/// <summary>
			/// Submit every triangle of a drawn face, the downward ones included (the 3D structure bake, ADR 0060). False (the 2D picture) keeps
			/// the top-down cut: only an upward face reaches the sink.
			/// </summary>
			internal bool AllFacings { get; init; }
			/// <summary>Read the vertex normals of each triangle submitted (<see cref="VertexNormals"/>), for its light (ADR 0099). Not without an environment, where nothing is lit.</summary>
			internal bool ReadNormals { get; init; }
			/// <summary>
			/// With <see cref="ReadNormals"/>, the unit vertex normals of the triangle the sink is being given, in the region's axes, as the viewer has them: the asset's own for a mesh
			/// or sculpt, <see cref="GeometryMesh.Shading"/> for a parametric prim, the pose's for a mesh posed on a skeleton. Zero for a vertex that has none.
			/// </summary>
			internal (Vector3 A, Vector3 B, Vector3 C) VertexNormals { get; private set; }
			/// <summary>
			/// Metres the region square is grown by on every side for <c>regionBounded</c> (the 3D bake's margin, ADR 0060); 0 (the 2D picture) is
			/// the square itself.
			/// </summary>
			internal float RegionMargin { get; init; }
			/// <summary>
			/// Lifts <c>regionBounded</c> for the next prims added (the 3D bake sets it for a region's own prims when it has a void edge: they are
			/// drawn whole over the void however far they reach, ADR 0063).
			/// </summary>
			internal bool Unbounded { get; set; }
			/// <summary>
			/// How far the frame of the next prims added lies from the region's, metres: the 3D bake places a neighbour's prims in that neighbour's own frame
			/// (<see cref="TryPlace(Prim, bool, out Vector3, out Quaternion)"/>) and adds the shift in double precision, so two regions get the same vertices (ADR 0097). It moves the
			/// region square of <c>regionBounded</c> only; the sink gets the vertices as they were placed.
			/// </summary>
			internal Vector2? StoredFrame { get; set; }
			/// <summary>The mesh detail tier to read (the 3D bake's own tier, ADR 0060); null follows the prim's footprint at this density.</summary>
			internal int? MeshDetail { get; init; }
			/// <summary>
			/// The cell the prims are drawn for when a cell size is asked for (ADR 0093), metres: the bake's voxel, or a pixel of the 2D tile. Round prims get
			/// the sides, sculpts the grid and faces the texels it needs, up to the viewer's finest and the picture's own. 0 (auto) keeps ADR 0026's 12
			/// sides, ADR 0027's texels and a sculpt grid that follows the footprint.
			/// </summary>
			internal double Cell { get; init; }
			/// <summary>
			/// Whether <see cref="Cell"/> 0.25 m and 0 can submit different things: a sculpt, a round prim whose 12 sides show, or a face with a picture of
			/// more than one colour. Known in either case, so that a region without any is not baked again when the setting changes.
			/// </summary>
			internal bool DependsOnCell { get; private set; }
			/// <summary>The bytes of the finer texture levels this pass holds (<see cref="TextureCache.GetSharpAsync"/>).</summary>
			internal long TextureBytes { get; private set; }
			private readonly Dictionary<TextureSource, SharpTexture> _sharp = new();
			internal long AssetTriangles { get; private set; }
			internal int ShareOmitted { get; private set; }

			private Task<FaceTextureSampler> FaceTextureAsync(Prim prim, uint face, Primitive.TextureEntryFace faceTexture, PrimMaterials materials,
					CancellationToken cancellationToken) =>
				MakeFaceSamplerAsync(_owner._textures, faceTexture, materials, cancellationToken, chargeRead: ChargeRead, prim: prim, face: face);

			/// <summary>Submits the triangles of one non-plant prim placed by <see cref="TryPlace"/>.</summary>
			internal async Task AddAsync(Prim prim, Vector3 pos, Quaternion rot, CancellationToken cancellationToken) {
				if (!ExtraParams.TryRead(prim.ExtraParams, out var assetShape, out _, out _, out var pbrFaces)) return;
				// The region square with its margin, in the frame the prim is placed in.
				var shift = StoredFrame ?? default;
				float west = -RegionMargin - shift.X, east = 256 + RegionMargin - shift.X, south = -RegionMargin - shift.Y, north = 256 + RegionMargin - shift.Y;
				// Once the share is spent no further asset prim can fit: do not even read its asset.
				if (assetShape != null && AssetTriangles >= AssetTriangleShare) { ++ShareOmitted; return; }
				GeometryMesh mesh;
				RiggedMesh posedRig = null;
				Vector3[] placed = null; // a posed mesh's vertices, already in the region (its texture coordinates stay those of the stored mesh, as in the viewer)
				Primitive.TextureEntry entry = null;
				// Legacy materials apply to every prim kind through the one per-face sampler function below.
				// The blob is parsed at most once, and only if some face of this prim references a material.
				// A face the render-material parameter lists is a PBR face, drawn from its material (ADR 0083).
				var materials = new PrimMaterials(prim.Materials, ct: cancellationToken, pbr: pbrFaces);
				var faceTextures = new Dictionary<int, FaceTextureSampler>();
				var meshPlanarFilter = false;
				if (assetShape is SculptReference meshReference && meshReference.Type == AssetGeometryCache.MeshType) {
					// Type 5: an uploaded mesh. Its simplified HIGH LOD becomes ordinary coarse geometry with the asset's
					// face ordinals as TE faces. Anything invalid, unsupported, missing, oversized or undecodable is
					// omitted: never a box or parametric fallback, never cached as success. Faces whose material cannot be
					// drawn with certainty (an uncertain or undrawable PBR material, malformed blob, unknown id, default mode)
					// are omitted too.
					if (prim.Shape == null || prim.Shape.PCode != 9) return;
					var posed = prim.Pose as AnimeshPose;
					float meshReach = prim.Scale.Length() * 0.5f;
					// A posed mesh reaches where its pose says, which its prim's scale does not (ADR 0092).
					if (_regionBounded && !Unbounded && (posed != null
						? posed.Max.X <= -RegionMargin || posed.Min.X >= 256 + RegionMargin || posed.Max.Y <= -RegionMargin || posed.Min.Y >= 256 + RegionMargin
						: pos.X + meshReach <= west || pos.X - meshReach >= east || pos.Y + meshReach <= south || pos.Y - meshReach >= north)) return;
					if (!HasValidTextureEntry(prim.Texture)) return;
					entry = new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);
					// Face 0 may legitimately be an empty slot, so only a mesh whose every possible face is invisible skips the read.
					if (AllMeshFacesInvisible(entry, materials)) return;
					if (posed != null) {
						ChargeRead?.Invoke(meshReference.Asset);
						if (await _owner._textures.GetRiggedMeshAsync(meshReference.Asset, cancellationToken).ConfigureAwait(false) is not { Mesh: { } rigged }) {
							// It was there when the object was posed.
							AssetMisses.Note(AssetMissKind.Mesh, meshReference.Asset, MeshDetail ?? MeshSimplifier.DetailForFootprint(FootprintPixels(prim.Scale, rot, _width, _height)));
							return;
						}
						mesh = rigged.Mesh; posedRig = rigged;
						placed = posed.Place(rigged, cancellationToken, stored: StoredFrame != null);
					}
					else {
						var meshKey = (meshReference.Asset, MeshDetail ?? MeshSimplifier.DetailForFootprint(FootprintPixels(prim.Scale, rot, _width, _height)));
						if (_omittedMeshes.Contains(meshKey)) return;
						ChargeRead?.Invoke(meshKey.Asset);
						mesh = await _owner._assetGeometry.GetMeshAsync(meshKey.Asset, meshKey.Item2, cancellationToken).ConfigureAwait(false);
						if (mesh == null) { _omittedMeshes.Add(meshKey); return; }
					}
					mesh = MeshGeometryBuilder.ApplyModifiers(mesh, meshReference.Mirror, meshReference.Invert);
					meshPlanarFilter = true;
				}
				else if (assetShape is SculptReference sculpt) {
					// Types 1-4 are coarse sculpt maps. Like every invalid, missing or failed sculpt they are
					// omitted rather than replaced by a box or parametric fallback.
					if (prim.Shape == null || prim.Shape.PCode != 9) return;
					// A sculpt's local extent is at most half its scale diagonal from the center; skip the
					// asset read when even that sphere lies wholly outside the region (the exact mesh bounds
					// below are tighter, so this never changes a rendered result).
					float reach = prim.Scale.Length() * 0.5f;
					if (_regionBounded && !Unbounded && (pos.X + reach <= west || pos.X - reach >= east || pos.Y + reach <= south || pos.Y - reach >= north)) return;
					// Cheap omissions come before the expensive asset read: a malformed texture entry, or a
					// sculpt face that is invisible (alpha, invisiprim, unusable texture), never loads its map.
					if (!HasValidTextureEntry(prim.Texture)) return;
					entry = new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);
					var face0 = await FaceTextureAsync(prim, 0, entry.GetFace(0), materials, cancellationToken).ConfigureAwait(false);
					if (face0 == null) return;
					faceTextures.Add(0, face0);
					// Grid detail follows the projected top-down footprint at this render resolution, so
					// small sculpts cost few triangles (the rasterizer aborts a tile over its triangle budget).
					ChargeRead?.Invoke(sculpt.Asset);
					mesh = await _owner._assetGeometry.GetSculptAsync(sculpt,
						Cell > 0 ? SculptMesher.SidesForCell(prim.Scale, Cell) : SculptMesher.SidesForFootprint(FootprintPixels(prim.Scale, rot, _width, _height)),
						cancellationToken).ConfigureAwait(false);
					DependsOnCell = true;
				}
				else {
					bool finest = ParametricMesher.NeedsFinest(prim.Shape, prim.Scale, Cell > 0 ? Cell : StructureBake.RegionVoxel);
					DependsOnCell |= finest;
					mesh = _owner._mesher.GetMesh(prim.Shape, finest && Cell > 0, cancellationToken);
					if (mesh == null && finest && Cell > 0 && (mesh = _owner._mesher.GetMesh(prim.Shape, cancellationToken)) != null)
						LOG.Warn($"Prim {prim.Id} is drawn with 12 sides to a circle: its finer mesh cannot be made.");
				}
				if (mesh == null) return;
				var vertices = placed ?? mesh.Vertices.Select(vertex => {
					var p = vertex.Position;
					return new Vector3(p.X * prim.Scale.X, p.Y * prim.Scale.Y, p.Z * prim.Scale.Z) * rot + pos;
				}).ToArray();
				if (Array.Exists(vertices, vertex => !IsFinite(vertex))) return;
				float minX = vertices.Min(v => v.X), maxX = vertices.Max(v => v.X);
				float minY = vertices.Min(v => v.Y), maxY = vertices.Max(v => v.Y);
				if (_regionBounded && !Unbounded && (minX >= east || maxX <= west || minY >= north || maxY <= south)) return;
				if (!HasValidTextureEntry(prim.Texture)) return;

				entry ??= new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length);
				IReadOnlyList<MeshTriangle> drawn = meshPlanarFilter ? WithoutUnmappableTriangles(mesh, entry).ToArray() : mesh.Triangles;
				if (assetShape != null) {
					int counted = CountAssetTriangles(drawn, vertices);
					if (AssetTriangles + counted > AssetTriangleShare) { ++ShareOmitted; ShareChanged?.Invoke(); return; }
					AssetTriangles += counted; ShareChanged?.Invoke();
				}
				Placed?.Invoke(vertices);
				Vector3[] normals = null;
				if (ReadNormals) {
					if (placed != null) normals = ((AnimeshPose)prim.Pose).PlaceNormals(posedRig, mesh, cancellationToken);
					else {
						normals = new Vector3[mesh.Vertices.Length];
						for (int i = 0; i < normals.Length; ++i) normals[i] = SmoothNormals.Turn(mesh.NormalForLight(i), prim.Scale, rot);
					}
				}
				var faceEmissive = ReadEmissive ? new Dictionary<int, bool>() : null;
				var sharpened = new HashSet<int>();
				// P2: the projectors this prim may shadow (its every drawn face can block one, not only those facing up), or null.
				var casters = Casters;
				var shadowing = casters?.Reaching(new Vec3(minX, minY, vertices.Min(v => v.Z)), new Vec3(maxX, maxY, vertices.Max(v => v.Z)));
				foreach (var triangle in drawn) {
					cancellationToken.ThrowIfCancellationRequested();
					var (a, b, c, face) = triangle;
					// The picture's own test, unchanged (a NaN cross product is not "downward"): only an upward face is drawn.
					bool downward = MathUtilities.ZOfCrossDiff(ref vertices[a], ref vertices[b], ref vertices[c]) <= 0;
					// The projectors that see this triangle (facing them, inside their frustum), or null. A face that only a projector could need
					// is not even textured when none sees it.
					var seeing = shadowing == null ? null : casters.Seeing(shadowing, ToVec3(vertices[a]), ToVec3(vertices[b]), ToVec3(vertices[c]));
					if (downward && seeing == null && !AllFacings)
						continue;
					if (!faceTextures.TryGetValue(face, out var sampler)) {
						sampler = await FaceTextureAsync(prim, (uint)face, entry.GetFace((uint)face), materials, cancellationToken).ConfigureAwait(false);
						faceTextures.Add(face, sampler);
					}
					if (sampler != null && sharpened.Add(face)) faceTextures[face] = sampler = await SharpenAsync(sampler, face, mesh, drawn, vertices, prim, cancellationToken).ConfigureAwait(false);
					cancellationToken.ThrowIfCancellationRequested();
					if (sampler == null) continue;
					if (seeing != null)
						casters.Add(seeing, prim.Id, ToVec3(vertices[a]), ToVec3(vertices[b]), ToVec3(vertices[c]), sampler,
							sampler.Transform(mesh.Vertices[a], prim.Scale), sampler.Transform(mesh.Vertices[b], prim.Scale), sampler.Transform(mesh.Vertices[c], prim.Scale));
					if (downward && !AllFacings) continue;
					// Fullbright and glow are read from the face's texture-entry fields (bump byte bit 5; the glow byte). A PBR face is lit whatever
					// they say: its emissive term is its light.
					bool emissive = false;
					if (faceEmissive != null && sampler.Pbr == null && !faceEmissive.TryGetValue(face, out emissive)) {
						var texture = entry.GetFace((uint)face);
						faceEmissive.Add(face, emissive = texture.Fullbright || texture.Glow > 0);
					}
					VertexNormals = normals == null ? default : (normals[a], normals[b], normals[c]);
					_sink(vertices[a], vertices[b], vertices[c],
						sampler.Transform(mesh.Vertices[a], prim.Scale), sampler.Transform(mesh.Vertices[b], prim.Scale),
						sampler.Transform(mesh.Vertices[c], prim.Scale), sampler, emissive);
				}
			}

			/// <summary>
			/// A face's sampler for <see cref="Cell"/> (ADR 0093): its picture read as the mean over each cell, with levels fine enough that a texel is no
			/// larger than a cell on the face, or all the picture has. The sampler as it is without a cell.
			/// </summary>
			private async Task<FaceTextureSampler> SharpenAsync(FaceTextureSampler sampler, int face, GeometryMesh mesh, IReadOnlyList<MeshTriangle> drawn, Vector3[] vertices,
					Prim prim, CancellationToken cancellationToken) {
				var data = sampler.Pbr?.Data;
				bool picture = sampler.Texture.Levels.Length > 1;
				if (!picture && data == null) return sampler; // one colour
				DependsOnCell = true;
				if (!(Cell > 0)) return sampler;
				async Task<Texture> Finer(Texture texture, TextureSource source, Func<TextureCoordinate, TextureCoordinate> coordinate) {
					// A chain below its cap holds all the picture has.
					var top = texture.Levels[^1];
					int cap = source.Chain == TextureChain.Opaque ? ViewerTerrain.TerrainDetail.MaximumAxis : TextureMipBuilder.MaximumAxis;
					if (Math.Max(top.Width, top.Height) < cap) return texture;
					var stretches = new List<TextureFootprint.Stretch>();
					foreach (var (a, b, c, of) in drawn) {
						if (of != face || !AllFacings && MathUtilities.ZOfCrossDiff(ref vertices[a], ref vertices[b], ref vertices[c]) <= 0) continue;
						TextureCoordinate At(int vertex) => coordinate(sampler.Transform(mesh.Vertices[vertex], prim.Scale));
						if (TextureFootprint.StretchOf(ToVec3(vertices[a]), ToVec3(vertices[b]), ToVec3(vertices[c]), At(a), At(b), At(c)) is { } stretch) stretches.Add(stretch);
					}
					var (width, height) = TextureFootprint.TexelsFor(stretches, Cell);
					if (width <= top.Width && height <= top.Height) return texture;
					// What this pass read stays alive with its samplers, so it is never read twice, whatever the cache has let go.
					if (_sharp.TryGetValue(source, out var held) && held.For(width, height) is { } known) return known;
					SharpTexture read;
					try { read = await _owner._textures.GetSharpAsync(source, width, height, cancellationToken).ConfigureAwait(false); }
					catch (TextureDecodeException error) {
						AssetMisses.Note(AssetMissKind.Texture, source.Id);
						LOG.Warn($"Texture {source.Id} on face {face} of prim {prim.Id} is drawn from {top.Width} x {top.Height} texels: it cannot be decoded again.", error);
						return texture;
					}
					if (read == null) {
						AssetMisses.Note(AssetMissKind.Texture, source.Id); // so a 3D bake is made again once it is back
						LOG.Warn($"Texture {source.Id} on face {face} of prim {prim.Id} is drawn from {top.Width} x {top.Height} texels: it is no longer there to read in full.");
						return texture;
					}
					_sharp[source] = read;
					TextureBytes += read.Bytes;
					return read.For(width, height);
				}
				var finer = picture && sampler.Source is { } own ? await Finer(sampler.Texture, own, at => at).ConfigureAwait(false) : sampler.Texture;
				if (data != null) {
					var textures = new Texture[3];
					for (int i = 0; i < 3; ++i) {
						var kind = (PbrDataKind)i;
						if (!data.Has(kind)) continue;
						textures[i] = await Finer(data.TextureOf(kind), new TextureSource(data.TextureIds[i], TextureChain.Opaque), at => {
							var native = sampler.NativeOf(at);
							return data.Transform(kind, native.U, native.V);
						}).ConfigureAwait(false);
					}
					data = data.Sharpened(textures);
				}
				return sampler.Sharpened(finer, data);
			}
		}
	}
}
