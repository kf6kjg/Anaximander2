using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>The demonstration's sprite route on the live web server (ADR 0056).</summary>
    [TestFixture]
    public class SpriteEndpointTests
    {
        private static readonly byte[] Png = { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0 };

        /// <summary>A stand-in for the private Anax renderer whose answer a test chooses.</summary>
        private sealed class FakeRenderer : IAsyncDisposable
        {
            private readonly WebApplication _app;
            public volatile bool Valid;
            public int Calls;

            public FakeRenderer()
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
                _app = builder.Build();
                _app.MapPost("/render", async (HttpContext context) =>
                {
                    Interlocked.Increment(ref Calls);
                    if (!Valid) { context.Response.ContentType = "text/plain"; await context.Response.WriteAsync("not a sprite"); return; }
                    foreach (var name in new[] { "X-Anax-Width-M", "X-Anax-Height-M" }) context.Response.Headers[name] = "8";
                    foreach (var name in new[] { "X-Anax-Pivot-X", "X-Anax-Pivot-Y" }) context.Response.Headers[name] = "0.5";
                    context.Response.ContentType = "image/png";
                    await context.Response.Body.WriteAsync(Png);
                });
            }

            public async Task<Uri> StartAsync() { await _app.StartAsync(); return new Uri(_app.Urls.Single().TrimEnd('/') + "/render"); }
            public ValueTask DisposeAsync() => _app.DisposeAsync();
        }

        private static Frame Vehicle() => new Frame
        {
            Kind = FrameKind.Snapshot, TMs = 0, Epoch = 1,
            States = new List<EntityState>
            {
                new EntityState
                {
                    Index = 1, Op = Op.Added, Kind = EntityKind.Vehicle, Linkset = "truck", Revision = "1",
                    FootprintWidthCm = 800, FootprintHeightCm = 1200,
                },
            },
            Motion = MotionBlob.Write(new List<MotionRecord> { HandProducer.Rec(1, 128 * 256) }, Layout.Full),
            Orientation = OrientationBlob.Write(new List<OrientationRecord> { new OrientationRecord(1, Orientation.Identity) }),
        };

        private static async Task<string> PublishedReference(TestRelay relay)
        {
            string reference = null;
            Assert.That(await Wait.For(() =>
            {
                foreach (var hub in relay.Core.Registry.Published)
                    lock (hub.Gate) { reference = hub.Live.Values.Select(e => e.State.SpriteReference).FirstOrDefault(r => r != null); }
                return reference != null;
            }), Is.True, "the relay publishes a sprite reference for the vehicle");
            return reference;
        }

        [Test]
        public async Task ARelayWithoutARendererHasNoSpriteRoute()
        {
            await using var relay = await TestRelay.StartAsync();
            using var http = new HttpClient();
            using var response = await http.GetAsync(new Uri(relay.Http, "live/v1/sprites/" + new string('a', 32)));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(response.Headers.CacheControl?.NoStore, Is.Not.True, "the route's own answer would carry no-store");
        }

        [Test]
        public async Task AFailedRenderReleasesItsPendingSlot()
        {
            await using var renderer = new FakeRenderer();
            var url = await renderer.StartAsync();
            bool fault = true;
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o =>
            {
                o.SpriteRenderUrl = () => Volatile.Read(ref fault) ? throw new InvalidOperationException("renderer lookup failed") : url;
                o.SpriteRenderKey = "render-key";
                return o;
            }));
            await using var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 140, 140, features: 1);
            await p.Data(DefaultLadder.Level(1), Vehicle());
            string reference = await PublishedReference(relay);
            var sprite = new Uri(relay.Http, "live/v1/sprites/" + reference);
            using var http = new HttpClient();

            // An unexpected fault answers with the marker fallback, and the next request renders again instead of joining a stuck task.
            using (var faulted = await http.GetAsync(sprite)) Assert.That(faulted.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Volatile.Write(ref fault, false);
            using (var invalid = await http.GetAsync(sprite)) Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(renderer.Calls, Is.EqualTo(1));
            renderer.Valid = true;
            using var valid = await http.GetAsync(sprite);
            Assert.That(valid.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(valid.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"));
            Assert.That(valid.Headers.CacheControl?.NoStore, Is.True);
            Assert.That(valid.Headers.GetValues("X-Anax-Pivot-X").Single(), Is.EqualTo("0.5"));
            Assert.That(await valid.Content.ReadAsByteArrayAsync(), Is.EqualTo(Png));
            Assert.That(renderer.Calls, Is.EqualTo(2));
        }

        private static Frame Turn(ulong t, uint code) => new Frame
        {
            Kind = FrameKind.Delta, TMs = t, Epoch = 1,
            Orientation = OrientationBlob.Write(new List<OrientationRecord> { new OrientationRecord(1, code) }),
        };

        private static uint Quarter() => Orientation.Encode(0, 0, (float)Math.Sin(Math.PI / 4), (float)Math.Cos(Math.PI / 4));

        [Test]
        public async Task OrientationTravelsWithTheSpriteReferenceAndNeverTheLinkset()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o =>
            {
                o.SpriteRenderUrl = () => new Uri("http://127.0.0.1:1/render");
                o.SpriteRenderKey = "render-key";
                return o;
            }));
            await using var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 140, 140, features: 1);
            var effective = DefaultLadder.Level(1);
            await p.Data(effective, Vehicle());
            await using var s = await TestSubscriber.ConnectAsync(relay.Base);
            await s.SubscribeAsync(1, 140, 140, 140, 140, features: 1);
            Assert.That(await Wait.For(() => s.Region(140, 140)?.Stream.HasFrame == true), Is.True);

            uint turned = Quarter();
            await p.Data(effective, Turn(effective.FrameIntervalMs, turned));
            Assert.That(await Wait.For(() => s.Region(140, 140)?.Stream.Live.Values.Any(e => e.Orientation == turned) == true), Is.True, s.Problems);
            var live = s.Region(140, 140).Stream.Live.Values.Single();
            Assert.That(live.State.SpriteReference, Is.Not.Null.And.Not.Empty);
            Assert.That(live.State.Linkset, Is.Null, "the linkset is private to the relay");
            Assert.That(live.State.Revision, Is.Null);
            Assert.That(s.Problems, Is.Empty);
            lock (s.Gate)
            {
                Assert.That(s.Messages.SelectMany(m => m.Regions).SelectMany(r => r.Frames).Any(f => f.Orientation != null), Is.True);
            }
        }

        [Test]
        public async Task ASubscriberWithoutTheSpriteFeatureGetsNoOrientation()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o =>
            {
                o.SpriteRenderUrl = () => new Uri("http://127.0.0.1:1/render");
                o.SpriteRenderKey = "render-key";
                return o;
            }));
            await using var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 140, 140, features: 1);
            var effective = DefaultLadder.Level(1);
            await p.Data(effective, Vehicle());
            await using var s = await TestSubscriber.ConnectAsync(relay.Base);
            await s.SubscribeAsync(1, 140, 140, 140, 140);
            Assert.That(await Wait.For(() => s.Region(140, 140)?.Stream.HasFrame == true), Is.True);
            await p.Data(effective, Turn(effective.FrameIntervalMs, Quarter()), HandProducer.Move(2UL * effective.FrameIntervalMs, 1, 1, 130 * 256));
            Assert.That(await Wait.For(() => s.Region(140, 140)?.Stream.Live.Values.Any(e => e.Record.X == 130 * 256) == true), Is.True, s.Problems);
            Assert.That(s.Problems, Is.Empty);
            lock (s.Gate)
            {
                Assert.That(s.Messages.SelectMany(m => m.Regions).SelectMany(r => r.Frames).All(f => f.Orientation == null), Is.True);
            }
            Assert.That(s.Region(140, 140).Stream.Live.Values.Single().State.SpriteReference, Is.Null);
        }

        [Test]
        public async Task AnOrientationForAnAvatarClosesTheProducer()
        {
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o =>
            {
                o.SpriteRenderUrl = () => new Uri("http://127.0.0.1:1/render");
                o.SpriteRenderKey = "render-key";
                return o;
            }));
            await using var p = await HandProducer.Open(relay.Base, Guid.NewGuid(), 140, 140, features: 1);
            var snapshot = HandProducer.Snapshot(0, 1, 1);
            snapshot.Orientation = OrientationBlob.Write(new List<OrientationRecord> { new OrientationRecord(1, Orientation.Identity) });
            await p.Data(DefaultLadder.Level(1), snapshot);
            Assert.That(await Wait.For(() => p.CloseStatus != null), Is.True, "the producer is closed for orienting an avatar");
        }

        [Test]
        public void ARendererNeedsItsOwnCredential()
        {
            var options = TestRelay.Options(o => { o.SpriteRenderUrl = () => new Uri("http://127.0.0.1:1/render"); return o; });
            Assert.Throws<ArgumentException>(() => new RelayHost(options, _ => { }));
        }
    }
}
