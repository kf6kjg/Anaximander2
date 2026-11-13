// RegionTerrainData.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2016 Richard Curtice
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
using System.Buffers.Binary;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace DataReader {
    public class Terrain {
		public Guid TerrainTexture1 { get; private set; }
		public Guid TerrainTexture2 { get; private set; }
		public Guid TerrainTexture3 { get; private set; }
		public Guid TerrainTexture4 { get; private set; }

		public double ElevationNWLow { get; private set; }
		public double ElevationNWHigh { get; private set; }
		public double ElevationNELow { get; private set; }
		public double ElevationNEHigh { get; private set; }
		public double ElevationSWLow { get; private set; }
		public double ElevationSWHigh { get; private set; }
		public double ElevationSELow { get; private set; }
		public double ElevationSEHigh { get; private set; }

		public double TerrainHeightMin { get; private set; }
		public double WaterHeight { get; private set; }

		private readonly double[,] _heightmap = new double[256, 256];
		private readonly Guid _regionId;
		private readonly string _rdbConnectionString;

        internal Terrain(string connectionString, Guid regionId) { _rdbConnectionString = connectionString; _regionId = regionId; }
        public bool Update() => UpdateAsync().GetAwaiter().GetResult();
        public async Task<bool> UpdateAsync(CancellationToken cancellationToken = default, int timeoutSeconds = 30) {
            var loaded = await LoadAsync(_rdbConnectionString, _regionId, cancellationToken, timeoutSeconds).ConfigureAwait(false);
            if (loaded == null) return false;
            TerrainTexture1 = loaded.TerrainTexture1;
            TerrainTexture2 = loaded.TerrainTexture2;
            TerrainTexture3 = loaded.TerrainTexture3;
            TerrainTexture4 = loaded.TerrainTexture4;
            ElevationNWLow = loaded.ElevationNWLow;
            ElevationNWHigh = loaded.ElevationNWHigh;
            ElevationNELow = loaded.ElevationNELow;
            ElevationNEHigh = loaded.ElevationNEHigh;
            ElevationSWLow = loaded.ElevationSWLow;
            ElevationSWHigh = loaded.ElevationSWHigh;
            ElevationSELow = loaded.ElevationSELow;
            ElevationSEHigh = loaded.ElevationSEHigh;
            WaterHeight = loaded.WaterHeight;
            TerrainHeightMin = loaded.TerrainHeightMin;
            Array.Copy(loaded._heightmap, _heightmap, _heightmap.Length);
            return true;
        }

        internal static async Task<Terrain> LoadAsync(string route, Guid id, CancellationToken cancellationToken, int timeout) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            try {
                await using var connection = await DBHelpers.OpenAsync(route, deadline.Token).ConfigureAwait(false);
                const string sql = @"SELECT s.terrain_texture_1,s.terrain_texture_2,s.terrain_texture_3,s.terrain_texture_4,
                    s.elevation_1_nw,s.elevation_2_nw,s.elevation_1_ne,s.elevation_2_ne,
                    s.elevation_1_sw,s.elevation_2_sw,s.elevation_1_se,s.elevation_2_se,s.water_height,t.Heightfield
                    FROM regionsettings s INNER JOIN terrain t ON t.RegionUUID=s.regionUUID
                    WHERE s.regionUUID=@region_id ORDER BY t.Revision DESC LIMIT 1";
                await using var command = DBHelpers.Command(connection, sql, timeout);
                command.Parameters.AddWithValue("region_id", id.ToString("D"));
                await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                if (!await reader.ReadAsync(deadline.Token).ConfigureAwait(false)) return null;
                var parsed = FromRecord(reader, id);
                deadline.Token.ThrowIfCancellationRequested();
                return parsed;
            }
            catch (MySqlException error) { throw DBHelpers.Failure(error); }
        }

        internal static Terrain FromRecord(IDataRecord reader, Guid id) {
            var terrain = new Terrain(null, id) {
                TerrainTexture1 = DBHelpers.Id(reader, "terrain_texture_1"), TerrainTexture2 = DBHelpers.Id(reader, "terrain_texture_2"),
                TerrainTexture3 = DBHelpers.Id(reader, "terrain_texture_3"), TerrainTexture4 = DBHelpers.Id(reader, "terrain_texture_4"),
                ElevationNWLow = DBHelpers.Finite(reader, "elevation_1_nw"), ElevationNWHigh = DBHelpers.Finite(reader, "elevation_2_nw"),
                ElevationNELow = DBHelpers.Finite(reader, "elevation_1_ne"), ElevationNEHigh = DBHelpers.Finite(reader, "elevation_2_ne"),
                ElevationSWLow = DBHelpers.Finite(reader, "elevation_1_sw"), ElevationSWHigh = DBHelpers.Finite(reader, "elevation_2_sw"),
                ElevationSELow = DBHelpers.Finite(reader, "elevation_1_se"), ElevationSEHigh = DBHelpers.Finite(reader, "elevation_2_se"),
                WaterHeight = DBHelpers.Finite(reader, "water_height")
            };
            if (reader["Heightfield"] is not byte[] bytes) throw new DatabaseException("Missing terrain heightfield.");
            terrain.ReadHeightfield(bytes);
            return terrain;
        }
        internal void ReadHeightfield(ReadOnlySpan<byte> bytes) {
            if (bytes.Length != 256 * 256 * sizeof(double)) throw new InvalidDataException("Terrain requires exactly 256x256 little-endian doubles.");
            var staged = new double[256,256]; double minimum = double.PositiveInfinity;
            for (int x = 0; x < 256; ++x)
            for (int y = 0; y < 256; ++y) {
                double height = BinaryPrimitives.ReadDoubleLittleEndian(bytes.Slice((x * 256 + y) * 8, 8));
                if (!double.IsFinite(height)) throw new InvalidDataException("Non-finite terrain height.");
                staged[x,y] = height; minimum = Math.Min(minimum, height);
            }
            Array.Copy(staged, _heightmap, staged.Length); TerrainHeightMin = minimum;
        }

        public double GetBlendedHeight(double x, double y) {
            if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x > 255 || y > 255)
                throw new ArgumentOutOfRangeException(nameof(x), "Terrain coordinates must be finite and in [0,255].");
            int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, 255), y1 = Math.Min(y0 + 1, 255);
            double dx = x - x0, dy = y - y0;
            return _heightmap[x0,y0] * (1-dx)*(1-dy) + _heightmap[x1,y0] * dx*(1-dy)
                + _heightmap[x0,y1] * (1-dx)*dy + _heightmap[x1,y1] * dx*dy;
        }
    }
}
