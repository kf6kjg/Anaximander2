using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace DataReader {
    /// <summary>
    /// The linksets of a region and its adjacent regions that hold a script, and the region's own prims in them (ADR 0100). A script can change every prim of its linkset, so
    /// the whole linkset counts as scripted.
    /// </summary>
    /// <param name="Linksets">The root prim ids of the linksets with a script in any prim's inventory.</param>
    /// <param name="OwnPrims">The region's own prims of those linksets, in id order, whatever their size, height and kind: a small one may be a light or part of an animated object, and what decides
    /// whether one is drawn is what a script can change. Temporary prims are left out; they are never drawn.</param>
    /// <param name="Failure">A sanitized cause when an inventory could not be read, and then nothing is scripted; else null.</param>
    public sealed record ScriptedObjects(IReadOnlySet<Guid> Linksets, IReadOnlyList<Guid> OwnPrims, string Failure = null) {
        public static readonly ScriptedObjects None = new(new HashSet<Guid>(), Array.Empty<Guid>());

        /// <summary>Asset type of a script's source text (LibreMetaverse <c>AssetType.LSLText</c>), the type a script has in a prim's inventory.</summary>
        internal const int ScriptAssetType = 10;

        /// <summary>
        /// Every prim of a linkset with a script: its linkset, itself, and whether it is there to stay (the geometry query's rule for temporary prims). The derived table is each scripted linkset once, however full the inventories are.
        /// </summary>
        internal const string Query = @"SELECT pr.SceneGroupID AS linkset, pr.UUID AS prim,
            ((COALESCE(pr.ObjectFlags,0) & 1610612736) = 0 AND (COALESCE(root.ObjectFlags,0) & 1610612736) = 0) AS stays
            FROM (SELECT DISTINCT holder.SceneGroupID FROM prims holder INNER JOIN primitems item ON item.primID=holder.UUID
                WHERE holder.RegionUUID=@region_id AND item.assetType=10) scripted
            INNER JOIN prims pr ON pr.SceneGroupID=scripted.SceneGroupID AND pr.RegionUUID=@region_id
            LEFT JOIN prims root ON root.UUID=pr.SceneGroupID AND root.RegionUUID=pr.RegionUUID";

        /// <summary>
        /// One region's scripted linksets and their prims, read-only, on a connection of its own. It never fails a render: a missing table, a refused grant, any other database
        /// error and the read's own deadline answer a <see cref="Failure"/> with nothing scripted, which costs extra redraws and never a missed one. Only the caller's
        /// cancellation throws.
        /// </summary>
        internal static async Task<ScriptedObjects> LoadAsync(string route, Guid regionId, CancellationToken cancellationToken, int timeout) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            string failure;
            try {
                await using var connection = await DBHelpers.OpenAsync(route, deadline.Token).ConfigureAwait(false);
                await using var command = DBHelpers.Command(connection, Query, timeout);
                command.Parameters.AddWithValue("region_id", regionId.ToString("D"));
                await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                var linksets = new HashSet<Guid>();
                var prims = new SortedSet<Guid>();
                while (await reader.ReadAsync(deadline.Token).ConfigureAwait(false)) {
                    linksets.Add(DBHelpers.Id(reader, "linkset"));
                    if (Convert.ToInt64(reader["stays"], System.Globalization.CultureInfo.InvariantCulture) != 0) prims.Add(DBHelpers.Id(reader, "prim"));
                }
                deadline.Token.ThrowIfCancellationRequested();
                return new ScriptedObjects(linksets, new List<Guid>(prims));
            }
            // The driver may report the caller's cancellation as an error of its own.
            catch (Exception) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
            catch (MySqlException error) { failure = DBHelpers.Failure(error).Message; }
            catch (DatabaseException error) { failure = error.Message; }
            catch (OperationCanceledException) { failure = $"The read did not finish within {timeout} s."; }
            return None with { Failure = failure };
        }
    }
}
