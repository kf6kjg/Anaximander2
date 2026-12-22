// Region.cs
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
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse;

namespace DataReader {
    public class Region {
        public Guid Id { get; internal set; }
        public Vector2? Location { get; internal set; }
        public string Name { get; internal set; }
        public string ServerIP { get; internal set; }
        public int? ServerPort { get; internal set; }
        public Vector2 Size { get; internal set; }
        internal IEnumerable<Region> _adjacentRegions;
        internal string _rdbConnectionString;
        internal string ConnectionString => _rdbConnectionString;
        internal Action ReadFailed;
        private readonly int _timeout;
        private static readonly HttpClient StatusClient = new() { Timeout = TimeSpan.FromSeconds(5) };
        private static readonly SemaphoreSlim ProbeLimit = new(4);
        internal Region(string route) : this(route, 30) { }
        internal Region(string route, int timeout) { _rdbConnectionString = route; _timeout = timeout; }
        internal Region Copy() => (Region)MemberwiseClone();
        internal Region WithLocation(Vector2 location) { var copy = Copy(); copy.Location = location; return copy; }

        public IEnumerable<Prim> GetPrims() => GetPrimsAsync().GetAwaiter().GetResult();
        public async Task<IReadOnlyList<Prim>> GetPrimsAsync(CancellationToken cancellationToken = default) {
            try {
                if (!Location.HasValue) throw new DatabaseException("Region has no known coordinates.");
                var prims = (await Prim.LoadPrimsAsync(_rdbConnectionString, Id, cancellationToken, _timeout).ConfigureAwait(false)).ToList();
                await ReadAnimationsAsync(_rdbConnectionString, Id, prims, cancellationToken).ConfigureAwait(false);
                foreach (var adjacent in _adjacentRegions ?? Array.Empty<Region>()) {
                    if (!adjacent.Location.HasValue) continue;
                    var neighboring = await Prim.LoadPrimsAsync(adjacent._rdbConnectionString, adjacent.Id, cancellationToken, _timeout).ConfigureAwait(false);
                    await ReadAnimationsAsync(adjacent._rdbConnectionString, adjacent.Id, neighboring, cancellationToken).ConfigureAwait(false);
                    foreach (var prim in neighboring) { prim.Offset((adjacent.Location.Value - Location.Value) * Size); prims.Add(prim); }
                }
                return prims;
            }
            catch { ReadFailed?.Invoke(); throw; }
        }
        /// <summary>
        /// Gives each prim of an animated linkset what the linkset's inventories say about its animation (ADR 0092). A region without such a linkset asks nothing. The read
        /// comes after the prims' and is apart from it: all it can cost is poses, so its failure is an answer (<see cref="LinksetAnimationStatus.Unreadable"/>).
        /// </summary>
        private async Task ReadAnimationsAsync(string route, Guid region, IReadOnlyList<Prim> prims, CancellationToken cancellationToken) {
            var marked = prims.Where(prim => prim.InAnimatedLinkset).ToList();
            if (marked.Count == 0) return;
            var animations = await LinksetAnimation.LoadAsync(route, region, marked.Select(prim => prim.LinksetId).Distinct().ToList(), cancellationToken, _timeout).ConfigureAwait(false);
            foreach (var prim in marked) prim.Animation = animations[prim.LinksetId];
        }
        /// <summary>
        /// The light-bearing prims of this region and its adjacent regions (shifted like <see cref="GetPrimsAsync"/>): read-only, independent of
        /// the geometry filters, so a prim too small, untextured or phantom to be drawn still lights the map (ADR 0034 amendment). A read failure
        /// throws and revokes cleanup authority like every other read.
        /// </summary>
        public async Task<PrimLightSet> GetLightPrimsAsync(CancellationToken cancellationToken = default) {
            try {
                if (!Location.HasValue) throw new DatabaseException("Region has no known coordinates.");
                var own = await Prim.LoadLightsAsync(_rdbConnectionString, Id, cancellationToken, _timeout).ConfigureAwait(false);
                var lights = own.Lights.ToList();
                int truncated = own.Truncated;
                foreach (var adjacent in _adjacentRegions ?? Array.Empty<Region>()) {
                    if (!adjacent.Location.HasValue) continue;
                    var neighboring = await Prim.LoadLightsAsync(adjacent._rdbConnectionString, adjacent.Id, cancellationToken, _timeout).ConfigureAwait(false);
                    truncated += neighboring.Truncated;
                    foreach (var light in neighboring.Lights) { light.Offset((adjacent.Location.Value - Location.Value) * Size); lights.Add(light); }
                }
                return new PrimLightSet(lights, truncated);
            }
            catch { ReadFailed?.Invoke(); throw; }
        }
        /// <summary>
        /// The terrains of the adjacent regions with known coordinates (the eight positions round this one), each with its id and its offset in
        /// whole regions from this one: read-only, for the 3D bake's ground, shadows and altitude rule along shared edges (ADR 0063). A region
        /// with no terrain row is left out (its terrain is unknown, as over the void); any other read failure throws and revokes cleanup
        /// authority like the other reads.
        /// </summary>
        public async Task<IReadOnlyList<AdjacentTerrain>> GetAdjacentTerrainsAsync(CancellationToken cancellationToken = default) {
            try {
                if (!Location.HasValue) throw new DatabaseException("Region has no known coordinates.");
                var terrains = new List<AdjacentTerrain>();
                foreach (var adjacent in _adjacentRegions ?? Array.Empty<Region>()) {
                    if (!adjacent.Location.HasValue) continue;
                    var offset = adjacent.Location.Value - Location.Value;
                    var terrain = await Terrain.LoadAsync(adjacent._rdbConnectionString, adjacent.Id, cancellationToken, _timeout).ConfigureAwait(false);
                    if (terrain == null) continue;
                    terrains.Add(new AdjacentTerrain(adjacent.Id, (int)offset.X, (int)offset.Y, terrain));
                }
                return terrains;
            }
            catch { ReadFailed?.Invoke(); throw; }
        }
        public Terrain GetTerrain() => GetTerrainAsync().GetAwaiter().GetResult();
        public async Task<Terrain> GetTerrainAsync(CancellationToken cancellationToken = default) {
            try {
                return await Terrain.LoadAsync(_rdbConnectionString, Id, cancellationToken, _timeout).ConfigureAwait(false)
                    ?? throw new DatabaseException("Region terrain/settings row is missing.");
            }
            catch { ReadFailed?.Invoke(); throw; }
        }
        /// <summary>
        /// The region's EEP environment row. A database without the table answers <see cref="EnvironmentRow.NoTable"/>,
        /// not a failure; any other read failure throws and revokes cleanup authority like terrain and prim reads, so a transient
        /// outage cannot publish a tile drawn with the wrong environment.
        /// </summary>
        public async Task<EnvironmentRow> GetEnvironmentAsync(CancellationToken cancellationToken = default) {
            try {
                return await EnvironmentRow.LoadAsync(_rdbConnectionString, Id, cancellationToken, _timeout).ConfigureAwait(false);
            }
            catch { ReadFailed?.Invoke(); throw; }
        }
        /// <summary>
        /// The parcels of this region that have an environment of their own, with their <c>land</c> bitmaps (E5, ADR 0036): read-only and
        /// bounded (<see cref="ParcelEnvironmentSet.MaxParcels"/> rows, <see cref="ParcelEnvironmentSet.MaxTotalTextBytes"/> of text). A database without
        /// the table or the <c>script_overrides</c> column answers an empty set with that status, not a failure; any other read failure throws and
        /// revokes cleanup authority like the other reads.
        /// </summary>
        public async Task<ParcelEnvironmentSet> GetParcelEnvironmentsAsync(CancellationToken cancellationToken = default) {
            try {
                return await ParcelEnvironmentSet.LoadAsync(_rdbConnectionString, Id, cancellationToken, _timeout).ConfigureAwait(false);
            }
            catch { ReadFailed?.Invoke(); throw; }
        }
        /// <summary>
        /// The region's PBR terrain material row (<c>region_terrain_materials</c>, Halcyon region upgrade 4), read-only. A database without the table, or a
        /// region without a row, answers a status of its own, not a failure (the legacy terrain textures); any other read failure throws and revokes cleanup
        /// authority like the other reads.
        /// </summary>
        public async Task<TerrainMaterialsRow> GetTerrainMaterialsAsync(CancellationToken cancellationToken = default) {
            try {
                return await TerrainMaterialsRow.LoadAsync(_rdbConnectionString, Id, cancellationToken, _timeout).ConfigureAwait(false);
            }
            catch { ReadFailed?.Invoke(); throw; }
        }
        public bool HasKnownCoordinates() => Location.HasValue;
        public bool IsListedAsOnline() => Name != null;
        public bool IsCurrentlyAccessable() => IsCurrentlyAccessibleAsync().GetAwaiter().GetResult();
        public async Task<bool> IsCurrentlyAccessibleAsync(CancellationToken cancellationToken = default) {
            if (ServerIP == null || ServerPort == null) return false;
            await ProbeLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return (await StatusClient.GetStringAsync(new UriBuilder("http", ServerIP, ServerPort.Value, "simstatus/").Uri, cancellationToken).ConfigureAwait(false)).Trim() == "OK"; }
            catch (HttpRequestException) { return false; }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
            finally { ProbeLimit.Release(); }
        }
    }

    /// <summary>An adjacent region's terrain (<see cref="Region.GetAdjacentTerrainsAsync"/>): its id, its offset in whole regions and its terrain.</summary>
    public sealed record AdjacentTerrain(Guid RegionId, int Dx, int Dy, Terrain Terrain);
}
