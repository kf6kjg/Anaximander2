using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace DataReader {
    /// <summary>
    /// How a prim is drawn when it is not drawn in its stored place: a rigged mesh of an animated linkset, posed by the renderer (ADR 0092). The renderer works it out
    /// once after a read, from the whole linkset, and everything that asks where the prim is or how far it reaches takes it from here.
    /// </summary>
    public interface IPrimPose { }

    /// <summary>What the inventories of an animated linkset say about the animation to draw it with (ADR 0092).</summary>
    public enum LinksetAnimationStatus {
        /// <summary>No prim of the linkset holds an animation.</summary>
        None,
        /// <summary>Exactly one distinct animation asset (<see cref="LinksetAnimation.Asset"/>), in one prim or in several.</summary>
        One,
        /// <summary>Several distinct animation assets: nothing says which one runs.</summary>
        Several,
        /// <summary>The inventories could not be read (<see cref="LinksetAnimation.Failure"/>).</summary>
        Unreadable,
    }

    /// <param name="Asset">The one animation's asset id; empty for every other status, and when the stored text is no id.</param>
    /// <param name="Failure">A sanitized cause when the inventories could not be read; else null.</param>
    public sealed record LinksetAnimation(LinksetAnimationStatus Status, Guid Asset = default, string Failure = null) {
        public static readonly LinksetAnimation None = new(LinksetAnimationStatus.None);

        /// <summary>Most linksets one statement asks about; more are asked in further statements on the same connection.</summary>
        internal const int MaxLinksets = 200;
        /// <summary>Asset type of an animation (LibreMetaverse <c>AssetType.Animation</c>).</summary>
        internal const int AnimationAssetType = 20;

        /// <summary>
        /// At most one row a linkset, however full its inventories are: the least and the greatest animation asset id, equal when there is one distinct animation. Only
        /// animation rows are looked at, and only their asset ids leave the database.
        /// </summary>
        internal static string Query(int linksets) {
            var names = new StringBuilder();
            for (int i = 0; i < linksets; ++i) names.Append(i == 0 ? "@linkset_" : ",@linkset_").Append(i);
            return $@"SELECT pr.SceneGroupID AS linkset, MIN(item.assetID) AS first_asset, MAX(item.assetID) AS last_asset
                FROM prims pr INNER JOIN primitems item ON item.primID=pr.UUID
                WHERE pr.RegionUUID=@region_id AND pr.SceneGroupID IN ({names}) AND item.assetType={AnimationAssetType}
                AND item.assetID IS NOT NULL AND item.assetID NOT IN ('','00000000-0000-0000-0000-000000000000')
                GROUP BY pr.SceneGroupID";
        }

        /// <summary>
        /// The animations of <paramref name="linksets"/> (root prim ids) of one region, read-only, on a connection of its own. It never fails a render: a missing table, a
        /// refused grant, any other database error and the read's own deadline answer <see cref="LinksetAnimationStatus.Unreadable"/> for all of them. Only the caller's
        /// cancellation throws.
        /// </summary>
        internal static async Task<IReadOnlyDictionary<Guid, LinksetAnimation>> LoadAsync(string route, Guid regionId, IReadOnlyList<Guid> linksets,
                CancellationToken cancellationToken, int timeout) {
            var found = new Dictionary<Guid, LinksetAnimation>();
            if (linksets.Count == 0) return found;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
            string failure;
            try {
                await using var connection = await DBHelpers.OpenAsync(route, deadline.Token).ConfigureAwait(false);
                for (int start = 0; start < linksets.Count; start += MaxLinksets) {
                    int count = Math.Min(MaxLinksets, linksets.Count - start);
                    await using var command = DBHelpers.Command(connection, Query(count), timeout);
                    command.Parameters.AddWithValue("region_id", regionId.ToString("D"));
                    for (int i = 0; i < count; ++i) command.Parameters.AddWithValue("linkset_" + i, linksets[start + i].ToString("D"));
                    await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                    while (await reader.ReadAsync(deadline.Token).ConfigureAwait(false)) {
                        var (linkset, animation) = FromRecord(reader);
                        found[linkset] = animation;
                    }
                }
                deadline.Token.ThrowIfCancellationRequested();
                foreach (var id in linksets) found.TryAdd(id, None);
                return found;
            }
            // The driver may report the caller's cancellation as an error of its own.
            catch (Exception) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
            catch (MySqlException error) { failure = DBHelpers.Failure(error).Message; }
            catch (DatabaseException error) { failure = error.Message; }
            catch (OperationCanceledException) { failure = $"The read did not finish within {timeout} s."; }
            var unreadable = new LinksetAnimation(LinksetAnimationStatus.Unreadable, Failure: failure);
            return linksets.Distinct().ToDictionary(id => id, _ => unreadable);
        }

        internal static (Guid Linkset, LinksetAnimation Animation) FromRecord(IDataRecord record) {
            var linkset = DBHelpers.Id(record, "linkset");
            Guid? first = ReadId(record, "first_asset"), last = ReadId(record, "last_asset");
            // Text that is no id names no asset the renderer could read: one animation, and a missing one.
            if (first == null && last == null) return (linkset, new LinksetAnimation(LinksetAnimationStatus.One));
            return (linkset, first == last ? new LinksetAnimation(LinksetAnimationStatus.One, first.Value) : new LinksetAnimation(LinksetAnimationStatus.Several));
        }

        // The connector maps a CHAR(36) column to a Guid and throws a FormatException for text that is none (as in TerrainMaterialsRow).
        private static Guid? ReadId(IDataRecord record, string column) {
            try { return DBHelpers.Text(record, column) is { } text && Guid.TryParse(text, out var id) ? id : null; }
            catch (FormatException) { return null; }
        }

        /// <summary>
        /// Whether a prim's stored <c>ExtraParams</c> mark an animated object (Halcyon <c>docs/animated-mesh.md</c>): the extended mesh parameter, kind 0x70, exactly four
        /// bytes, bit 0 of the little-endian flag word. Only a root prim's mark means anything. An entry of another length is ignored, a later valid one replaces an
        /// earlier, and a blob whose framing is broken marks nothing.
        /// </summary>
        public static bool IsMarked(ReadOnlySpan<byte> extraParams) {
            if (extraParams.IsEmpty || extraParams.Length > 65536) return false;
            int count = extraParams[0];
            extraParams = extraParams[1..];
            bool marked = false;
            for (int i = 0; i < count; ++i) {
                if (extraParams.Length < 6) return false;
                ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(extraParams);
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(extraParams[2..]);
                extraParams = extraParams[6..];
                if (length > extraParams.Length) return false;
                if (kind == 0x70 && length == 4) marked = (extraParams[0] & 1) != 0;
                extraParams = extraParams[(int)length..];
            }
            return marked;
        }
    }
}
