using System;
using System.Collections.Generic;
using DataReader;
using LibreMetaverse;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// A region's terrain and its adjacent regions' terrains in the region's frame (ADR 0063), for what two neighbours
	/// must decide alike along their shared edge: the ground under the bake's margins, the terrain that casts shadows, the altitude rule of each
	/// prim and the region that owns each prim. Metres east and north; block (bx, by), each 0 to 2, is the square at (bx - 1, by - 1) regions from
	/// this one, so block (1, 1) is the region's own. A block has ground only when its region's terrain is known.
	/// </summary>
	internal sealed class Neighbourhood {
		/// <summary>A block's ground: its height at a point of this frame (clamped to the block's own square), its water and its lowest height.</summary>
		internal readonly record struct Ground(Func<double, double, double> Height, double Water, double MinHeight);

		private readonly Ground?[] _ground = new Ground?[9];
		private readonly Dictionary<Guid, byte> _blockOfRegion = new();

		/// <param name="ownHeight">The region's own terrain height at a point of its square (metres east and north in [0, 255]).</param>
		internal Neighbourhood(Guid? regionId, Func<double, double, double> ownHeight, double water, double minHeight) {
			_ground[Code(1, 1)] = new Ground((x, y) => ownHeight(Math.Clamp(x, 0, 255), Math.Clamp(y, 0, 255)), water, minHeight);
			if (regionId is Guid id) _blockOfRegion[id] = Code(1, 1);
		}

		/// <summary>A region's own terrain and its adjacent regions' terrains (<see cref="Region.GetAdjacentTerrainsAsync"/>).</summary>
		internal static Neighbourhood Of(Guid regionId, Terrain own, IEnumerable<AdjacentTerrain> adjacent) {
			var hood = new Neighbourhood(regionId, own.GetBlendedHeight, own.WaterHeight, own.TerrainHeightMin);
			foreach (var a in adjacent ?? Array.Empty<AdjacentTerrain>()) hood.Add(a.Dx, a.Dy, a.RegionId, a.Terrain.GetBlendedHeight, a.Terrain.WaterHeight, a.Terrain.TerrainHeightMin);
			return hood;
		}

		/// <summary>Adds the region at offset (<paramref name="dx"/>, <paramref name="dy"/>) regions, each -1 to 1, with its terrain height at a
		/// point of its own square.</summary>
		internal Neighbourhood Add(int dx, int dy, Guid? regionId, Func<double, double, double> height, double water, double minHeight) {
			if (dx is < -1 or > 1 || dy is < -1 or > 1 || dx == 0 && dy == 0) throw new ArgumentOutOfRangeException(nameof(dx));
			double east = dx * 256d, north = dy * 256d;
			_ground[Code(dx + 1, dy + 1)] = new Ground((x, y) => height(Math.Clamp(x - east, 0, 255), Math.Clamp(y - north, 0, 255)), water, minHeight);
			if (regionId is Guid id) _blockOfRegion[id] = Code(dx + 1, dy + 1);
			return this;
		}

		/// <summary>A block's code, <c>3 bx + by</c>: codes order blocks as their regions' grid positions order (east first, then north), in
		/// every region's frame alike.</summary>
		internal static byte Code(int bx, int by) => (byte)(3 * bx + by);

		/// <summary>The block (0 to 2) holding a coordinate of this frame, clamped to the 3 x 3 blocks.</summary>
		internal static int BlockOf(double coordinate) => coordinate < 0 ? 0 : coordinate < 256 ? 1 : 2;

		/// <summary>The ground of block (<paramref name="bx"/>, <paramref name="by"/>), null when its terrain is not known.</summary>
		internal Ground? GroundOf(int bx, int by) => _ground[Code(bx, by)];

		/// <summary>The terrain height at a point of this frame, when it lies over a block whose terrain is known (within the 3 x 3 blocks).</summary>
		internal bool TryHeight(double x, double y, out double height) {
			height = 0;
			if (!(x >= -256 && x < 512 && y >= -256 && y < 512)) return false;
			if (_ground[Code(BlockOf(x), BlockOf(y))] is not { } ground) return false;
			height = ground.Height(x, y);
			if (!double.IsFinite(height)) height = 0;
			return true;
		}

		/// <summary>
		/// The 2D altitude rule (issue #23) decided alike in every frame: a prim whose centre lies over a block whose terrain is known, at or above
		/// that region's own line (<see cref="StructureBake.MaxPrimHeight"/>), is omitted, as its own region omits it. Over the void it is kept.
		/// </summary>
		internal bool AboveAltitude(Vector3 position) =>
			position.X >= -256f && position.X < 512f && position.Y >= -256f && position.Y < 512f
			&& _ground[Code(BlockOf(position.X), BlockOf(position.Y))] is { } ground && position.Z >= ground.MinHeight + 256.0;

		/// <summary>The block code of the region that owns a prim: its region's, when that region is known here, else the block holding its centre.</summary>
		internal byte OwnerOf(Guid? regionId, Vector3 position) =>
			regionId is Guid id && _blockOfRegion.TryGetValue(id, out byte code) ? code : CodeAt(position);

		/// <summary>The block code holding a point (clamped to the 3 x 3 blocks).</summary>
		internal static byte CodeAt(Vector3 position) => Code(BlockOf(position.X), BlockOf(position.Y));

		/// <summary>The adjacent regions' terrains for the reuse key: for each block but the region's own, whether it is known, then its water,
		/// lowest height and its height at every whole metre of its square.</summary>
		internal void WriteKey(StructureInputKey.Writer w) {
			for (int code = 0; code < 9; ++code) {
				if (code == Code(1, 1)) continue;
				if (_ground[code] is not { } ground) { w.Int(0); continue; }
				w.Int(1);
				w.Double(ground.Water); w.Double(ground.MinHeight);
				double east = (code / 3 - 1) * 256d, north = (code % 3 - 1) * 256d;
				for (int y = 0; y < 256; ++y)
					for (int x = 0; x < 256; ++x) w.Double(ground.Height(east + x, north + y));
			}
		}
	}
}
