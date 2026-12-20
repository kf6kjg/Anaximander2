using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap;
using Anaximander.LiveMap.Relay;
using Anaximander.LiveMap.StandIn;
using Anaximander.LiveMap.Visibility;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
        {
            signal.Cancel = true;
            stop.Cancel();
        });

        try
        {
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var relaySettings = new RelaySettings();
            relaySettings.Listener.Port = 0;
            relaySettings.Producers.APIKeys = key;
            bool sprites = args.Contains("--sprites");
            var options = RelayOptions.FromSettings(relaySettings);
            Uri renderUrl = null;
            await using var snapshots = sprites ? new DemoSnapshots(Environment.GetEnvironmentVariable("ANAX_DEMO_SPRITE_SNAPSHOT_KEY")) : null;
            if (sprites)
            {
                await snapshots.StartAsync(stop.Token);
                options.SpriteRenderUrl = () => Volatile.Read(ref renderUrl);
                options.SpriteRenderKey = Environment.GetEnvironmentVariable("ANAX_DEMO_SPRITE_RENDER_KEY");
                if (string.IsNullOrWhiteSpace(options.SpriteRenderKey)) throw new ArgumentException("Render key required");
            }
            await using var relay = new RelayHost(options, _ => { });
            await relay.StartAsync(stop.Token);

            var producers = args.Where(arg => arg != "--sprites").Select((coordinate, index) =>
            {
                var parts = coordinate.Split(',');
                uint x = uint.Parse(parts[0], CultureInfo.InvariantCulture);
                uint y = uint.Parse(parts[1], CultureInfo.InvariantCulture);
                return new StandInProducer(new StandInOptions
                {
                    ApiKey = key,
                    RelayBaseUri = relay.LiveBaseUri,
                    GridX = x,
                    GridY = y,
                    Software = "demo-stand-in/1",
                    EnableSprites = sprites,
                    World = Scene(index, x, y, snapshots),
                }).RunAsync(stop.Token);
            }).ToArray();

            try
            {
                var subscriberUrl = new Uri(relay.LiveBaseUri, Constants.SubscriberPath).AbsoluteUri;
                if (sprites)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { subscriberUrl, snapshotUrl = snapshots.Url }));
                    var line = await Task.Run(Console.ReadLine).WaitAsync(stop.Token);
                    if (line == null) return 0;
                    var url = new Uri(line, UriKind.Absolute);
                    if (url.Scheme != "http" || !url.IsLoopback) throw new ArgumentException("Expected loopback render URL");
                    Volatile.Write(ref renderUrl, url);
                }
                else Console.WriteLine(subscriberUrl);
                // Losing the launcher's pipe also stops the relay and producers.
                await Task.Run(Console.ReadLine).WaitAsync(stop.Token);
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(producers);
            }
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Synthetic live map failed ({error.GetType().Name}).");
            return 1;
        }
    }

    private static SyntheticWorld Scene(int index, uint x, uint y, DemoSnapshots snapshots)
    {
        var world = new SyntheticWorld(index + 1);
        var avatar = world.AddAvatar(32, 192);
        avatar.Appearance.AvatarRole = AvatarRole.Person;
        var bot = world.AddAvatar(144, 192);
        bot.Appearance.AvatarRole = AvatarRole.Bot;
        var vehicle = world.AddVehicle(192, 128, 25, sizeClass: 6);
        var objectInMotion = world.AddPhysical(176, 80, 25, sizeClass: 5);
        if (snapshots != null)
        {
            snapshots.Add(x, y, vehicle, true);
            snapshots.Add(x, y, objectInMotion, false);
            var parked = world.AddVehicle(96, 96, 25, sizeClass: 6);
            parked.Moving = false;
            snapshots.Add(x, y, parked, true);
            // A seated opted-out resident suppresses this entire linkset in producer visibility filtering.
            var hidden = world.AddVehicle(84, 84, 25);
            hidden.Moving = false;
            hidden.Seated.Add(new SyntheticObject { UserOptOut = UserFlag.On });
            hidden.Appearance = parked.Appearance.Clone();
            hidden.Appearance.Linkset = Guid.NewGuid().ToString("N");
        }
        vehicle.Moving = false;
        objectInMotion.Moving = false;
        var elapsed = 0L;
        world.AfterStep = (_, dt) =>
        {
            elapsed += dt;
            var angle = elapsed * (Math.Tau / 8000);
            avatar.X = 64 + 32 * (float)Math.Cos(angle);
            avatar.Y = 192 + 24 * (float)Math.Sin(angle);
            avatar.UserOptOut = elapsed / 8000 % 2 == 0 ? UserFlag.Off : UserFlag.On;
            bot.X = 144 + 16 * (float)Math.Sin(angle);
            bot.Y = 192 + 24 * (float)Math.Cos(angle);
            vehicle.X = 128 + 64 * (float)Math.Cos(angle / 2);
            vehicle.Y = 128 + 16 * (float)Math.Sin(angle / 2);
            // One clockwise turn in 16 s (the picture turns with the heading), the vehicle rocking nose and side as it goes.
            if (snapshots != null) vehicle.Rotation = SyntheticWorld.FromEuler(-Math.Tau * elapsed / 16000, 0.2 * Math.Sin(elapsed * Math.Tau / 7000), 0.3 * Math.Sin(elapsed * Math.Tau / 5000));
            vehicle.Vx = -64 * (float)(Math.Tau / 16 * Math.Sin(angle / 2));
            vehicle.Vy = 16 * (float)(Math.Tau / 16 * Math.Cos(angle / 2));
            objectInMotion.X = 176 + 16 * (float)Math.Sin(angle);
            objectInMotion.Y = 64 + 16 * (float)Math.Cos(angle);
            objectInMotion.Vx = 16 * (float)(Math.Tau / 8 * Math.Cos(angle));
            if (snapshots != null)
            {
                objectInMotion.X = 176;
                objectInMotion.Vx = 0;
            }
            objectInMotion.Vy = -16 * (float)(Math.Tau / 8 * Math.Sin(angle));
        };
        return world;
    }
}
