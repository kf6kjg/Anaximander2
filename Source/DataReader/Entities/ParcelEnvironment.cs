using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace DataReader {
    /// <summary>How a region database answered the parcel environment read.</summary>
    public enum ParcelEnvironmentStatus {
        /// <summary>The <c>parcel_environment</c> table was read (it may hold no parcel of this region with a day cycle of its own).</summary>
        Read,
        /// <summary>The database has no <c>parcel_environment</c> table (Halcyon rdb upgrade 2 not run): no parcel has an environment of its own.</summary>
        NoTable,
        /// <summary>The table has no <c>script_overrides</c> column (rdb upgrade 3 not run): like <see cref="NoTable"/>, as for the region row.</summary>
        NoOverridesColumn,
    }

    /// <summary>
    /// One parcel with an environment of its own: its <c>parcel_environment</c> row and its <c>land</c> bitmap. Only parcels whose row has a
    /// non-NULL <c>day_cycle</c> are read (a NULL one is "no environment of its own: the region's applies", and Halcyon discards a script layer
    /// on such a row). Text over <see cref="EnvironmentRow.MaxTextBytes"/> is never transferred (its text is null and its length is reported).
    /// </summary>
    public sealed class ParcelEnvironmentRow {
        /// <summary>Exactly the length of a stored parcel bitmap: 64 x 64 cells of 4 m, one bit per cell.</summary>
        public const int BitmapBytes = 512;

        /// <summary><c>parcel_environment.parcel_id</c>, which is <c>land.UUID</c> (the viewers' parcel id is the separate <c>LocalLandID</c>).</summary>
        public Guid ParcelId { get; internal init; }
        public string DayCycle { get; internal init; }
        public long? DayCycleOversizeBytes { get; internal init; }
        public string ScriptOverrides { get; internal init; }
        public long? ScriptOverridesOversizeBytes { get; internal init; }
        /// <summary>
        /// The parcel's 512-byte <c>land.Bitmap</c> (bit <c>k</c> of byte <c>n</c> is cell <c>8n + k</c>, cell = <c>y * 64 + x</c>, row 0 south).
        /// Null when the column is NULL, which Halcyon reads as the whole region (<see cref="WholeRegion"/>), or when its length is wrong
        /// (<see cref="BadBitmapBytes"/> says so and the parcel cannot be placed).
        /// </summary>
        public byte[] Bitmap { get; internal init; }
        /// <summary>The bitmap column is NULL: the parcel covers the whole region.</summary>
        public bool WholeRegion { get; internal init; }
        /// <summary>The stored bitmap's length when it is not <see cref="BitmapBytes"/>; such a bitmap is not transferred.</summary>
        public long? BadBitmapBytes { get; internal init; }
        /// <summary>The parcel has no <c>land</c> row in this region (a stale environment row): it cannot be placed.</summary>
        public bool NoLand { get; internal init; }
    }

    /// <summary>The parcels of one region that have an environment of their own, read with bounded transfers (ADR 0036).</summary>
    public sealed class ParcelEnvironmentSet {
        /// <summary>Most <c>parcel_environment</c> rows considered per region, in <c>parcel_id</c> order. A region has at most a few dozen.</summary>
        public const int MaxParcels = 128;
        /// <summary>Most bytes of <c>day_cycle</c> plus <c>script_overrides</c> text transferred for all parcels of a region together; parcels past it, in <c>parcel_id</c> order, are skipped.</summary>
        public const int MaxTotalTextBytes = 4 * 1024 * 1024;

        public static readonly ParcelEnvironmentSet Empty = new(ParcelEnvironmentStatus.Read, Array.Empty<ParcelEnvironmentRow>(), 0, 0);
        public static readonly ParcelEnvironmentSet NoTable = new(ParcelEnvironmentStatus.NoTable, Array.Empty<ParcelEnvironmentRow>(), 0, 0);
        public static readonly ParcelEnvironmentSet NoOverridesColumn = new(ParcelEnvironmentStatus.NoOverridesColumn, Array.Empty<ParcelEnvironmentRow>(), 0, 0);

        public ParcelEnvironmentStatus Status { get; }
        /// <summary>The parcels, in ascending <c>parcel_id</c> (ordinal text) order, at most <see cref="MaxParcels"/>.</summary>
        public IReadOnlyList<ParcelEnvironmentRow> Parcels { get; }
        /// <summary>More than <see cref="MaxParcels"/> rows matched: the rest, in order, were not read.</summary>
        public bool Truncated { get; }
        /// <summary>Parcels, in order from the first that did not fit, left out because <see cref="MaxTotalTextBytes"/> was reached.</summary>
        public int SkippedForBudget { get; }
        /// <summary>Rows whose <c>parcel_id</c> is not a UUID: ignored.</summary>
        public int InvalidIds { get; internal init; }

        public ParcelEnvironmentSet(ParcelEnvironmentStatus status, IReadOnlyList<ParcelEnvironmentRow> parcels, int skippedForBudget, int truncated) {
            Status = status; Parcels = parcels; SkippedForBudget = skippedForBudget; Truncated = truncated > 0;
        }

        private const int NoSuchTable = 1146, BadField = 1054;

        /// <param name="afterSizes">Test seam: runs once, after the sizes were measured and before the text is read, so a test can change the
        /// rows between the two reads. Production passes null.</param>
        internal static async Task<ParcelEnvironmentSet> LoadAsync(string route, Guid regionId, CancellationToken cancellationToken, int timeout,
                Func<Task> afterSizes = null) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            try {
                await using var connection = await DBHelpers.OpenAsync(route, deadline.Token).ConfigureAwait(false);
                // Phase 1 and 2 read parcel_environment. Only a missing table or column there is "no parcel environments": a missing
                // land table (phase 3) is a broken region database and fails like the terrain read.
                List<Meta> chosen;
                int truncated, skipped, invalid;
                try {
                    (chosen, truncated, skipped, invalid) = await ChooseAsync(connection, regionId, withOverrides: true, timeout, deadline.Token).ConfigureAwait(false);
                } catch (MySqlException error) when (error.Number == BadField) {
                    // As for the region row: probe once without the column so any other missing column still fails (a second 1054 is a DatabaseException).
                    await ChooseAsync(connection, regionId, withOverrides: false, timeout, deadline.Token).ConfigureAwait(false);
                    return NoOverridesColumn;
                } catch (MySqlException error) when (error.Number == NoSuchTable) { return NoTable; }
                if (chosen.Count == 0) return new ParcelEnvironmentSet(ParcelEnvironmentStatus.Read, Array.Empty<ParcelEnvironmentRow>(), skipped, truncated) { InvalidIds = invalid };

                if (afterSizes != null) await afterSizes().ConfigureAwait(false);
                Dictionary<string, Text> text;
                try { text = await TextAsync(connection, regionId, chosen, timeout, deadline.Token).ConfigureAwait(false); }
                catch (MySqlException error) when (error.Number == NoSuchTable) { return NoTable; }
                var bitmaps = await BitmapsAsync(connection, regionId, chosen, timeout, deadline.Token).ConfigureAwait(false);

                var rows = new List<ParcelEnvironmentRow>(chosen.Count);
                long budget = MaxTotalTextBytes;
                int overBudget = skipped;
                for (int i = 0; i < chosen.Count; ++i) {
                    deadline.Token.ThrowIfCancellationRequested();
                    var meta = chosen[i];
                    text.TryGetValue(meta.Key, out var texts);
                    // A column that grew after the size probe was not transferred beyond its measured length (the SQL bound): that parcel is left
                    // out alone, its text cannot be trusted. The total is then re-checked on what was really received; the first parcel that
                    // would pass the budget ends the list, as in phase one, and the rest are discarded unread by this loop.
                    if (texts != null && texts.Grew) { ++overBudget; continue; }
                    long used = (texts?.DayCycle == null ? 0 : (long)System.Text.Encoding.UTF8.GetByteCount(texts.DayCycle))
                        + (texts?.Overrides == null ? 0 : System.Text.Encoding.UTF8.GetByteCount(texts.Overrides));
                    if (used > budget) { overBudget += chosen.Count - i; break; }
                    budget -= used;
                    bitmaps.TryGetValue(meta.Id, out var land);
                    rows.Add(new ParcelEnvironmentRow {
                        ParcelId = meta.Id,
                        DayCycle = meta.DayCycleOversize == null ? texts?.DayCycle : null, DayCycleOversizeBytes = meta.DayCycleOversize,
                        ScriptOverrides = meta.OverridesOversize == null ? texts?.Overrides : null, ScriptOverridesOversizeBytes = meta.OverridesOversize,
                        Bitmap = land?.Bitmap, WholeRegion = land != null && land.Whole, BadBitmapBytes = land?.BadBytes, NoLand = land == null,
                    });
                }
                deadline.Token.ThrowIfCancellationRequested();
                return new ParcelEnvironmentSet(ParcelEnvironmentStatus.Read, rows, overBudget, truncated) { InvalidIds = invalid };
            }
            catch (MySqlException error) { throw DBHelpers.Failure(error); }
        }

        // DayCycleBytes and OverridesBytes are the lengths measured in phase one of the columns that may be transferred (0 for an oversized one).
        private sealed record Meta(string Key, Guid Id, long? DayCycleOversize, long? OverridesOversize, long TextBytes, long DayCycleBytes, long OverridesBytes);
        private sealed record Text(string DayCycle, string Overrides, bool Grew);
        private sealed record Land(byte[] Bitmap, bool Whole, long? BadBytes);

        // Phase 1: sizes only. Rows are taken in parcel_id order; the first that would pass the total budget ends the list (it and the rest are skipped).
        private static async Task<(List<Meta> Chosen, int Truncated, int Skipped, int Invalid)> ChooseAsync(MySqlConnection connection, Guid regionId,
                bool withOverrides, int timeout, CancellationToken cancellationToken) {
            string sql = "SELECT parcel_id, OCTET_LENGTH(day_cycle) AS day_cycle_bytes" + (withOverrides ? ", OCTET_LENGTH(script_overrides) AS script_overrides_bytes" : "")
                + " FROM parcel_environment WHERE region_id=@region_id AND day_cycle IS NOT NULL ORDER BY parcel_id LIMIT @row_limit";
            await using var command = DBHelpers.Command(connection, sql, timeout);
            command.Parameters.AddWithValue("region_id", regionId.ToString("D"));
            command.Parameters.AddWithValue("row_limit", MaxParcels + 1);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var chosen = new List<Meta>();
            int count = 0, skipped = 0, invalid = 0;
            long budget = MaxTotalTextBytes;
            bool full = false;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                if (++count > MaxParcels) continue; // The extra row only says that the cap was hit.
                string key = DBHelpers.Text(reader, "parcel_id");
                if (!Guid.TryParse(key, out var id)) { ++invalid; continue; }
                long day = DBHelpers.Optional<long>(reader, "day_cycle_bytes") ?? 0;
                long overrides = withOverrides ? DBHelpers.Optional<long>(reader, "script_overrides_bytes") ?? 0 : 0;
                long? dayOversize = day > EnvironmentRow.MaxTextBytes ? day : null, overridesOversize = overrides > EnvironmentRow.MaxTextBytes ? overrides : null;
                long bytes = (dayOversize == null ? day : 0) + (overridesOversize == null ? overrides : 0);
                if (full || bytes > budget) { full = true; ++skipped; continue; }
                budget -= bytes;
                chosen.Add(new Meta(key, id, dayOversize, overridesOversize, bytes, dayOversize == null ? day : 0, overridesOversize == null ? overrides : 0));
            }
            cancellationToken.ThrowIfCancellationRequested();
            return (chosen, count > MaxParcels ? 1 : 0, skipped, invalid);
        }

        // Phase 2: the text of the chosen parcels. Each column is bounded in SQL by the length phase one measured for that very parcel and
        // column (an oversized column by 0), so whatever the rows became since, the transfer cannot exceed what phase one budgeted. A column
        // longer than its measured length comes back NULL, and its parcel is marked as grown (the lengths are returned for that) so the
        // caller leaves it out.
        private static async Task<Dictionary<string, Text>> TextAsync(MySqlConnection connection, Guid regionId, List<Meta> chosen, int timeout,
                CancellationToken cancellationToken) {
            var wanted = chosen.Where(m => m.TextBytes > 0).ToList();
            var result = new Dictionary<string, Text>(StringComparer.OrdinalIgnoreCase);
            if (wanted.Count == 0) return result;
            string dayBound = Bound(wanted, "d"), overridesBound = Bound(wanted, "o");
            string sql = @"SELECT parcel_id,
                CASE WHEN OCTET_LENGTH(day_cycle) <= " + dayBound + @" THEN day_cycle END AS day_cycle,
                CASE WHEN OCTET_LENGTH(script_overrides) <= " + overridesBound + @" THEN script_overrides END AS script_overrides,
                OCTET_LENGTH(day_cycle) AS day_cycle_bytes, OCTET_LENGTH(script_overrides) AS script_overrides_bytes
                FROM parcel_environment WHERE region_id=@region_id AND parcel_id IN (" + InList(wanted.Count) + ")";
            await using var command = DBHelpers.Command(connection, sql, timeout);
            command.Parameters.AddWithValue("region_id", regionId.ToString("D"));
            for (int i = 0; i < wanted.Count; ++i) {
                string n = i.ToString(CultureInfo.InvariantCulture);
                command.Parameters.AddWithValue("p" + n, wanted[i].Key);
                command.Parameters.AddWithValue("d" + n, wanted[i].DayCycleBytes);
                command.Parameters.AddWithValue("o" + n, wanted[i].OverridesBytes);
            }
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var measured = wanted.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                string key = DBHelpers.Text(reader, "parcel_id");
                // Grown: a column phase one measured as transferable is now longer than that (an oversized one is never transferred, and says so already).
                bool grew = measured.TryGetValue(key, out var meta)
                    && ((meta.DayCycleOversize == null && (DBHelpers.Optional<long>(reader, "day_cycle_bytes") ?? 0) > meta.DayCycleBytes)
                        || (meta.OverridesOversize == null && (DBHelpers.Optional<long>(reader, "script_overrides_bytes") ?? 0) > meta.OverridesBytes));
                result[key] = new Text(DBHelpers.Text(reader, "day_cycle"), DBHelpers.Text(reader, "script_overrides"), grew);
            }
            return result;
        }

        // SQL: the length measured for this row's parcel, 0 for any other row (the IN list leaves none).
        private static string Bound(List<Meta> wanted, string prefix) =>
            "(CASE parcel_id " + string.Concat(Enumerable.Range(0, wanted.Count).Select(i => {
                string n = i.ToString(CultureInfo.InvariantCulture);
                return " WHEN @p" + n + " THEN @" + prefix + n;
            })) + " ELSE 0 END)";

        // Phase 3: the bitmaps. Anything but exactly 512 bytes is measured and left in the database.
        private static async Task<Dictionary<Guid, Land>> BitmapsAsync(MySqlConnection connection, Guid regionId, List<Meta> chosen, int timeout,
                CancellationToken cancellationToken) {
            var result = new Dictionary<Guid, Land>();
            string sql = @"SELECT UUID, OCTET_LENGTH(Bitmap) AS bitmap_bytes, CASE WHEN OCTET_LENGTH(Bitmap) = " + ParcelEnvironmentRow.BitmapBytes.ToString(CultureInfo.InvariantCulture)
                + " THEN Bitmap END AS bitmap FROM land WHERE RegionUUID=@region_id AND UUID IN (" + InList(chosen.Count) + ")";
            await using var command = DBHelpers.Command(connection, sql, timeout);
            command.Parameters.AddWithValue("region_id", regionId.ToString("D"));
            for (int i = 0; i < chosen.Count; ++i) command.Parameters.AddWithValue("p" + i.ToString(CultureInfo.InvariantCulture), chosen[i].Key);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                if (!Guid.TryParse(DBHelpers.Text(reader, "UUID"), out var id)) continue;
                long? length = DBHelpers.Optional<long>(reader, "bitmap_bytes");
                var bytes = reader["bitmap"] is byte[] value ? value : null;
                result[id] = length == null ? new Land(null, true, null)
                    : bytes is { Length: ParcelEnvironmentRow.BitmapBytes } ? new Land(bytes, false, null) : new Land(null, false, length);
            }
            return result;
        }

        private static string InList(int count) => string.Join(",", Enumerable.Range(0, count).Select(i => "@p" + i.ToString(CultureInfo.InvariantCulture)));
    }
}
