// Prim.cs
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
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse;
using MySqlConnector;

namespace DataReader {
    public class Prim {
        /// <summary>
        /// Flags of prims that move on their own and so never belong on a map: Physics (1 &lt;&lt; 0), TemporaryOnRez (1 &lt;&lt; 29) and Temporary (1 &lt;&lt; 30),
        /// the mask the author recorded for the rules (<c>PrimFlags.Physics | Temporary | TemporaryOnRez</c>) and the one Halcyon applies when it
        /// decides whether a change can taint a map tile. Tested on the prim and on its root, because Halcyon sets these on the root part only.
        /// Until ADR 0038 the query tested 0x40000 | 0x20000 (ObjectGroupOwned, ObjectTransfer) instead, per-viewer permission flags that are not
        /// persisted, apparently the same two values with three zeros dropped.
        /// </summary>
        internal const int MovingPrimFlags = 0x60000001;

        /// <summary>The viewer's PCode for a tree (<c>LL_PCODE_LEGACY_TREE</c>).</summary>
        public const int TreePCode = 255;
        /// <summary>
        /// The viewer's PCode for a new tree (<c>LL_PCODE_TREE_NEW</c>, 0x60 | 15). No viewer draws it (ADR 0081): <c>LLViewerObject::createObject</c>
        /// creates no object for it (its <c>LLVOTree</c> line is commented out and the result is null), so the geometry query does not select it and
        /// the shared prim loop skips one that arrives some other way: it draws nothing and casts nothing, in 2D and in 3D.
        /// </summary>
        public const int NewTreePCode = 111;
        /// <summary>The viewer's PCode for grass (<c>LL_PCODE_LEGACY_GRASS</c>).</summary>
        public const int GrassPCode = 95;

        /// <summary>
        /// The geometry query (ADR 0039). Linden plants (PCode 255 and 95) are selected; PCode 111 (NewTree), which no viewer draws, is never
        /// selected, whatever its scale and texture entry (ADR 0081); the viewer ignores their texture entry
        /// and draws them at a size that depends on the species and not on the prim scale, so the nonempty-texture and size tests, which
        /// every other PCode still has to pass, do not apply to them: the renderer tests a plant's rendered size instead.
        /// Size rule for everything else (ADR 0044): a prim is kept when its largest axis exceeds 1 m, so a large flat plate or a tall thin pole
        /// is drawn and only a prim no larger than 1 m on every axis is dropped; until ADR 0044 every axis had to exceed 1 m. A NULL scale
        /// column makes GREATEST NULL, which excludes the row as the earlier comparison did.
        /// Moving prims, GroupPositionZ and the region bounds apply to plants as to everything else. A NULL PCode stays excluded, as it was by NOT IN.
        /// A rigged mesh of an animated linkset is drawn as large as its skeleton makes it, whatever its prim's scale (ADR 0092), so a mesh prim that the size rule drops is
        /// still selected when its linkset's root carries the animated mark: the byte pattern 70 00 04 00 00 00 (extra parameter 0x0070, length 4) in the root's own row, and
        /// 30 00 11 00 00 00 (0x0030, length 17) in the prim's. Such a prim (<see cref="OnlyWhenPosed"/>) is drawn only if the renderer poses it. A pattern can match by
        /// chance but never miss; the true parse is in C#. The root's blob comes with each row of such a linkset, and is NULL for every other.
        /// </summary>
        internal const string Query = @"SELECT pr.UUID, pr.SceneGroupID, pr.LinkNumber, pr.Name, pr.ObjectFlags, ps.State,
            pr.PositionX,pr.PositionY,pr.PositionZ,pr.GroupPositionX,pr.GroupPositionY,pr.GroupPositionZ,
            pr.RotationX,pr.RotationY,pr.RotationZ,pr.RotationW,ps.ScaleX,ps.ScaleY,ps.ScaleZ,ps.Texture,
            root.RotationX AS RootX,root.RotationY AS RootY,root.RotationZ AS RootZ,root.RotationW AS RootW,
            ps.PCode,ps.PathCurve,ps.PathBegin,ps.PathEnd,ps.PathScaleX,ps.PathScaleY,ps.PathShearX,ps.PathShearY,
            ps.PathSkew,ps.PathRadiusOffset,ps.PathRevolutions,ps.PathTaperX,ps.PathTaperY,ps.PathTwist,ps.PathTwistBegin,
            ps.ProfileCurve,ps.ProfileBegin,ps.ProfileEnd,ps.ProfileHollow,ps.ExtraParams,ps.Materials,
            CASE WHEN LOCATE(0x700004000000, rootshape.ExtraParams) > 0 AND OCTET_LENGTH(rootshape.ExtraParams) <= 65536 THEN rootshape.ExtraParams END AS RootExtraParams
            FROM prims pr INNER JOIN primshapes ps USING(UUID)
            LEFT JOIN prims root ON root.UUID=pr.SceneGroupID AND root.RegionUUID=pr.RegionUUID
            LEFT JOIN primshapes rootshape ON rootshape.UUID=root.UUID
            WHERE pr.GroupPositionZ < 766
            AND (pr.ObjectFlags & 1610612737) = 0 AND (COALESCE(root.ObjectFlags,0) & 1610612737) = 0
            AND ps.PCode IS NOT NULL AND ps.PCode <> 111
            AND (ps.PCode IN (255,95) OR (LENGTH(ps.Texture) > 0 AND GREATEST(ps.ScaleX,ps.ScaleY,ps.ScaleZ) > 1.0)
                OR (LENGTH(ps.Texture) > 0 AND GREATEST(ps.ScaleX,ps.ScaleY,ps.ScaleZ) <= 1.0 AND ps.PCode = 9
                    AND LOCATE(0x700004000000, rootshape.ExtraParams) > 0 AND LOCATE(0x300011000000, ps.ExtraParams) > 0))
            AND pr.RegionUUID=@region_id
            ORDER BY pr.GroupPositionZ,pr.PositionZ,pr.UUID";

        internal static async Task<IReadOnlyList<Prim>> LoadPrimsAsync(string route, Guid regionId, CancellationToken cancellationToken, int timeout) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            try {
                await using var connection = await DBHelpers.OpenAsync(route, deadline.Token).ConfigureAwait(false);
                await using var command = DBHelpers.Command(connection, Query, timeout);
                command.Parameters.AddWithValue("region_id", regionId.ToString("D"));
                await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                var prims = new List<Prim>();
                while (await reader.ReadAsync(deadline.Token).ConfigureAwait(false)) prims.Add(FromRecord(reader, regionId));
                deadline.Token.ThrowIfCancellationRequested();
                return prims;
            }
            catch (MySqlException error) { throw DBHelpers.Failure(error); }
        }

        /// <summary>
        /// Most light-bearing rows read from one region database (E2; ADR 0034, amendment 2026-11-28). The renderer keeps only
        /// its 128 brightest lights, so this is a guard against a pathological region, not a budget: a region with more candidate rows
        /// (prims whose ExtraParams hold a 16-byte light header) keeps the first <see cref="MaxLightRows"/> in UUID order and the read
        /// reports <see cref="PrimLightSet.Truncated"/>.
        /// </summary>
        public const int MaxLightRows = 4096;
        /// <summary>Smallest ExtraParams blob that can hold a light: the count byte, one 6-byte parameter header and the 16-byte light.</summary>
        internal const int MinLightExtraParamsBytes = 1 + 6 + 16;
        /// <summary>
        /// Largest ExtraParams blob the light query transfers. Real blobs are tens of bytes (a light is 23; flexible, sculpt, reflection probe and
        /// render-material parameters add less than 300 more); a blob over this is not read, so the result set is bounded by
        /// <see cref="MaxLightRows"/> times this many bytes.
        /// </summary>
        internal const int MaxLightExtraParamsBytes = 1024;

        // Lamps for the map only need where they are and what their light parameter says, not whether the prim can be seen, so the geometry
        // filters (scale, texture, phantom/ObjectFlags, nonempty texture) do not apply. What does apply, from Halcyon and Firestorm sources:
        //  - ps.PCode = 9 (PCode.Prim): only a prim carries a light parameter; trees and grass are vegetation.
        //  - COALESCE(ps.State,0) = 0: a prim with a non-zero State is an attachment (SceneObjectPart.IsAttachment); Halcyon never persists
        //    them, deletes any stale row at region load (MySQLRegionData.LoadObjects) and the viewer draws their lights only on request.
        //  - the same region and GroupPositionZ < 766 bounds as the geometry query.
        //  - ExtraParams IS NOT NULL, long enough for one light and no longer than MaxLightExtraParamsBytes, containing the byte pattern
        //    20 00 10 00 00 00 (parameter kind 0x0020, length 16, little endian), which every valid light parameter has. The pattern can
        //    match by chance, so the true parse stays in C#; it can never miss a valid light. The 6-byte pattern is a binary literal and
        //    LOCATE on a longblob compares bytes.
        // ObjectFlags 0x40000 (ObjectGroupOwned) and 0x20000 (ObjectTransfer) and phantom (0x400) say who owns or may take a prim and whether
        // it collides, not whether it shines, so they are not filtered. A world position needs the root rotation for a child, joined from the
        // root's own row exactly like the geometry query. A projector (a light whose ExtraParams also hold a light-image parameter with a
        // texture, ADR 0047) also needs the prim's own rotation and scale: its frustum points along the prim's -Z turned by the render rotation
        // (the root's composed with the child's) and takes its shape from the scale. They are read for every row; a point light ignores them.
        // A projector's blob also holds the light parameter, so the byte pattern still finds it, and a 0x40 parameter alone is no light.
        internal const string LightQuery = @"SELECT pr.UUID, pr.SceneGroupID, pr.LinkNumber,
            pr.PositionX,pr.PositionY,pr.PositionZ,pr.GroupPositionX,pr.GroupPositionY,pr.GroupPositionZ,
            pr.RotationX,pr.RotationY,pr.RotationZ,pr.RotationW,ps.ScaleX,ps.ScaleY,ps.ScaleZ,
            root.RotationX AS RootX,root.RotationY AS RootY,root.RotationZ AS RootZ,root.RotationW AS RootW,
            ps.ExtraParams
            FROM prims pr INNER JOIN primshapes ps USING(UUID)
            LEFT JOIN prims root ON root.UUID=pr.SceneGroupID AND root.RegionUUID=pr.RegionUUID
            WHERE pr.RegionUUID=@region_id AND pr.GroupPositionZ < 766 AND ps.PCode = 9 AND COALESCE(ps.State,0) = 0
            AND (COALESCE(pr.ObjectFlags,0) & 1610612737) = 0 AND (COALESCE(root.ObjectFlags,0) & 1610612737) = 0
            AND ps.ExtraParams IS NOT NULL AND OCTET_LENGTH(ps.ExtraParams) BETWEEN @min_bytes AND @max_bytes
            AND LOCATE(0x200010000000, ps.ExtraParams) > 0
            ORDER BY pr.UUID
            LIMIT @row_limit";

        /// <summary>
        /// Reads the light-bearing prims of one region, read-only, with the same connection, deadline, cancellation and error handling as
        /// <see cref="LoadPrimsAsync"/>. At most <see cref="MaxLightRows"/> rows are returned; one more is requested to learn whether the
        /// cap was hit.
        /// </summary>
        internal static async Task<PrimLightSet> LoadLightsAsync(string route, Guid regionId, CancellationToken cancellationToken, int timeout) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            try {
                await using var connection = await DBHelpers.OpenAsync(route, deadline.Token).ConfigureAwait(false);
                await using var command = DBHelpers.Command(connection, LightQuery, timeout);
                command.Parameters.AddWithValue("region_id", regionId.ToString("D"));
                command.Parameters.AddWithValue("min_bytes", MinLightExtraParamsBytes);
                command.Parameters.AddWithValue("max_bytes", MaxLightExtraParamsBytes);
                command.Parameters.AddWithValue("row_limit", MaxLightRows + 1);
                await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                var lights = new List<PrimLight>();
                while (await reader.ReadAsync(deadline.Token).ConfigureAwait(false)) { if (PrimLight.FromRecord(reader) is PrimLight light) lights.Add(light); }
                deadline.Token.ThrowIfCancellationRequested();
                bool truncated = lights.Count > MaxLightRows;
                if (truncated) lights.RemoveRange(MaxLightRows, lights.Count - MaxLightRows);
                return new PrimLightSet(lights, truncated ? 1 : 0);
            }
            catch (MySqlException error) { throw DBHelpers.Failure(error); }
        }

        internal static Prim FromRecord(IDataRecord reader, Guid regionId) {
            var linkset = DBHelpers.Id(reader, "SceneGroupID");
            if (linkset == Guid.Empty) throw new DatabaseException("Missing prim group UUID.");
            // The PCode is read on its own: a Linden plant's shape columns are not meaningful and a shape that does not parse (Shape is null)
            // must not hide that the row is a plant, and a plant's texture entry, which the viewer ignores, may legitimately be empty.
            int? pcode = DBHelpers.Optional<int>(reader, "PCode");
            bool plant = IsPlantPCode(pcode);
            var prim = new Prim {
                Id = DBHelpers.Id(reader, "UUID"), LinksetId = linkset, RegionId = regionId, PCode = pcode,
                Name = DBHelpers.Text(reader, "Name"), ObjectFlags = DBHelpers.Required<int>(reader, "ObjectFlags"),
                State = DBHelpers.Optional<int>(reader, "State"),
                GroupPosition = new Vector3(DBHelpers.Single(reader,"GroupPositionX"),DBHelpers.Single(reader,"GroupPositionY"),DBHelpers.Single(reader,"GroupPositionZ")),
                Position = new Vector3(DBHelpers.Single(reader,"PositionX"),DBHelpers.Single(reader,"PositionY"),DBHelpers.Single(reader,"PositionZ")),
                Rotation = new Quaternion(DBHelpers.Single(reader,"RotationX"),DBHelpers.Single(reader,"RotationY"),DBHelpers.Single(reader,"RotationZ"),DBHelpers.Single(reader,"RotationW")),
                Scale = new Vector3(DBHelpers.Single(reader,"ScaleX"),DBHelpers.Single(reader,"ScaleY"),DBHelpers.Single(reader,"ScaleZ")),
                Texture = reader["Texture"] is byte[] bytes && bytes.Length > 0 ? bytes
                    : plant && (reader["Texture"] is DBNull || reader["Texture"] is byte[]) ? Array.Empty<byte>() : throw new InvalidDataException("Missing prim texture entry."),
                Shape = PrimShape.FromRecord(reader),
                ExtraParams = ReadBlob(reader, "ExtraParams"), Materials = ReadBlob(reader, "Materials"), RootExtraParams = ReadBlob(reader, "RootExtraParams")
            };
            // The query's own size rule (ADR 0044): a smaller row is here only because a skeleton may draw it larger (ADR 0092).
            prim.OnlyWhenPosed = !plant && Math.Max(prim.Scale.X, Math.Max(prim.Scale.Y, prim.Scale.Z)) <= 1f;
            if (DBHelpers.Required<int>(reader, "LinkNumber") > 1) {
                // Root transforms are fetched independently of render filters (e.g. a tiny root).
                prim.RootRotation = new Quaternion(DBHelpers.Single(reader,"RootX"),DBHelpers.Single(reader,"RootY"),
                    DBHelpers.Single(reader,"RootZ"),DBHelpers.Single(reader,"RootW"));
            }
            return prim;
        }

        /// <summary>
        /// A prim row that did not come from the database: one part of a live sprite snapshot (ADR 0056), in its linkset's root frame.
        /// The fields mean what the database columns mean: a root (no <paramref name="rootRotation"/>) sits at <paramref name="groupPosition"/>,
        /// a child at the group position plus <paramref name="position"/> rotated by the root's rotation.
        /// </summary>
        /// <param name="rootExtraParams">The extra parameters of the linkset's root, which may mark it an animated object (ADR 0092).</param>
        public static Prim FromSnapshot(Guid id, Vector3 groupPosition, Vector3 position, Quaternion rotation, Quaternion? rootRotation,
                Vector3 scale, PrimShape shape, byte[] texture, byte[] extraParams, byte[] materials, byte[] rootExtraParams = null) => new Prim {
            Id = id, PCode = shape?.PCode, ObjectFlags = 0, GroupPosition = groupPosition, Position = position, Rotation = rotation,
            RootRotation = rootRotation, Scale = scale, Shape = shape, Texture = texture, ExtraParams = extraParams, Materials = materials,
            RootExtraParams = rootExtraParams,
        };

        private static byte[] ReadBlob(IDataRecord reader, string name) => reader[name] switch {
            DBNull => null, byte[] bytes => bytes, _ => throw new InvalidDataException($"Invalid prim {name} blob.")
        };
		#region Public Properties and Accessors

		public Guid Id { get; private set; }

		/// <summary><c>prims.SceneGroupID</c>: the linkset's root prim, which is the prim itself for a root or an unlinked prim.</summary>
		public Guid LinksetId { get; private set; }

		public string Name { get; private set; }


		public Guid? RegionId { get; private set; }

		public int? ObjectFlags { get; private set; }

		/// <summary><c>primshapes.State</c>: for a Linden plant the species byte (Halcyon sends it as the object update's data byte).</summary>
		public int? State { get; private set; }

		/// <summary><c>primshapes.PCode</c> as stored, read independently of <see cref="Shape"/> (which is null when any packed shape value is invalid).</summary>
		public int? PCode { get; private set; }

		/// <summary>True for a Linden tree (PCode 255) or grass (95): drawn from the species, not from the shape or the texture entry. PCode 111 is
		/// not a plant: no viewer draws it (ADR 0081).</summary>
		public bool IsPlant => IsPlantPCode(PCode);

		/// <summary>True for a Linden tree: PCode 255 (Tree). Not 111 (NewTree), which no viewer draws (ADR 0081).</summary>
		public bool IsTree => PCode is TreePCode;

		/// <summary>True for a row no viewer creates an object for (PCode 111, ADR 0081): it is drawn by nothing and casts nothing.</summary>
		public bool IsNeverDrawn => PCode == NewTreePCode;

		/// <summary>True for Linden grass: PCode 95.</summary>
		public bool IsGrass => PCode == GrassPCode;

		internal static bool IsPlantPCode(int? pcode) => pcode is TreePCode or GrassPCode;

		public Vector3? Position { get; private set; }

		public Vector3? GroupPosition { get; private set; }

		/// <summary>
		/// The group position as its own region stores it, whichever region reads it. <see cref="GroupPosition"/> is this moved by <see cref="FrameOffset"/> and rounded to single
		/// precision there, so two regions that read one prim differ in it by up to a few hundred-thousandths of a metre; what both must decide alike starts from this (ADR 0097).
		/// </summary>
		public Vector3? StoredGroupPosition => _stored ?? GroupPosition;
		private Vector3? _stored;

		/// <summary>How far the prim was shifted into the frame of the region that reads it, metres: whole regions, zero for the region's own.</summary>
		public Vector2 FrameOffset { get; private set; }

		public Quaternion? Rotation { get; private set; }

		public Vector3 Scale { get; private set; }

		public Quaternion? RootRotation { get; private set; } = null;

		public byte[] Texture { get; private set; }

        public PrimShape Shape { get; private set; }

        public byte[] ExtraParams { get; private set; }

        public byte[] Materials { get; private set; }

		/// <summary>The extra parameters of the linkset's root when they may hold the animated mark (ADR 0092); null otherwise.</summary>
		public byte[] RootExtraParams { get; private set; }

		/// <summary>True for a prim of a linkset whose root is marked an animated object: its rigged meshes are drawn on a skeleton (ADR 0092).</summary>
		public bool InAnimatedLinkset => RootExtraParams != null && LinksetAnimation.IsMarked(RootExtraParams);

		/// <summary>True for a mesh the size rule (ADR 0044) drops, read because a skeleton may draw it larger: without a pose it is not drawn.</summary>
		public bool OnlyWhenPosed { get; private set; }

		/// <summary>What the linkset's inventories say about its animation; null when nobody asked.</summary>
		public LinksetAnimation Animation { get; internal set; }

		/// <summary>How the renderer draws this prim on its linkset's skeleton, set once after the read (ADR 0092); null for a prim drawn in its stored place.</summary>
		public IPrimPose Pose { get; set; }

		#endregion

		/// <summary>This row as an object of its own, for a reader that shifts or poses it.</summary>
		internal Prim Copy() => (Prim)MemberwiseClone();
		/// <summary>About how many bytes the row holds.</summary>
		internal long Weight => 512 + 2L * (Name?.Length ?? 0) + (Texture?.Length ?? 0) + (ExtraParams?.Length ?? 0) + (Materials?.Length ?? 0) + (RootExtraParams?.Length ?? 0);

		public Vector3? ComputeWorldPosition() {
			if (RootRotation == null) {
				// Is a root or childless prim.
				return GroupPosition;
			}
			if (RootRotation == null || Position == null || GroupPosition == null) {
				return null;
			}
			// Is a child prim.

			var translationOffsetPosition = Position * RootRotation;

			return GroupPosition + translationOffsetPosition;
		}

		public Quaternion? ComputeWorldRotation() {
			if (RootRotation == null) {
				// Is a root or childless prim.
				return Rotation;
			}
			if (RootRotation == null || Rotation == null) {
				return null;
			}
			// Is a child prim.

			return RootRotation * Rotation;
		}

		/// <summary>
		/// Allows the prim position to be shifted by the given amount.  Good for when the prim is actually owned by an adjacent region.
		/// </summary>
		/// <param name="offset">Offset.</param>
		internal void Offset(Vector2 offset) {
			if (GroupPosition != null) {
				_stored ??= GroupPosition;
				FrameOffset += offset;
				var position = (Vector3)GroupPosition;
				GroupPosition = new Vector3(position.X + offset.X, position.Y + offset.Y, position.Z);
			}
		}

		#region Constructors

		private Prim() {
		}

		#endregion
	}

    /// <summary>
    /// What a light needs of a prim (E2, ADR 0034): where it is and its ExtraParams, nothing about its geometry. The position
    /// semantics are those of <see cref="Prim.ComputeWorldPosition"/>: a root or childless prim sits at its group position, a child at the
    /// group position plus its offset rotated by the root's rotation. A projector also needs the prim's own <see cref="Rotation"/> and
    /// <see cref="Scale"/> (ADR 0047).
    /// </summary>
    public sealed class PrimLight {
        public Guid Id { get; private init; }
        /// <summary><c>prims.SceneGroupID</c>: the linkset's root prim; empty for a light that did not come from the database.</summary>
        public Guid LinksetId { get; internal init; }
        public Vector3 GroupPosition { get; private set; }
        /// <summary>The offset within the linkset (child prims only are rotated by it).</summary>
        public Vector3 Position { get; private init; }
        /// <summary>Null for a root or childless prim.</summary>
        public Quaternion? RootRotation { get; private init; }
        public byte[] ExtraParams { get; private init; }
        /// <summary>The prim's own rotation (a child's is relative to its root), or null when a column is NULL or out of range.</summary>
        public Quaternion? Rotation { get; private init; }
        /// <summary>The prim's scale, or null when a column is NULL or out of range.</summary>
        public Vector3? Scale { get; private init; }

        /// <summary>This row as an object of its own, for a reader that shifts it.</summary>
        internal PrimLight Copy() => (PrimLight)MemberwiseClone();
        internal long Weight => 256 + (ExtraParams?.Length ?? 0);

        /// <summary>A light placed by position only, without rotation or scale: enough for a point light, never a projector.</summary>
        internal PrimLight(Guid id, Vector3 groupPosition, Vector3 position, Quaternion? rootRotation, byte[] extraParams)
            : this(id, groupPosition, position, rootRotation, extraParams, null, null) { }

        internal PrimLight(Guid id, Vector3 groupPosition, Vector3 position, Quaternion? rootRotation, byte[] extraParams, Quaternion? rotation, Vector3? scale) {
            Id = id; GroupPosition = groupPosition; Position = position; RootRotation = rootRotation; ExtraParams = extraParams;
            Rotation = rotation; Scale = scale;
        }

        internal static PrimLight FromRecord(IDataRecord reader) {
            var linkset = DBHelpers.Id(reader, "SceneGroupID");
            if (linkset == Guid.Empty) throw new DatabaseException("Missing prim group UUID.");
            Quaternion? root = null;
            if (DBHelpers.Required<int>(reader, "LinkNumber") > 1) {
                // A child's root row is joined independently of any filter. A light is cosmetic, so a child whose root row is missing (an orphan left by a crash)
                // is skipped rather than failing the tile; a root row that is present but malformed still aborts the read.
                if (reader.IsDBNull(reader.GetOrdinal("RootX"))) return null;
                root = new Quaternion(DBHelpers.Single(reader, "RootX"), DBHelpers.Single(reader, "RootY"), DBHelpers.Single(reader, "RootZ"), DBHelpers.Single(reader, "RootW"));
            }
            // Rotation and scale matter only to a projector, so a NULL or out-of-range value makes them unknown (that projector gives no light)
            // instead of failing the read, which would block every tile over a point light that never needed them.
            Quaternion? rotation = OptionalSingle(reader, "RotationX") is float rx && OptionalSingle(reader, "RotationY") is float ry
                && OptionalSingle(reader, "RotationZ") is float rz && OptionalSingle(reader, "RotationW") is float rw ? new Quaternion(rx, ry, rz, rw) : null;
            Vector3? scale = OptionalSingle(reader, "ScaleX") is float sx && OptionalSingle(reader, "ScaleY") is float sy
                && OptionalSingle(reader, "ScaleZ") is float sz ? new Vector3(sx, sy, sz) : null;
            return new PrimLight(DBHelpers.Id(reader, "UUID"),
                new Vector3(DBHelpers.Single(reader, "GroupPositionX"), DBHelpers.Single(reader, "GroupPositionY"), DBHelpers.Single(reader, "GroupPositionZ")),
                new Vector3(DBHelpers.Single(reader, "PositionX"), DBHelpers.Single(reader, "PositionY"), DBHelpers.Single(reader, "PositionZ")),
                root, reader["ExtraParams"] is byte[] bytes ? bytes : throw new InvalidDataException("Invalid prim ExtraParams blob."), rotation, scale) { LinksetId = linkset };
        }

        private static float? OptionalSingle(IDataRecord reader, string name) {
            if (DBHelpers.Optional<double>(reader, name) is not double value) return null;
            float single = (float)value;
            return float.IsFinite(single) ? single : null;
        }

        /// <summary>Same arithmetic as <see cref="Prim.ComputeWorldPosition"/> (the renderer additionally normalizes the root rotation).</summary>
        public Vector3 ComputeWorldPosition() => RootRotation is Quaternion root ? GroupPosition + Position * root : GroupPosition;

        /// <summary>Shifts the light by the given amount: for a light owned by an adjacent region.</summary>
        internal void Offset(Vector2 offset) => GroupPosition = new Vector3(GroupPosition.X + offset.X, GroupPosition.Y + offset.Y, GroupPosition.Z);
    }

    /// <summary>The lights read for one region (its own and its adjacent regions') and how many of the reads hit <see cref="Prim.MaxLightRows"/>.</summary>
    public sealed class PrimLightSet {
        public static readonly PrimLightSet Empty = new(Array.Empty<PrimLight>(), 0);
        public IReadOnlyList<PrimLight> Lights { get; }
        /// <summary>Number of region databases read whose light rows exceeded the cap (the excess, in UUID order, was not read).</summary>
        public int Truncated { get; }
        public PrimLightSet(IReadOnlyList<PrimLight> lights, int truncated) { Lights = lights; Truncated = truncated; }
    }
}
