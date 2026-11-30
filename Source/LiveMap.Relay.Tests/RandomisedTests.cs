using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using Anaximander.LiveMap.Visibility;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>
    /// Randomised scenarios: a stand-in producer driven through every level of the control ladder (batching, coarse layout, slower frames,
    /// fewer kinds, aggregates, pause and back) while its entities move, hide, opt out and leave, watched by subscribers at different zooms,
    /// with and without a kinds filter, one of them stalling now and then. Every relay message must satisfy the specification's subscriber
    /// model, and the producer must never be closed by the relay.
    /// </summary>
    [TestFixture]
    public class RandomisedTests
    {
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public async Task LadderAndChurnKeepEveryStreamValid(int seed)
        {
            var rng = new Random(seed);
            await using var relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, MaxSubscribersPerAddress = 100, TileDotCap = 30 + seed * 5, AdaptiveQuality = false,
            }));
            await using var producers = new Producers();
            var world = Producers.World(100 + seed, 6, 8, 4, 3);
            var region = Guid.NewGuid();
            var p = producers.Start(relay.Base, region, 1000, 1000, world);
            var subs = new List<TestSubscriber>
            {
                await TestSubscriber.ConnectAsync(relay.Base),
                await TestSubscriber.ConnectAsync(relay.Base, receiveBuffer: 2048),
                await TestSubscriber.ConnectAsync(relay.Base),
                await TestSubscriber.ConnectAsync(relay.Base),
            };
            try
            {
                await subs[0].SubscribeAsync(1, 1000, 1000, 1000, 1000);
                await subs[1].SubscribeAsync(1, 1000, 1000, 1000, 1000);
                await subs[2].SubscribeAsync(3, 1000, 1000, 1000, 1000);
                await subs[3].SubscribeAsync(1, 1000, 1000, 1000, 1000, 6);
                Assert.That(await Wait.For(() => p.ActiveSessions == 1 && relay.Core.Registry.CurrentSession(region) != null), Is.True);
                var session = relay.Core.Registry.CurrentSession(region);
                uint seq = 1;
                var subscribes = new List<long>();
                var levels = new[] { 1, 2, 0, 3, 4, 0, 5, 0, 6, 0, 2, 6, 5, 1, 0 };
                foreach (int level in levels)
                {
                    var c = DefaultLadder.DefaultControl(++seq);
                    c.Params = DefaultLadder.Level(level, kinds: level == 4 ? 7u : 15u);
                    Assert.That(await session.SendControlAsync(c), Is.True);
                    for (int step = 0; step < 6; step++)
                    {
                        await Task.Delay(60 + rng.Next(120));
                        var o = world.Objects[rng.Next(world.Objects.Count)];
                        switch (rng.Next(6))
                        {
                            case 0: o.Visible = !o.Visible; break;
                            case 1: o.UserOptOut = o.UserOptOut == UserFlag.Off ? UserFlag.On : UserFlag.Off; break;
                            case 2:
                                world.OptOuts = rng.Next(2) == 0 ? Sample.OpenWorld() : new OptOutWorld
                                {
                                    Region = OptOut.None,
                                    Parcels = { new ParcelInfo { Id = "west", X0 = 0, Y0 = 0, X1 = 31, Y1 = 63, OptOut = OptOut.Avatars }, new ParcelInfo { Id = "east", X0 = 32, Y0 = 0, X1 = 63, Y1 = 63 } },
                                };
                                break;
                            case 3:
                                if (rng.Next(2) == 0) { subs[1].Pause(); } else { subs[1].Resume(); }
                                break;
                            case 4:
                            {
                                uint z = (uint)(1 + rng.Next(8));
                                long now = Environment.TickCount64;
                                subscribes.RemoveAll(t => now - t > 1100);
                                if (subscribes.Count >= 3) { break; } // stay within 4 Subscribe per second
                                subscribes.Add(now);
                                Assert.That(subs[2].Ended, Is.False, $"closed {subs[2].CloseStatus}: {subs[2].Problems} | {string.Join(" / ", relay.Logs.Lines.Where(l => l.Contains("LiveMap.Relay")))}");
                                await subs[2].SubscribeAsync(z, Align(1000, z), Align(1000, z), Align(1000, z), Align(1000, z));
                                break;
                            }
                            default:
                                break;
                        }
                    }
                }

                subs[1].Resume();
                await Task.Delay(1500);
                Assert.That(relay.Core.Registry.CurrentSession(region), Is.SameAs(session), "the relay never closed the producer: " + relay.Logs.All);
                Assert.That(p.Connections, Is.EqualTo(1));
                foreach (var s in subs)
                {
                    Assert.That(s.Clean, Is.True, s.Problems);
                    Assert.That(s.Count, Is.GreaterThan(5));
                    lock (s.Gate)
                    {
                        Assert.That(s.Messages.SelectMany(m => m.Regions).SelectMany(u => u.Frames).SelectMany(f => f.States).Any(st => st.Op == Op.Hidden), Is.False);
                    }
                }
            }
            finally
            {
                foreach (var s in subs) { await s.DisposeAsync(); }
            }
        }

        private static uint Align(uint v, uint zoom) => v / (1u << (int)(zoom - 1)) * (1u << (int)(zoom - 1));
    }
}
