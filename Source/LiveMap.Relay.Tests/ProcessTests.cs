using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>
    /// The relay as an operator runs it: its built executable in its own process, configured by a TOML file in a disposable directory,
    /// on an ephemeral port, with stand-in producers and model-checked subscribers, stopped with SIGTERM. LIVEMAP_RELAY_DLL selects
    /// another build of the relay (for example one extracted from a release archive).
    /// </summary>
    [TestFixture]
    [Category("RelayProcess")]
    [NonParallelizable]
    public class ProcessTests
    {
        private string _dir;
        private readonly List<RelayProcess> _processes = new List<RelayProcess>();

        [SetUp]
        public void SetUp()
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                Assert.Ignore("process tests send POSIX signals");
            }

            _dir = Path.Combine(Path.GetTempPath(), "livemap-relay-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var p in _processes) { p.Kill(); }
            _processes.Clear();
            try { Directory.Delete(_dir, recursive: true); } catch (Exception) { /* best effort: a disposable directory */ }
        }

        public static string RelayDll()
        {
            string env = Environment.GetEnvironmentVariable("LIVEMAP_RELAY_DLL");
            if (!string.IsNullOrEmpty(env)) { return env; }
            return typeof(ProcessTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "RelayBuildDll").Value;
        }

        private RelayProcess Start(string toml, params string[] args)
        {
            string config = Path.Combine(_dir, "LiveMapRelay.toml");
            File.WriteAllText(config, toml);
            var p = RelayProcess.Start(_dir, new[] { "--config", config }.Concat(args).ToArray());
            _processes.Add(p);
            return p;
        }

        private const string Key = "process-test-key-6b2f9d";

        private static string Describe(TestSubscriber s, uint x, uint y)
        {
            var r = s.Region(x, y);
            return $"\n[sub ({x},{y}) live={r?.Stream.Live.Count} level={r?.Level} messages={s.Count} ended={s.Ended} close={s.CloseStatus} problems={s.Problems}]";
        }

        private static string Config(string extra = "") => $@"
[Listener]
ListenAddress = ""127.0.0.1""
Port = 0

[Producers]
APIKeys = ""{Key}""
AttemptIntervalSeconds = 0

[Subscribers]
MaxConnectionsPerAddress = 500
{extra}
";

        [Test]
        public async Task EndToEndWithStandInProducersAndSigterm()
        {
            var relay = Start(Config());
            Uri base_ = await relay.WaitForListenAsync();
            await using var producers = new Producers();
            var regionA = Guid.NewGuid();
            var a = producers.Start(base_, regionA, 2000, 2000, Producers.World(60, 4, 3, 2, 2), o => o.ApiKey = Key, key: Key);
            var b = producers.Start(base_, Guid.NewGuid(), 2001, 2000, Producers.World(61, 2, 2, 0, 0), o => o.ApiKey = Key, key: Key);

            await using var sub = await TestSubscriber.ConnectAsync(base_);
            await sub.SubscribeAsync(2, 2000, 2000, 2000, 2000); // the zoom-2 tile with both regions
            Assert.That(await Wait.For(() => sub.Region(2000, 2000)?.Stream.Live.Count == 11 && sub.Region(2001, 2000)?.Stream.Live.Count == 4, 10000), Is.True, relay.Output + Describe(sub, 2000, 2000) + Describe(sub, 2001, 2000));
            Assert.That(await Wait.For(() => sub.Updates(2000, 2000).SelectMany(u => u.Frames).Count(f => f.Kind == FrameKind.Delta) >= 5, 5000), Is.True, "deltas");
            Assert.That(sub.Region(2000, 2000).Stream.Live.Keys.ToHashSet().SetEquals(a.Core.Engine.LiveIndices) || a.Core.Engine.LiveIndices.Count() != 11, Is.True);

            // Upgrade checks of the real process.
            Assert.That((await Http.TryUpgradeAsync(Http.Producer(base_, Guid.NewGuid()), key: "wrong")).Status, Is.EqualTo(403));
            Assert.That((await Http.TryUpgradeAsync(Http.Producer(base_, regionA), key: Key)).Status, Is.EqualTo(409));
            var http = new Uri(base_.ToString().Replace("ws://", "http://"));
            using (var raw = await RawClient.UpgradeAsync(http, "/" + Constants.ProducerPathPrefix + Guid.NewGuid(), RawClient.WebSocketHeaders(authorization: Key)))
            {
                await raw.SendBinaryAsync(new byte[] { 0x0f, 0x00 });
                Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(1007));
            }

            // A producer reconnect: a new stream for the subscriber.
            producers.Start(base_, Guid.NewGuid(), 2000, 2001, Producers.World(62, 1, 0, 0, 0), o => o.ApiKey = Key, key: Key);
            Assert.That(await Wait.For(() => sub.Region(2000, 2001)?.Stream.Live.Count == 1, 10000), Is.True, "a region appearing in the subscription");
            Assert.That(sub.Clean, Is.True, sub.Problems);

            // SIGTERM: every socket gets 1001 and the process exits 130.
            relay.Signal(15);
            Assert.That(await relay.WaitForExitAsync(20000), Is.EqualTo(130), relay.Output);
            Assert.That(await Wait.For(() => sub.CloseStatus != null), Is.True);
            Assert.That(sub.CloseStatus, Is.EqualTo(1001));
            Assert.That(await Wait.For(() => a.LastCloseCode != null && b.LastCloseCode != null), Is.True);
            Assert.That((a.LastCloseCode, b.LastCloseCode), Is.EqualTo((1001, 1001)));
            Assert.That(relay.Output, Does.Not.Contain(Key), "keys are never logged");
            Assert.That(relay.Output, Does.Contain("Producer session for region " + regionA));
            Assert.That(relay.Output, Does.Contain("stopped"));
        }

        [Test]
        public async Task OverloadStepsTheLadderAndClientsSeeIt()
        {
            // A budget the flood producer exceeds, with fast rounds: the relay sends it poorer controls, its subscriber sees the level,
            // the well-watched region keeps level 0, and nobody is closed.
            var relay = Start(Config(@"[Control]
MaxEntities = 4096

[Quality]
EvaluateMilliseconds = 250
CpuPercent = 0
OutboundBytesPerSecond = 0
InboundBytesPerSecond = 40000
DownPercent = 50
DownIntervalMilliseconds = 600
UpClearSeconds = 3
UpIntervalSeconds = 3"));
            Uri base_ = await relay.WaitForListenAsync();
            await using var producers = new Producers();
            // The well-watched region comes first and is seen at level 0 by all its watchers before the flood starts: the policy steps the
            // regions with the fewest subscribers first, so a flood that begins while the calm region has no watchers yet would be
            // allowed to step the calm region down (by design), and which came first would decide the test.
            var calm = producers.Start(base_, Guid.NewGuid(), 4000, 4000, Producers.World(65, 2, 2, 0, 0), o => o.ApiKey = Key, key: Key);
            var calmWatchers = new List<TestSubscriber>();
            for (int i = 0; i < 3; i++)
            {
                var w = await TestSubscriber.ConnectAsync(base_);
                await w.SubscribeAsync(1, 4000, 4000, 4000, 4000);
                calmWatchers.Add(w);
            }

            Assert.That(await Wait.For(() => calmWatchers.All(w => w.Region(4000, 4000)?.Level == 0), 20000), Is.True, relay.Output + string.Join("", calmWatchers.Select(w => Describe(w, 4000, 4000))));
            var flood = producers.Start(base_, Guid.NewGuid(), 4001, 4000, Producers.World(64, 0, 1500, 0, 0), o => o.ApiKey = Key, key: Key);
            await using var floodWatcher = await TestSubscriber.ConnectAsync(base_);
            await floodWatcher.SubscribeAsync(1, 4001, 4000, 4001, 4000);

            Assert.That(await Wait.For(() => floodWatcher.Region(4001, 4000)?.Level >= 2, 20000), Is.True, relay.Output + Describe(floodWatcher, 4001, 4000));
            Assert.That(flood.Core.Control.ControlSeq, Is.GreaterThan(1u), "a control after the hello");
            Assert.That(calm.Core.Control.Params.FrameIntervalMs, Is.EqualTo(200u), "the well-watched region keeps level 0");
            Assert.That(calmWatchers.All(w => w.Region(4000, 4000)?.Level == 0), Is.True);
            Assert.That((flood.Connections, calm.Connections), Is.EqualTo((1, 1)));
            Assert.That(floodWatcher.Clean && calmWatchers.All(w => w.Clean), Is.True, floodWatcher.Problems + string.Join("", calmWatchers.Select(w => w.Problems)));
            relay.Signal(15);
            Assert.That(await relay.WaitForExitAsync(20000), Is.EqualTo(130), relay.Output);
            foreach (var w in calmWatchers) { await w.DisposeAsync(); }
        }

        [Test]
        public async Task ConfigurationErrorsExit2WithoutQuotingValues()
        {
            var noKey = Start(Config().Replace($"APIKeys = \"{Key}\"", "APIKeys = \"\""));
            Assert.That(await noKey.WaitForExitAsync(15000), Is.EqualTo(2));
            Assert.That(noKey.Output, Does.Contain("Producers.APIKeys"));

            var wrongType = Start(Config().Replace("Port = 0", "Port = \"secret-port-value\""));
            Assert.That(await wrongType.WaitForExitAsync(15000), Is.EqualTo(2));
            Assert.That(wrongType.Output, Does.Contain("LiveMapRelay.toml:"), "the location");
            Assert.That(wrongType.Output, Does.Not.Contain("secret-port-value"), "not the value");

            var unknown = Start(Config("Unknown = \"x-secret-x\""));
            Assert.That(await unknown.WaitForExitAsync(15000), Is.EqualTo(2));
            Assert.That(unknown.Output, Does.Contain("unknown setting"));
            Assert.That(unknown.Output, Does.Not.Contain("x-secret-x"));

            var broken = Start("[Producers\nAPIKeys = \"y-secret-y\"");
            Assert.That(await broken.WaitForExitAsync(15000), Is.EqualTo(2));
            Assert.That(broken.Output, Does.Not.Contain("y-secret-y"));
        }

        [Test]
        public async Task KeysOnTheCommandLineAndUnreadableFilesExit2()
        {
            var cli = Start(Config(), "--Producers.APIKeys", "cli-secret-key");
            Assert.That(await cli.WaitForExitAsync(15000), Is.EqualTo(2));
            Assert.That(cli.Output, Does.Contain("not accepted on the command line"));
            Assert.That(cli.Output, Does.Not.Contain("cli-secret-key"));
            string locked = Path.Combine(_dir, "locked.toml");
            File.WriteAllText(locked, Config());
            if (OperatingSystem.IsWindows()) { Assert.Ignore("POSIX file modes"); return; }
            File.SetUnixFileMode(locked, UnixFileMode.None); // unreadable (unless the tests run as root)
            if (Environment.UserName == "root") { Assert.Ignore("root reads any file"); }
            var unreadable = RelayProcess.Start(_dir, new[] { "--config", locked });
            _processes.Add(unreadable);
            Assert.That(await unreadable.WaitForExitAsync(15000), Is.EqualTo(2), unreadable.Output);
            Assert.That(unreadable.Output, Does.Contain("cannot be read"));
        }

        [Test]
        public async Task EnvironmentAndCommandLineOverrideTheFile()
        {
            string config = Path.Combine(_dir, "LiveMapRelay.toml");
            File.WriteAllText(config, Config().Replace($"APIKeys = \"{Key}\"", "APIKeys = \"\"").Replace("Port = 0", "Port = 1"));
            var p = RelayProcess.Start(_dir, new[] { "--config", config, "--Listener.Port", "0" },
                new Dictionary<string, string> { ["ANAX_RELAY__Producers__APIKeys"] = Key });
            _processes.Add(p);
            Uri base_ = await p.WaitForListenAsync();
            Assert.That(base_.Port, Is.Not.EqualTo(1));
            var r = await Http.TryUpgradeAsync(Http.Producer(base_, Guid.NewGuid()), key: Key);
            Assert.That(r.Status, Is.EqualTo(101), "the key from the environment");
            r.Socket.Abort();
            p.Signal(2);
            Assert.That(await p.WaitForExitAsync(20000), Is.EqualTo(130), "SIGINT too");
        }

        [Test]
        public async Task MemoryStaysBoundedUnderManyNonReadingSubscribers()
        {
            if (!OperatingSystem.IsLinux()) { Assert.Ignore("reads /proc"); }
            // The flood's frames are about 170 KB/s to the reader, close to 75% of the default 256 KiB/s output budget: with that budget the relay
            // makes the reader coarser (by design, ADR 0046) whenever a 2 s window runs a little heavy, and "the reader keeps pace" would
            // then depend on timing. The budget here is far above the load, so the relay's per-subscriber pressure stays out of this test.
            var relay = Start(Config("OutputBytesPerSecond = 4194304\n\n[Feed]\nTileDotCap = 1000000\n\n[Control]\nMaxEntities = 4096"));
            Uri base_ = await relay.WaitForListenAsync();
            var http = new Uri(base_.ToString().Replace("ws://", "http://"));
            await using var producers = new Producers();
            var flood = producers.Start(base_, Guid.NewGuid(), 3000, 3000, Producers.World(63, 0, 3000, 0, 0), o => o.ApiKey = Key, key: Key);
            await using var reader = await TestSubscriber.ConnectAsync(base_);
            await reader.SubscribeAsync(1, 3000, 3000, 3000, 3000);
            // Warm-up: the region's window must be nearly full before the stalled subscribers join.
            bool warm = await Wait.For(() => reader.Region(3000, 3000)?.Stream.Live.Count > 2500, 15000);
            if (!warm)
            {
                // What the reader and the producer saw, so a failure on a hosted runner says where the objects stopped.
                var region = reader.Region(3000, 3000);
                string seen = region == null ? "no region"
                    : $"region level {region.Level}, status {region.Status}, discarded {region.Discarded}, {region.Stream.Live.Count} live";
                string violations;
                lock (reader.Gate)
                {
                    violations = string.Join("; ", reader.MessageViolations.Take(5).Select(v => v.Rule + ": " + v.Reason)
                        .Concat(reader.RegionViolations.Take(5).Select(r => $"({r.X},{r.Y}) {r.V.Rule}: {r.V.Reason}")));
                }
                Assert.Fail($"the window did not fill within 15 s: {seen}; reader {reader.Count} messages, ended {reader.Ended}, close {reader.CloseStatus}, "
                    + $"violations [{violations}]; producer {flood.MessagesSent} messages, {flood.FramesSent} frames, {flood.ActiveSessions} sessions, "
                    + $"{flood.Connections} connections, last close {flood.LastCloseCode}, last HTTP {flood.LastHttpStatus}, {Environment.ProcessorCount} processors\n{relay.Output}");
            }

            var stalled = new List<RawClient>();
            var subscribe = Wire.Encode(new SubscriberMessage { Subscribe = new Subscribe { Zoom = 1, TileXMin = 3000, TileXMax = 3000, TileYMin = 3000, TileYMax = 3000 } });
            for (int i = 0; i < 200; i++)
            {
                var raw = await RawClient.UpgradeAsync(http, "/" + Constants.SubscriberPath, RawClient.WebSocketHeaders(authorization: null), receiveBuffer: 4096);
                Assert.That(raw.Status, Is.EqualTo(101));
                await raw.SendBinaryAsync(subscribe);
                stalled.Add(raw); // never reads
            }

            try
            {
                await Task.Delay(3000);
                int before = reader.Count;
                ulong producedBefore = flood.Core.MessagesTaken;
                var samples = new List<long>();
                for (int i = 0; i < 20; i++)
                {
                    await Task.Delay(500);
                    samples.Add(relay.ResidentBytes());
                }

                long first = (long)samples.Take(10).Average(), second = (long)samples.Skip(10).Average();
                TestContext.Out.WriteLine($"relay resident memory: mean {first / 1048576} MiB over 3-8 s, {second / 1048576} MiB over 8-13 s, peak {samples.Max() / 1048576} MiB, with 200 stalled subscribers");
                // A per-subscriber queue grows linearly (megabytes per stalled subscriber per second); the relay holds one message in flight
                // each and the region's bounded window, so after warm-up the resident size levels off (GC sawtooth aside).
                Assert.That(second - first, Is.LessThan(150L * 1024 * 1024), "no growth proportional to time: nothing is queued");
                Assert.That(samples.Max(), Is.LessThan(1024L * 1024 * 1024));
                // The reader keeps pace with what the producer actually sent (the producer shares this machine's cores with the relay).
                int received = reader.Count - before;
                ulong produced = flood.Core.MessagesTaken - producedBefore;
                TestContext.Out.WriteLine($"reader {received} updates for {produced} producer messages");
                Assert.That(received, Is.GreaterThanOrEqualTo((int)(produced * 0.5)), "a reading subscriber is not held up" + Describe(reader, 3000, 3000));
                Assert.That(reader.Clean, Is.True, reader.Problems);
            }
            finally
            {
                foreach (var r in stalled) { r.Dispose(); }
            }
        }

        /// <summary>A relay child process with captured output.</summary>
        internal sealed class RelayProcess
        {
            private readonly Process _p;
            private readonly ConcurrentQueue<string> _lines = new ConcurrentQueue<string>();

            private RelayProcess(Process p) => _p = p;

            public string Output => string.Join("\n", _lines);

            [DllImport("libc", SetLastError = true)]
            private static extern int kill(int pid, int sig);

            public static RelayProcess Start(string workingDirectory, string[] args, IDictionary<string, string> env = null)
            {
                string dll = RelayDll();
                Assert.That(File.Exists(dll), Is.True, "relay build output not found: " + dll);
                string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
                if (string.IsNullOrEmpty(dotnet) || !File.Exists(dotnet)) { dotnet = "dotnet"; }
                var psi = new ProcessStartInfo(dotnet)
                {
                    WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                };
                psi.ArgumentList.Add(dll);
                foreach (var a in args) { psi.ArgumentList.Add(a); }
                foreach (var k in psi.Environment.Keys.Where(k => k.StartsWith("ANAX_RELAY", StringComparison.OrdinalIgnoreCase)).ToList()) { psi.Environment.Remove(k); }
                if (env != null) { foreach (var kv in env) { psi.Environment[kv.Key] = kv.Value; } }
                var p = new Process { StartInfo = psi };
                var r = new RelayProcess(p);
                p.OutputDataReceived += (_, e) => { if (e.Data != null) { r._lines.Enqueue(e.Data); } };
                p.ErrorDataReceived += (_, e) => { if (e.Data != null) { r._lines.Enqueue(e.Data); } };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                return r;
            }

            public async Task<Uri> WaitForListenAsync()
            {
                var rx = new Regex(@"listening on (http://[0-9.]+:[0-9]+/)");
                Assert.That(await Wait.For(() => _lines.Any(l => rx.IsMatch(l)) || _p.HasExited, 20000), Is.True, "relay did not start: " + Output);
                Assert.That(_p.HasExited, Is.False, "relay exited: " + Output);
                var m = rx.Match(_lines.First(l => rx.IsMatch(l)));
                return new Uri(m.Groups[1].Value.Replace("http://", "ws://"));
            }

            public void Signal(int sig) => kill(_p.Id, sig);

            public async Task<int?> WaitForExitAsync(int ms)
            {
                try
                {
                    await _p.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(ms));
                    _p.WaitForExit(); // flush the output
                    return _p.ExitCode;
                }
                catch (TimeoutException)
                {
                    return null;
                }
            }

            public long ResidentBytes()
            {
                foreach (var line in File.ReadLines($"/proc/{_p.Id}/status"))
                {
                    if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    {
                        return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
                    }
                }

                return 0;
            }

            public void Kill()
            {
                try { if (!_p.HasExited) { _p.Kill(entireProcessTree: true); _p.WaitForExit(5000); } } catch (Exception) { }
                _p.Dispose();
            }
        }
    }
}
