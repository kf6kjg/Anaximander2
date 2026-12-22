using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DataReader;
using MySqlConnector;
using NUnit.Framework;
using UnitTests.Geometry;

namespace UnitTests.Database;

/// <summary>
/// Container-free: the animated mark, what the inventory query asks and how its rows are read, and that a refusal is an answer (ADR 0092). The queries themselves run
/// against MySQL in <c>DatabaseTests</c> (AnimeshReadTests.cs).
/// </summary>
[TestFixture]
public class AnimeshRowTests {
    [Test]
    public void OnlyBitZeroOfAFourByteExtendedMeshParameterMarksAnAnimatedObject() {
        var mesh = Guid.NewGuid();
        Assert.That(LinksetAnimation.IsMarked(AnimeshFixtures.ExtraParams(mesh, 0, 1)), Is.True, "after the mesh parameter, as Halcyon writes it");
        Assert.That(LinksetAnimation.IsMarked(AnimeshFixtures.ExtraParams(null, 0, 0xFFFFFFFF)), Is.True);
        foreach (var blob in new byte[][] {
            [], [0], AnimeshFixtures.ExtraParams(mesh), AnimeshFixtures.ExtraParams(mesh, 0, 0), AnimeshFixtures.ExtraParams(mesh, 0, 0xFFFFFFFE),
            [1, 0x70, 0, 3, 0, 0, 0, 1, 0, 0], [1, 0x70, 0, 5, 0, 0, 0, 1, 0, 0, 0, 0], // not four bytes
            [1, 0x70, 0, 4, 0, 0, 0, 1, 0, 0], [2, 0x70, 0, 4, 0, 0, 0, 1, 0, 0, 0, 0x30], [1, 0x30, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0x70, 0, 4, 0, 0, 0, 1, 0, 0, 0], // cut short
            new byte[65537],
        }) Assert.That(LinksetAnimation.IsMarked(blob), Is.False, Convert.ToHexString(blob.AsSpan(0, Math.Min(blob.Length, 40))));
        // The bytes the query looks for are the ones written.
        Assert.That(Convert.ToHexString(AnimeshFixtures.ExtraParams(mesh, 0, 1)), Does.Contain("700004000000").And.Contain("300011000000"));
        Assert.That(Prim.Query, Does.Contain("LOCATE(0x700004000000, rootshape.ExtraParams) > 0").And.Contain("LOCATE(0x300011000000, ps.ExtraParams) > 0"));
    }

    [Test]
    public void TheInventoryQueryAsksForTheAnimationsOfTheNamedLinksetsAndNothingElse() {
        string query = LinksetAnimation.Query(3);
        Assert.That(query, Does.Contain("pr.RegionUUID=@region_id").And.Contain("pr.SceneGroupID IN (@linkset_0,@linkset_1,@linkset_2)").And.Contain("item.assetType=20").And.Contain("GROUP BY pr.SceneGroupID"));
        Assert.That(query.TrimStart(), Does.StartWith("SELECT pr.SceneGroupID AS linkset, MIN(item.assetID) AS first_asset, MAX(item.assetID) AS last_asset"));
        foreach (string word in new[] { "INSERT", "UPDATE", "DELETE", "FOR SHARE", "LOCK", "item.name", "itemID", "ownerID", "*" }) Assert.That(query, Does.Not.Contain(word));
    }

    private static LinksetAnimation Row(string first, string last) {
        var table = new DataTable();
        foreach (string name in new[] { "linkset", "first_asset", "last_asset" }) table.Columns.Add(name, typeof(string));
        table.Rows.Add(Guid.NewGuid().ToString(), first, last);
        var reader = table.CreateDataReader();
        Assert.That(reader.Read());
        return LinksetAnimation.FromRecord(reader).Animation;
    }

    [Test]
    public void OneAssetInSeveralItemsIsOneAnimation() {
        string a = "0f0e0d0c-0b0a-0908-0706-050403020100", b = "aaaaaaaa-0b0a-0908-0706-050403020100";
        Assert.That(Row(a, a), Is.EqualTo(new LinksetAnimation(LinksetAnimationStatus.One, Guid.Parse(a))));
        Assert.That(Row(b, b.ToUpperInvariant()), Is.EqualTo(new LinksetAnimation(LinksetAnimationStatus.One, Guid.Parse(b))), "the same id in another case");
        Assert.That(Row(a, b).Status, Is.EqualTo(LinksetAnimationStatus.Several));
        Assert.That(Row(a, "zzz").Status, Is.EqualTo(LinksetAnimationStatus.Several));
        Assert.That(Row("not an id", "not an id"), Is.EqualTo(new LinksetAnimation(LinksetAnimationStatus.One)), "one animation, and no asset to read");
    }

    /// <summary>A stand-in MySQL server: a handshake, OK to everything, and to a query the error given (null closes the connection instead).</summary>
    private static async Task Serve(TcpClient client, (ushort Code, string Text)? refusal, ConcurrentQueue<string> queries) {
        using (client)
            try {
                var stream = client.GetStream();
                async Task Send(byte sequence, byte[] payload) => await stream.WriteAsync((byte[])[(byte)payload.Length, (byte)(payload.Length >> 8), 0, sequence, .. payload]);
                var ascii = Encoding.ASCII;
                uint caps = 0x1 | 0x8 | 0x200 | 0x2000 | 0x8000 | 0x80000;
                await Send(0, [0x0a, .. ascii.GetBytes("8.0.36\0"), 1, 0, 0, 0, .. ascii.GetBytes("abcdefgh"), 0, (byte)caps, (byte)(caps >> 8), 0xff, 2, 0, (byte)(caps >> 16), (byte)(caps >> 24),
                    21, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. ascii.GetBytes("ijklmnopqrst"), 0, .. ascii.GetBytes("mysql_native_password\0")]);
                var header = new byte[4];
                while (true) {
                    await stream.ReadExactlyAsync(header);
                    var payload = new byte[header[0] | header[1] << 8 | header[2] << 16];
                    await stream.ReadExactlyAsync(payload);
                    if (header[3] == 0 && payload.Length > 0 && payload[0] == 0x01) return;
                    if (header[3] == 0 && payload.Length > 0 && payload[0] == 0x03 && ascii.GetString(payload) is var text && text.Contains("primitems")) {
                        queries.Enqueue(text);
                        if (refusal is not { } error) return;
                        await Send(1, [0xff, (byte)error.Code, (byte)(error.Code >> 8), .. ascii.GetBytes("#42000" + error.Text)]);
                    }
                    else await Send((byte)(header[3] + 1), [0, 0, 0, 2, 0, 0, 0]);
                }
            }
            catch (Exception) { }
    }

    [TestCase(1142, "SELECT command denied to user 'map'@'host' for table 'primitems'")]
    [TestCase(1146, "Table 'region_data.primitems' doesn't exist")]
    [TestCase(1143, "SELECT command denied to user 'map'@'host' for column 'assetID' in table 'primitems'")]
    [TestCase(0, null)]
    public async Task ARefusedOrBrokenReadIsAnAnswerForEveryLinksetAndNamesNoSecret(int code, string text) {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var queries = new ConcurrentQueue<string>();
        var accepting = Task.Run(async () => { try { while (true) _ = Serve(await listener.AcceptTcpClientAsync(), code == 0 ? null : ((ushort)code, text), queries); } catch (Exception) { } });
        string route = $"Server=127.0.0.1;Port={((IPEndPoint)listener.LocalEndpoint).Port};Database=none;User ID=map;Password=secret;Connection Timeout=10;Pooling=false;SslMode=None";
        Guid region = Guid.NewGuid(); var linksets = new[] { Guid.NewGuid(), Guid.NewGuid() };
        try {
            var found = await LinksetAnimation.LoadAsync(route, region, linksets, CancellationToken.None, 10);
            Assert.That(found.Keys, Is.EquivalentTo(linksets));
            Assert.That(found.Values.Select(a => a.Status), Has.All.EqualTo(LinksetAnimationStatus.Unreadable));
            string cause = found.Values.First().Failure;
            if (code != 0) Assert.That(cause, Does.Contain($"code {code}"));
            foreach (string secret in new[] { "secret", "map", "host", "primitems", "127.0.0.1" }) Assert.That(cause, Does.Not.Contain(secret));
            Assert.That(queries, Has.Count.EqualTo(1), "asked once");
            Assert.That(queries.Single(), Does.Contain(region.ToString()).And.Contain(linksets[0].ToString()).And.Contain(linksets[1].ToString()));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() => LinksetAnimation.LoadAsync(route, region, linksets, cancelled.Token, 10), "the caller's cancellation is no answer");
            Assert.That(await LinksetAnimation.LoadAsync(route, region, Array.Empty<Guid>(), CancellationToken.None, 10), Is.Empty);
            Assert.That(queries, Has.Count.EqualTo(1), "nothing marked, nothing asked");
        }
        finally { listener.Stop(); await accepting; MySqlConnection.ClearAllPools(); }
    }

    [Test]
    public async Task AServerThatNeverAnswersCostsTheReadsDeadlineAndThePoses() {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try {
            string route = $"Server=127.0.0.1;Port={((IPEndPoint)listener.LocalEndpoint).Port};Database=none;User ID=none;Password=none;Connection Timeout=60;Pooling=false";
            var id = Guid.NewGuid();
            var found = await LinksetAnimation.LoadAsync(route, Guid.NewGuid(), [id], CancellationToken.None, 1);
            Assert.That(found[id].Status, Is.EqualTo(LinksetAnimationStatus.Unreadable));
        }
        finally { listener.Stop(); }
    }
}
