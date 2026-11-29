using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace DataReader {
    /// <summary>How a region database answered the environment read.</summary>
    public enum EnvironmentRowStatus {
        /// <summary>The region has a row in <c>region_environment</c>.</summary>
        Present,
        /// <summary>The table exists and the region has no row: the shipped default environment.</summary>
        NoRow,
        /// <summary>The database has no <c>region_environment</c> table (Halcyon rdb upgrade 2 not run): the default environment.</summary>
        NoTable,
        /// <summary>
        /// The table exists but has no <c>script_overrides</c> column (Halcyon rdb upgrade 3 not run): the default environment, like
        /// <see cref="NoTable"/>. Halcyon <c>d881bc44</c> selects that column unconditionally, so on such a database its own load
        /// fails and its visitors see the default day.
        /// </summary>
        NoOverridesColumn,
    }

    /// <summary>
    /// The region's row of Halcyon's <c>region_environment</c> (rdb upgrades 2 and 3; Brief 04, ADR 0033), read-only. Text columns
    /// longer than <see cref="MaxTextBytes"/> are not transferred: their text is null and their stored byte length is reported, so
    /// an oversized hand edit costs no memory. Parcel environments are not read here.
    /// </summary>
    public sealed class EnvironmentRow {
        /// <summary>Halcyon's own limit for these columns (<c>SettingsAsset.MaxBytes</c>, 512 KiB).</summary>
        public const int MaxTextBytes = 512 * 1024;
        public static readonly EnvironmentRow NoTable = new() { Status = EnvironmentRowStatus.NoTable };
        public static readonly EnvironmentRow NoRow = new() { Status = EnvironmentRowStatus.NoRow };
        public static readonly EnvironmentRow NoOverridesColumn = new() { Status = EnvironmentRowStatus.NoOverridesColumn };

        public EnvironmentRowStatus Status { get; private init; }
        /// <summary>LLSD notation of the whole day cycle; null when NULL (the shipped default) or oversized.</summary>
        public string DayCycle { get; private init; }
        /// <summary>The stored byte length when <see cref="DayCycle"/> was not transferred because it is oversized.</summary>
        public long? DayCycleOversizeBytes { get; private init; }
        /// <summary>LLSD notation of the llSetEnvironment layer; null when NULL or oversized.</summary>
        public string ScriptOverrides { get; private init; }
        public long? ScriptOverridesOversizeBytes { get; private init; }
        /// <summary>Provenance only: rises per change but can fall after a restored backup, so it is never an identity.</summary>
        public int EnvVersion { get; private init; }
        /// <summary>Provenance only: the day-cycle asset applied whole, or zero. The cycle itself is always inline.</summary>
        public Guid DayAssetId { get; private init; }
        /// <summary>Region-wide parcel override switch, for parcel environments (not rendered yet).</summary>
        public bool AllowParcelOverride { get; private init; }

        private const int NoSuchTable = 1146, BadField = 1054;

        internal static async Task<EnvironmentRow> LoadAsync(string route, Guid id, CancellationToken cancellationToken, int timeout) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            try {
                await using var connection = await DBHelpers.OpenAsync(route, deadline.Token).ConfigureAwait(false);
                try { return await QueryAsync(connection, id, withOverrides: true, timeout, deadline.Token).ConfigureAwait(false); }
                catch (MySqlException error) when (error.Number == BadField) {
                    // rdb upgrade 2 without upgrade 3. Halcyon d881bc44 selects script_overrides unconditionally, so its own load fails
                    // on such a database and its visitors see the default day: the cycle in the row is not what anyone is shown, and
                    // the answer is the default environment, like a missing table. Probe once without the column so that any other
                    // missing column still fails the read (a second 1054 is a DatabaseException, never a loop).
                    await QueryAsync(connection, id, withOverrides: false, timeout, deadline.Token).ConfigureAwait(false);
                    return NoOverridesColumn;
                }
            }
            catch (MySqlException error) when (error.Number == NoSuchTable) { return NoTable; }
            catch (MySqlException error) { throw DBHelpers.Failure(error); }
        }

        private static async Task<EnvironmentRow> QueryAsync(MySqlConnection connection, Guid id, bool withOverrides, int timeout, CancellationToken cancellationToken) {
            // Lengths are measured in the database and oversized text is never selected.
            string overrides = withOverrides
                ? ", OCTET_LENGTH(script_overrides) AS script_overrides_bytes, CASE WHEN OCTET_LENGTH(script_overrides) <= @max THEN script_overrides END AS script_overrides"
                : "";
            string sql = @"SELECT env_version, day_asset_id, allow_parcel_override,
                OCTET_LENGTH(day_cycle) AS day_cycle_bytes, CASE WHEN OCTET_LENGTH(day_cycle) <= @max THEN day_cycle END AS day_cycle" + overrides + @"
                FROM region_environment WHERE region_id=@region_id LIMIT 1";
            await using var command = DBHelpers.Command(connection, sql, timeout);
            command.Parameters.AddWithValue("region_id", id.ToString("D"));
            command.Parameters.AddWithValue("max", MaxTextBytes);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return NoRow;
            var row = FromRecord(reader, withOverrides); // Without the column this is only the probe; its row is discarded.
            cancellationToken.ThrowIfCancellationRequested();
            return row;
        }

        internal static EnvironmentRow FromRecord(IDataRecord record, bool readOverrides) {
            var (dayCycle, dayCycleOversize) = Text(record, "day_cycle", "day_cycle_bytes");
            var (overrides, overridesOversize) = readOverrides ? Text(record, "script_overrides", "script_overrides_bytes") : (null, null);
            return new EnvironmentRow {
                Status = EnvironmentRowStatus.Present,
                EnvVersion = Convert.ToInt32(record["env_version"], System.Globalization.CultureInfo.InvariantCulture),
                // Provenance only: an unparsable id must not fail the read.
                DayAssetId = Guid.TryParse(DBHelpers.Text(record, "day_asset_id"), out var asset) ? asset : Guid.Empty,
                AllowParcelOverride = Convert.ToBoolean(record["allow_parcel_override"], System.Globalization.CultureInfo.InvariantCulture),
                DayCycle = dayCycle, DayCycleOversizeBytes = dayCycleOversize,
                ScriptOverrides = overrides, ScriptOverridesOversizeBytes = overridesOversize,
            };
        }

        private static (string Text, long? OversizeBytes) Text(IDataRecord record, string column, string lengthColumn) {
            long? bytes = DBHelpers.Optional<long>(record, lengthColumn);
            string text = DBHelpers.Text(record, column);
            if (bytes == null) return (null, null); // SQL NULL.
            if (bytes > MaxTextBytes || text == null) return (null, bytes);
            return (text, null);
        }
    }
}
