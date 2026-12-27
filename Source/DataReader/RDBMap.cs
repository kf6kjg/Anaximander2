// RDBMap.cs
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
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibreMetaverse;
using MySqlConnector;
using Anaximander.Configuration;

namespace DataReader {
    public sealed class RDBMap {
        private sealed record Snapshot(Dictionary<Guid, Region> Regions, Dictionary<Vector2, Region> Coordinates);
        private Snapshot _snapshot = new(new(), new());
        private readonly object _publication = new();
        private readonly SemaphoreSlim _refresh = new(1);
        private readonly string _core;
        private readonly string _partial;
        private readonly string _lookupFolder;
        private readonly int _timeout = 30;
        private bool _cleanupAllowed;
        private readonly SharedRows _shared = new();
        /// <summary>From now until it is disposed, <paramref name="readers"/> and their neighbours are read from the database once, and each reader takes the answer (<see cref="SharedRows"/>).</summary>
        public SharedRows.Scope ShareRows(IEnumerable<Guid> readers, CancellationToken cancellationToken) =>
            _shared.Open(readers.Select(GetRegionByUUID).Where(region => region?.Location != null), cancellationToken);

        internal const string DiscoverySql = @"SELECT e.RegionID, m.rdb_host_id, h.host_name,
            r.regionName, r.locX, r.locY, r.serverIP, r.serverPort
            FROM estate_map e
            LEFT JOIN RegionRdbMapping m ON m.region_id = e.RegionID
            LEFT JOIN RdbHosts h ON h.id = m.rdb_host_id
            LEFT JOIN regions r ON r.uuid = e.RegionID
            ORDER BY e.RegionID";

        public RDBMap(AppConfiguration config, CancellationToken cancellationToken = default) {
            var database = config.Database;
            string configuredCore = database.MasterDatabaseConnectionString;
            if (string.IsNullOrWhiteSpace(configuredCore)) throw new DatabaseException("Missing master database connection string.");
            _core = DBHelpers.Normalize(configuredCore);
            _partial = database.RDBConnectionStringPartial;
            _timeout = database.CommandTimeoutSeconds;
            if (_timeout < 1 || _timeout > 3600) throw new DatabaseException("CommandTimeoutSeconds must be 1..3600.");
            _lookupFolder = Path.Combine(config.Folders.MapTilePath, "by_uuid");
            UpdateMapAsync(cancellationToken).GetAwaiter().GetResult();
        }

        // Synthetic/read-only composition snapshots use the same map/adjacency representation.
        internal RDBMap(IEnumerable<Region> regions, bool cleanupAllowed = false) { _snapshot = BuildSnapshot(regions); _cleanupAllowed = cleanupAllowed; }
        public bool CanAuthorizeCleanup { get { lock (_publication) return _cleanupAllowed; } }
        internal void InvalidateCleanup() { lock (_publication) _cleanupAllowed = false; }

        public async Task UpdateMapAsync(CancellationToken cancellationToken = default) {
            await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                InvalidateCleanup();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(_timeout));
                var ct = deadline.Token;
                var previous = Volatile.Read(ref _snapshot);
                var staged = new List<Region>();
                await using (var connection = await DBHelpers.OpenAsync(_core, ct).ConfigureAwait(false))
                await using (var command = DBHelpers.Command(connection, DiscoverySql, _timeout))
                await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false)) {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false)) {
                        Guid id = DBHelpers.Id(reader, "RegionID");
                        if (DBHelpers.Optional<int>(reader, "rdb_host_id") != null && DBHelpers.Text(reader, "host_name") == null)
                            throw new DatabaseException("Region has an unresolved RDB host mapping.");
                        string host = DBHelpers.Text(reader, "host_name");
                        var x = DBHelpers.Optional<int>(reader, "locX"); var y = DBHelpers.Optional<int>(reader, "locY");
                        if (x.HasValue && (x.Value < 0 || x.Value > 16777215 || y < 0 || y > 16777215)) throw new DatabaseException("Region coordinates must be exact nonnegative grid integers, 0..16777215.");
                        if (x.HasValue != y.HasValue) throw new DatabaseException("Incomplete region coordinates.");
                        if (!x.HasValue && DBHelpers.Text(reader,"regionName") != null) throw new DatabaseException("Online registration has no coordinates.");
                        Vector2? location = x.HasValue ? new Vector2(x.Value, y.Value) : null;
                        if (!location.HasValue && previous.Regions.TryGetValue(id, out var old)) location = old.Location;
                        location ??= ReadStoredLocation(id);
                        staged.Add(new Region(GetRDBConnectionString(host), _timeout) {
                            Id = id, Location = location, Size = new Vector2(256, 256),
                            Name = DBHelpers.Text(reader, "regionName"), ServerIP = DBHelpers.Text(reader, "serverIP"),
                            ServerPort = DBHelpers.Optional<int>(reader, "serverPort"), ReadFailed = InvalidateCleanup
                        });
                    }
                }
                // A lost RDB route cannot turn a partial refresh into cleanup authority.
                foreach (string route in staged.Select(r => r.ConnectionString).Distinct()) {
                    await using var connection = await DBHelpers.OpenAsync(route, ct).ConfigureAwait(false);
                    await using var command = DBHelpers.Command(connection, "SELECT 1", _timeout);
                    await DBHelpers.ScalarAsync(command, ct).ConfigureAwait(false);
                }
                var snapshot = BuildSnapshot(staged);
                ct.ThrowIfCancellationRequested();
                lock (_publication) {
                    Volatile.Write(ref _snapshot, snapshot);
                    // Unknown member coordinates are not evidence that their existing tiles are dead.
                    _cleanupAllowed = staged.All(region => region.HasKnownCoordinates());
                }
            }
            catch (MySqlException error) { throw DBHelpers.Failure(error); }
            finally { _refresh.Release(); }
        }

        private Vector2? ReadStoredLocation(Guid id) {
            if (_lookupFolder == null) return null;
            string path = Path.Combine(_lookupFolder, id.ToString());
            if (!File.Exists(path)) return null;
            try {
                var values = File.ReadAllText(path).Split(',');
                if (values.Length == 2 && int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)
                    && int.TryParse(values[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) && x is >= 0 and <= 16777215 && y is >= 0 and <= 16777215) return new Vector2(x, y);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null; // Membership remains; missing coordinates withhold cleanup authority.
        }

        internal string GetRDBConnectionString(string host) {
            if (string.IsNullOrWhiteSpace(_partial)) return _core;
            try {
                var core = new MySqlConnectionStringBuilder(_core);
                var builder = new MySqlConnectionStringBuilder(_partial);
                if (string.IsNullOrWhiteSpace(host)) {
                    builder.Server = core.Server;
                    if (!builder.ContainsKey("Port")) builder.Port = core.Port;
                }
                else {
                    // Optional explicit port permits routed databases on nondefault endpoints.
                    if (!Uri.TryCreate("mysql://" + host, UriKind.Absolute, out var endpoint) || !string.IsNullOrEmpty(endpoint.UserInfo)
                        || endpoint.AbsolutePath != "/" || !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
                        throw new DatabaseException("Invalid RDB host endpoint.");
                    builder.Server = endpoint.Host;
                    if (endpoint.Port > 0) builder.Port = (uint)endpoint.Port;
                }
                return DBHelpers.Normalize(builder.ConnectionString);
            }
            catch (ArgumentException) { throw new DatabaseException("Invalid region database connection options."); }
        }

        private Snapshot BuildSnapshot(IEnumerable<Region> source) {
            var regions = new Dictionary<Guid, Region>(); var coordinates = new Dictionary<Vector2, Region>();
            foreach (var region in source) {
                if (region.Id == Guid.Empty || !regions.TryAdd(region.Id, region)) throw new DatabaseException("Duplicate or empty region UUID.");
                if (region.Location.HasValue && !coordinates.TryAdd(region.Location.Value, region)) throw new DatabaseException("Duplicate region coordinates.");
            }
            foreach (var region in regions.Values) {
                var neighbors = new List<Region>();
                if (region.Location.HasValue)
                    for (int x = -1; x <= 1; ++x)
                    for (int y = -1; y <= 1; ++y)
                        if ((x != 0 || y != 0) && coordinates.TryGetValue(region.Location.Value + new Vector2(x, y), out var neighbor)) neighbors.Add(neighbor);
                region._adjacentRegions = neighbors;
                region.Shared = _shared;
            }
            return new Snapshot(regions, coordinates);
        }

        /// <summary>
        /// Asks <paramref name="schema"/> whether any distinct region database the current members use has the EEP schema (ADR 0048).
        /// The routes are the ones the renderer reads through; they never leave this class.
        /// </summary>
        public Task<EnvironmentSchemaResult> ProbeEnvironmentSchemaAsync(EnvironmentSchema schema, CancellationToken cancellationToken = default) =>
            schema.ProbeAsync(Volatile.Read(ref _snapshot).Regions.Values.Select(region => region.ConnectionString).ToArray(), cancellationToken);

        public void UpdateMap() => UpdateMapAsync().GetAwaiter().GetResult();
        public void DeleteOldMapEntries() => UpdateMap(); // Authoritative discovery includes membership/removal together.
        public int GetRegionCount() => Volatile.Read(ref _snapshot).Regions.Count;
        /// <summary>
        /// The members whose position is unknown: no row in <c>regions</c>, no earlier position in this process and no <c>by_uuid/&lt;id&gt;</c> lookup file
        /// (ADR 0061). They keep their membership and are never drawn; while any exists <see cref="CanAuthorizeCleanup"/> is false.
        /// </summary>
        public IReadOnlyList<Guid> GetUnlocatedRegionIds() =>
            Volatile.Read(ref _snapshot).Regions.Values.Where(region => !region.HasKnownCoordinates()).Select(region => region.Id).Order().ToArray();
        public IEnumerable<Guid> GetRegionUUIDs() => Volatile.Read(ref _snapshot).Regions.Keys.ToArray();
        public Region GetRegionByUUID(Guid id) => Volatile.Read(ref _snapshot).Regions.GetValueOrDefault(id);
        public Region GetRegionByLocation(int x, int y) => Volatile.Read(ref _snapshot).Coordinates.GetValueOrDefault(new Vector2(x, y));
        public void UpdateRegionLocation(Guid id, int x, int y) {
            lock (_publication) {
                var old = _snapshot;
                if (!old.Regions.TryGetValue(id, out var region)) throw new DatabaseException("Unknown region UUID.");
                var updated = region.WithLocation(new Vector2(x, y));
                Volatile.Write(ref _snapshot, BuildSnapshot(old.Regions.Values.Select(r => r.Id == id ? updated : r.Copy())));
            }
        }

        public IDisposable AcquireCleanupLease() {
            Monitor.Enter(_publication);
            if (!_cleanupAllowed) { Monitor.Exit(_publication); throw new DatabaseException("Cleanup requires a successful complete authoritative database snapshot."); }
            return new CleanupLease(_publication);
        }
        private sealed class CleanupLease(object gate) : IDisposable {
            private object _gate = gate;
            public void Dispose() { var gate = Interlocked.Exchange(ref _gate, null); if (gate != null) Monitor.Exit(gate); }
        }
    }
}
