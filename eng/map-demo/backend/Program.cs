using System.Data;
using System.Text.Json;
using Anaximander.Configuration;
using MySqlConnector;

// One bounded, read-only snapshot per invocation. Credentials never leave this process.
try {
    if (args.Length != 1) throw new ArgumentException();
    var config = ConfigurationLoader.Load(["--config", args[0]]);
    var options = new MySqlConnectionStringBuilder(config.Database.MasterDatabaseConnectionString) {
        PersistSecurityInfo = false, Pooling = false, DefaultCommandTimeout = 5
    };
    options.ConnectionTimeout = Math.Min(options.ConnectionTimeout, 5);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var ct = deadline.Token;
    await using var connection = new MySqlConnection(options.ConnectionString);
    await connection.OpenAsync(ct);
    await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, true, ct);

    // Registration, not a missing tile or a failed query, establishes online status.
    // Core upgrade 8 preserves the name/location/access when registration is removed.
    const string withDefinitions = """
        SELECT e.RegionID AS id, m.rdb_host_id AS mapped, h.host_name AS host, COALESCE(r.regionName, d.name) AS name,
            COALESCE(r.locX, d.locX) AS x, COALESCE(r.locY, d.locY) AS y,
            r.uuid IS NOT NULL AS online,
            CASE WHEN r.uuid IS NULL THEN 0 ELSE COALESCE(a.users, 0) END AS users
        FROM estate_map e
        LEFT JOIN regions r ON r.uuid = e.RegionID
        LEFT JOIN region_definitions d ON d.id = e.RegionID
        LEFT JOIN RegionRdbMapping m ON m.region_id = e.RegionID
        LEFT JOIN RdbHosts h ON h.id = m.rdb_host_id
        LEFT JOIN (SELECT currentRegion, COUNT(*) AS users FROM agents
            WHERE agentOnline <> 0 GROUP BY currentRegion) a ON a.currentRegion = e.RegionID
        ORDER BY e.RegionID LIMIT 100001
        """;
    const string legacy = """
        SELECT e.RegionID AS id, m.rdb_host_id AS mapped, h.host_name AS host,
            r.regionName AS name, r.locX AS x, r.locY AS y, r.uuid IS NOT NULL AS online,
            CASE WHEN r.uuid IS NULL THEN 0 ELSE COALESCE(a.users, 0) END AS users
        FROM estate_map e LEFT JOIN regions r ON r.uuid = e.RegionID
        LEFT JOIN RegionRdbMapping m ON m.region_id = e.RegionID
        LEFT JOIN RdbHosts h ON h.id = m.rdb_host_id
        LEFT JOIN (SELECT currentRegion, COUNT(*) AS users FROM agents
            WHERE agentOnline <> 0 GROUP BY currentRegion) a ON a.currentRegion = e.RegionID
        ORDER BY e.RegionID LIMIT 100001
        """;

    async Task<List<RegionRow>> Read(string sql) {
        var result = new List<RegionRow>();
        var coordinates = new HashSet<(uint, uint)>();
        await using var command = new MySqlCommand(sql, connection, transaction) { CommandTimeout = 5 };
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) {
            // Members with no registration or definition have no location here (an offline
            // member of an older core): the caller places them from the renderer's by_uuid lookup.
            uint? x = reader["x"] is DBNull ? null : Convert.ToUInt32(reader["x"]);
            uint? y = reader["y"] is DBNull ? null : Convert.ToUInt32(reader["y"]);
            if (result.Count == 100000 || (x.HasValue && y.HasValue && !coordinates.Add((x.Value, y.Value)))) throw new InvalidDataException();
            string host = reader["host"] is DBNull ? null : (string)reader["host"];
            if (reader["mapped"] is not DBNull && host == null) throw new InvalidDataException();
            result.Add(new RegionRow { Id = reader.GetGuid("id"), Host = host, X = x.HasValue && y.HasValue ? x : null, Y = x.HasValue && y.HasValue ? y : null,
                Name = reader["name"] is DBNull ? null : (string)reader["name"],
                Online = Convert.ToBoolean(reader["online"]), Users = Convert.ToInt64(reader["users"]) });
        }
        return result;
    }

    List<RegionRow> regions;
    try { regions = await Read(withDefinitions); }
    catch (MySqlException error) when (error.Number == 1146 && error.Message.Contains("region_definitions", StringComparison.Ordinal)) {
        regions = await Read(legacy); // Older core schemas have online registration only.
    }
    string RegionConnection(string host) {
        if (string.IsNullOrWhiteSpace(config.Database.RDBConnectionStringPartial)) return options.ConnectionString;
        var region = new MySqlConnectionStringBuilder(config.Database.RDBConnectionStringPartial);
        if (string.IsNullOrWhiteSpace(host)) {
            region.Server = options.Server;
            if (!region.ContainsKey("Port")) region.Port = options.Port;
        } else {
            if (!Uri.TryCreate("mysql://" + host, UriKind.Absolute, out var endpoint) ||
                !string.IsNullOrEmpty(endpoint.UserInfo) || endpoint.AbsolutePath != "/" ||
                !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment)) throw new InvalidDataException();
            region.Server = endpoint.Host;
            if (endpoint.Port > 0) region.Port = (uint)endpoint.Port;
        }
        region.PersistSecurityInfo = false;
        region.Pooling = false;
        region.ConnectionTimeout = Math.Min(region.ConnectionTimeout, 5);
        region.DefaultCommandTimeout = 5;
        return region.ConnectionString;
    }
    // regions.access is not reliably maturity: read the actual persisted setting.
    foreach (var route in regions.GroupBy(r => RegionConnection(r.Host))) {
        await using var rdb = new MySqlConnection(route.Key);
        await rdb.OpenAsync(ct);
        await using var readOnly = await rdb.BeginTransactionAsync(IsolationLevel.RepeatableRead, true, ct);
        foreach (var batch in route.Chunk(1000)) {
            var byId = batch.ToDictionary(r => r.Id);
            await using var command = new MySqlCommand { Connection = rdb, Transaction = readOnly, CommandTimeout = 5 };
            for (int i = 0; i < batch.Length; i++) command.Parameters.AddWithValue("@id" + i, batch[i].Id.ToString("D"));
            command.CommandText = "SELECT regionUUID, maturity FROM regionsettings WHERE regionUUID IN (" +
                string.Join(",", Enumerable.Range(0, batch.Length).Select(i => "@id" + i)) + ")";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) {
                var row = byId[reader.GetGuid("regionUUID")];
                row.Rating = reader["maturity"] is DBNull ? null : Convert.ToInt32(reader["maturity"]) switch {
                    0 => "PG", 1 => "Mature", 2 => "Adult", _ => null
                };
            }
        }
        await readOnly.RollbackAsync(ct);
    }
    await transaction.RollbackAsync(ct);
    // `unlocated` carries region ids for the launcher process only; it never reaches browsers.
    Console.WriteLine(JsonSerializer.Serialize(new {
        regions = regions.Where(r => r.X.HasValue).Select(r => new {
            x = r.X, y = r.Y, name = r.Name, online = r.Online, users = r.Users, rating = r.Rating }),
        unlocated = regions.Where(r => !r.X.HasValue).Select(r => new {
            id = r.Id.ToString("D"), name = r.Name, rating = r.Rating })
    }));
}
catch (Exception error) {
    // Driver/config errors can contain credentials, hosts or private schema details.
    Console.Error.WriteLine($"Metadata unavailable ({error.GetType().Name}" +
        (error is MySqlException mysql ? $"; code {mysql.Number}" : "") + ").");
    Console.WriteLine("{\"regions\":[],\"warning\":\"Region details unavailable. Check database configuration and refresh.\"}");
    return 1;
}
return 0;

sealed class RegionRow {
    public Guid Id;
    public string Host, Name, Rating;
    public uint? X, Y;
    public bool Online;
    public long Users;
}
