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
        internal const string Query = @"SELECT pr.UUID, pr.SceneGroupID, pr.LinkNumber, pr.Name, pr.ObjectFlags, ps.State,
            pr.PositionX,pr.PositionY,pr.PositionZ,pr.GroupPositionX,pr.GroupPositionY,pr.GroupPositionZ,
            pr.RotationX,pr.RotationY,pr.RotationZ,pr.RotationW,ps.ScaleX,ps.ScaleY,ps.ScaleZ,ps.Texture,
            root.RotationX AS RootX,root.RotationY AS RootY,root.RotationZ AS RootZ,root.RotationW AS RootW,
            ps.PCode,ps.PathCurve,ps.PathBegin,ps.PathEnd,ps.PathScaleX,ps.PathScaleY,ps.PathShearX,ps.PathShearY,
            ps.PathSkew,ps.PathRadiusOffset,ps.PathRevolutions,ps.PathTaperX,ps.PathTaperY,ps.PathTwist,ps.PathTwistBegin,
            ps.ProfileCurve,ps.ProfileBegin,ps.ProfileEnd,ps.ProfileHollow,ps.ExtraParams,ps.Materials
            FROM prims pr INNER JOIN primshapes ps USING(UUID)
            LEFT JOIN prims root ON root.UUID=pr.SceneGroupID AND root.RegionUUID=pr.RegionUUID
            WHERE pr.GroupPositionZ < 766 AND LENGTH(ps.Texture) > 0
            AND (pr.ObjectFlags & (0x40000 | 0x20000)) = 0
            AND ps.ScaleX > 1.0 AND ps.ScaleY > 1.0 AND ps.ScaleZ > 1.0
            AND ps.PCode NOT IN (255,111,95) AND pr.RegionUUID=@region_id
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

        internal static Prim FromRecord(IDataRecord reader, Guid regionId) {
            if (DBHelpers.Id(reader,"SceneGroupID") == Guid.Empty) throw new DatabaseException("Missing prim group UUID.");
            var prim = new Prim {
                Id = DBHelpers.Id(reader, "UUID"), RegionId = regionId,
                Name = DBHelpers.Text(reader, "Name"), ObjectFlags = DBHelpers.Required<int>(reader, "ObjectFlags"),
                State = DBHelpers.Optional<int>(reader, "State"),
                GroupPosition = new Vector3(DBHelpers.Single(reader,"GroupPositionX"),DBHelpers.Single(reader,"GroupPositionY"),DBHelpers.Single(reader,"GroupPositionZ")),
                Position = new Vector3(DBHelpers.Single(reader,"PositionX"),DBHelpers.Single(reader,"PositionY"),DBHelpers.Single(reader,"PositionZ")),
                Rotation = new Quaternion(DBHelpers.Single(reader,"RotationX"),DBHelpers.Single(reader,"RotationY"),DBHelpers.Single(reader,"RotationZ"),DBHelpers.Single(reader,"RotationW")),
                Scale = new Vector3(DBHelpers.Single(reader,"ScaleX"),DBHelpers.Single(reader,"ScaleY"),DBHelpers.Single(reader,"ScaleZ")),
                Texture = reader["Texture"] is byte[] bytes && bytes.Length > 0 ? bytes : throw new InvalidDataException("Missing prim texture entry."),
                Shape = PrimShape.FromRecord(reader),
                ExtraParams = ReadBlob(reader, "ExtraParams"), Materials = ReadBlob(reader, "Materials")
            };
            if (DBHelpers.Required<int>(reader, "LinkNumber") > 1) {
                // Root transforms are fetched independently of render filters (e.g. a tiny root).
                prim.RootRotation = new Quaternion(DBHelpers.Single(reader,"RootX"),DBHelpers.Single(reader,"RootY"),
                    DBHelpers.Single(reader,"RootZ"),DBHelpers.Single(reader,"RootW"));
            }
            return prim;
        }

        private static byte[] ReadBlob(IDataRecord reader, string name) => reader[name] switch {
            DBNull => null, byte[] bytes => bytes, _ => throw new InvalidDataException($"Invalid prim {name} blob.")
        };
		#region Public Properties and Accessors

		public Guid Id { get; private set; }

		public string Name { get; private set; }


		public Guid? RegionId { get; private set; }

		public int? ObjectFlags { get; private set; }

		public int? State { get; private set; }

		public Vector3? Position { get; private set; }

		public Vector3? GroupPosition { get; private set; }

		public Quaternion? Rotation { get; private set; }

		public Vector3 Scale { get; private set; }

		public Quaternion? RootRotation { get; private set; } = null;

		public byte[] Texture { get; private set; }

        public PrimShape Shape { get; private set; }

        public byte[] ExtraParams { get; private set; }

        public byte[] Materials { get; private set; }

		#endregion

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
				var position = (Vector3)GroupPosition;
				GroupPosition = new Vector3(position.X + offset.X, position.Y + offset.Y, position.Z);
			}
		}

		#region Constructors

		private Prim() {
		}

		#endregion
	}
}
