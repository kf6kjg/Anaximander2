using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Database;

public class ProbeTests {
    [Test]
    public async Task RegionProbesBoundConcurrencyRespectCancellationAndTreatRefusalAsOffline() {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var accepted = new List<TcpClient>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var region = new Region(null) { ServerIP = "127.0.0.1", ServerPort = ((IPEndPoint)listener.LocalEndpoint).Port };
        try {
            var probes = new List<Task<bool>>();
            for (int i = 0; i < 8; i++) probes.Add(region.IsCurrentlyAccessibleAsync(cancellation.Token));
            for (int i = 0; i < 4; i++) accepted.Add(await listener.AcceptTcpClientAsync(cancellation.Token));
            await Task.Delay(100, cancellation.Token);
            Assert.That(listener.Pending(), Is.False, "Only four probes may own network connections.");
            cancellation.Cancel();
            foreach (var probe in probes) await Assert.CatchAsync<OperationCanceledException>(async () => await probe);
        } finally { foreach (var socket in accepted) socket.Dispose(); listener.Stop(); }
        Assert.That(await region.IsCurrentlyAccessibleAsync(), Is.False, "Connection refusal is a crashed/offline probe result.");
    }
}
