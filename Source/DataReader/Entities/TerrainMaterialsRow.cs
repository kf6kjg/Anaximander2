using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace DataReader {
    /// <summary>How a region database answered the terrain-materials read.</summary>
    public enum TerrainMaterialsStatus {
        /// <summary>The region has a row in <c>region_terrain_materials</c>. It may still hold no material set (<see cref="TerrainMaterialsRow.HasSet"/>).</summary>
        Present,
        /// <summary>The table exists and the region has no row: the legacy terrain textures.</summary>
        NoRow,
        /// <summary>The database has no <c>region_terrain_materials</c> table (Halcyon region upgrade 4 not run): the legacy terrain textures.</summary>
        NoTable,
    }

    /// <summary>
    /// The region's row of Halcyon's <c>region_terrain_materials</c> (region upgrade 4, ADR 0043 there; PBR terrain), read-only: the four material ids of the
    /// four terrain slots and the overrides blob (a protobuf list of up to four override records, the slot as the face). No row, or a database without the
    /// table, means the legacy <c>regionsettings</c> textures. A set is valid only with four non-null ids (<see cref="HasSet"/>); a row with a null or
    /// unreadable id has no set, and its overrides are kept, as Halcyon keeps them. The overrides are returned as bytes for the renderer's own bounded
    /// reader: a blob over <see cref="MaxOverrideBytes"/> is not transferred (its length is reported instead), so an oversized hand edit costs no memory.
    /// </summary>
    public sealed class TerrainMaterialsRow {
        /// <summary>Halcyon's overrides for four slots are a few hundred bytes; the renderer's own limit for a materials blob is 64 KiB.</summary>
        public const int MaxOverrideBytes = 64 * 1024;
        public const int Slots = 4;
        public static readonly TerrainMaterialsRow NoTable = new() { Status = TerrainMaterialsStatus.NoTable };
        public static readonly TerrainMaterialsRow NoRow = new() { Status = TerrainMaterialsStatus.NoRow };

        public TerrainMaterialsStatus Status { get; private init; }
        /// <summary>The four material ids in slot order; a null or unreadable id is <see cref="Guid.Empty"/>. Empty when there is no row.</summary>
        public IReadOnlyList<Guid> MaterialIds { get; private init; } = Array.Empty<Guid>();
        /// <summary>True when the row names all four materials (no id is null): only then does the region use PBR terrain.</summary>
        public bool HasSet => MaterialIds.Count == Slots && !MaterialIds.Contains(Guid.Empty);
        /// <summary>The overrides blob; null when the column is NULL or empty, or the blob is oversized.</summary>
        public byte[] Overrides { get; private init; }
        /// <summary>The stored length when <see cref="Overrides"/> was not transferred because it is oversized.</summary>
        public long? OverridesOversizeBytes { get; private init; }
        /// <summary>Provenance only (Unix seconds of the last change).</summary>
        public long Updated { get; private init; }

        private const int NoSuchTable = 1146;

        internal static async Task<TerrainMaterialsRow> LoadAsync(string route, Guid id, CancellationToken cancellationToken, int timeout) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            try {
                await using var connection = await DBHelpers.OpenAsync(route, deadline.Token).ConfigureAwait(false);
                // The length is measured in the database and an oversized blob is never selected.
                const string sql = @"SELECT material_1, material_2, material_3, material_4, updated,
                    OCTET_LENGTH(overrides) AS overrides_bytes, CASE WHEN OCTET_LENGTH(overrides) <= @max THEN overrides END AS overrides
                    FROM region_terrain_materials WHERE region_id=@region_id LIMIT 1";
                await using var command = DBHelpers.Command(connection, sql, timeout);
                command.Parameters.AddWithValue("region_id", id.ToString("D"));
                command.Parameters.AddWithValue("max", MaxOverrideBytes);
                await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                if (!await reader.ReadAsync(deadline.Token).ConfigureAwait(false)) return NoRow;
                var row = FromRecord(reader);
                deadline.Token.ThrowIfCancellationRequested();
                return row;
            }
            catch (MySqlException error) when (error.Number == NoSuchTable) { return NoTable; }
            catch (MySqlException error) { throw DBHelpers.Failure(error); }
        }

        /// <summary>An unreadable id is no id: Halcyon reads such a row as no set. The connector maps a CHAR(36) column to a Guid and throws a <see cref="FormatException"/> for text that is none.</summary>
        private static Guid ReadId(IDataRecord record, string column) {
            try { return DBHelpers.Text(record, column) is { } text && Guid.TryParse(text, out var id) ? id : Guid.Empty; }
            catch (FormatException) { return Guid.Empty; }
        }

        internal static TerrainMaterialsRow FromRecord(IDataRecord record) {
            var ids = new Guid[Slots];
            for (int i = 0; i < Slots; ++i)
                ids[i] = ReadId(record, "material_" + (i + 1));
            long? bytes = DBHelpers.Optional<long>(record, "overrides_bytes");
            byte[] blob = record["overrides"] is byte[] stored ? stored : null;
            return new TerrainMaterialsRow {
                Status = TerrainMaterialsStatus.Present,
                MaterialIds = ids,
                Overrides = blob is { Length: > 0 } ? blob : null,
                OverridesOversizeBytes = bytes > MaxOverrideBytes ? bytes : null,
                Updated = DBHelpers.Optional<long>(record, "updated") ?? 0,
            };
        }
    }
}
