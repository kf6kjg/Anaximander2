using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Chattel;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using InWorldz.Data.Assets.Stratus;
using NUnit.Framework;

namespace UnitTests.Database;

// Builds only the standalone C++ server. No sibling source checkout or simulator assemblies.
internal sealed class WhipService : IAsyncDisposable {
    public const string Password = "chattel-integration-only";
    private IContainer _container;
    private bool _paused;
    public string Host => _container.Hostname;
    public int Port => _container.GetMappedPublicPort(32700);

    public static async Task<WhipService> Start() {
        var service = new WhipService();
        try {
            string directory = Path.Combine(AppContext.BaseDirectory, "whip-fixtures");
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, "Dockerfile"))
                .Concat(File.ReadAllBytes(Path.Combine(directory, "whip.cfg"))).ToArray())).ToLowerInvariant();
            string image = "anaximander-whip-integration:" + hash;
            await Docker(TimeSpan.FromMinutes(8), "build", "--tag", image, directory);
            TestContext.Out.WriteLine("WHIP build inputs SHA-256: " + hash);
            TestContext.Out.WriteLine(await Docker(TimeSpan.FromSeconds(20), "image", "inspect", "--format", "{{.Id}}", image));
            service._container = new ContainerBuilder(image).WithPortBinding(AvailablePort(), 32700)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(32700)).Build();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await service._container.StartAsync(deadline.Token);
            var inputs = await service._container.ExecAsync(new[] { "sh", "-c", "dpkg-query -W g++ cmake make libboost-dev libsqlite3-dev libc6; sha256sum /server/whip" }, deadline.Token);
            Assert.That(inputs.ExitCode, Is.Zero, inputs.Stderr);
            TestContext.Out.WriteLine("WHIP compiler/dependencies and executable:\n" + inputs.Stdout);
            return service;
        } catch { await service.DisposeAsync(); throw; }
    }

    // Docker-assigned (HostPort="") bindings can change on stop/start. Reserve an
    // ephemeral host port and bind it explicitly so the tested endpoint stays stable.
    internal static int AvailablePort() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async Task Put(StratusAsset asset) {
        using var server = new AssetServerWHIP("fixture-seed", Host, Port, Password);
        await new ChattelWriter(new ChattelConfiguration(server)).PutAssetAsync(asset).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(await server.RequestAssetAsync(asset.Id).WaitAsync(TimeSpan.FromSeconds(20)), Is.EqualTo(asset), "Seed traverses real WHIP both ways.");
    }

    public async Task Pause() {
        await Docker(TimeSpan.FromSeconds(15), "pause", _container.Id); _paused = true;
    }
    public async Task Unpause() {
        if (!_paused) return;
        await Docker(TimeSpan.FromSeconds(15), "unpause", _container.Id); _paused = false;
    }
    public async Task Stop() {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _container.StopAsync(deadline.Token);
    }
    public async Task Restart() {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await _container.StartAsync(deadline.Token);
    }
    public async ValueTask DisposeAsync() {
        if (_container == null) return;
        await Unpause();
        var logs = await _container.GetLogsAsync();
        TestContext.Out.WriteLine("WHIP logs:\n" + logs.Stdout + logs.Stderr);
        await _container.DisposeAsync();
    }

    internal static async Task<string> Docker(TimeSpan timeout, params string[] arguments) {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
        Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(timeout); }
        catch { if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(); throw; }
        string result = await output + await errors;
        if (process.ExitCode != 0) throw new InvalidOperationException("docker " + arguments[0] + " failed: " + result);
        return result;
    }
}
