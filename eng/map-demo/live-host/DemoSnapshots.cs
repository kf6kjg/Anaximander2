using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using LibreMetaverse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal sealed class DemoSnapshots : IAsyncDisposable
{
    private readonly WebApplication _app;
    // A box part: center offset from the root, size and tint. The root (first) part sits at the origin, which is the pivot.
    private sealed record Part(double X, double Y, double Z, double ScaleX, double ScaleY, double ScaleZ, int Red, int Green, int Blue);

    // The built-in blank texture: white, tinted by the face colour, as a real prim would be drawn.
    private static readonly UUID BlankTexture = new("5748decc-f629-461c-9a36-a35a221fe21f");

    // One prim row in the root's frame, with the meaning of the database columns (ADR 0056).
    private static object Row(int linkNumber, Part part)
    {
        var entry = new Primitive.TextureEntry(BlankTexture);
        entry.DefaultTexture.RGBA = new Color4(part.Red / 255f, part.Green / 255f, part.Blue / 255f, 1f);
        return new
        {
            linkNumber,
            position = new[] { (float)part.X, (float)part.Y, (float)part.Z },
            rotation = new[] { 0f, 0f, 0f, 1f },
            scale = new[] { (float)part.ScaleX, (float)part.ScaleY, (float)part.ScaleZ },
            shape = new { pCode = 9, pathCurve = 16, profileCurve = 1, pathScaleX = 100, pathScaleY = 100 },
            textureEntry = entry.GetBytes(),
        };
    }

    private readonly ConcurrentDictionary<(uint, uint, string, string), object[]> _snapshots = new();
    internal DemoSnapshots(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Snapshot key required");
        var expected = Encoding.UTF8.GetBytes("Bearer " + key);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.MapGet("/internal/sprites/snapshot", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()), expected))
                return Results.Unauthorized();
            var query = context.Request.Query;
            if (!uint.TryParse(query["gridX"], out var x) || !uint.TryParse(query["gridY"], out var y)
                || !_snapshots.TryGetValue((x, y, query["linkset"].ToString(), query["revision"].ToString()), out var parts))
                return Results.NotFound();
            return Results.Json(new { parts });
        });
    }

    public string Url => _app.Urls.Single().TrimEnd('/') + "/internal/sprites/snapshot";
    public Task StartAsync(CancellationToken token) => _app.StartAsync(token);
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    public void Add(uint x, uint y, SyntheticObject obj, bool truck)
    {
        var parts = new List<Part>();
        if (truck)
        {
            // The root is a seat hidden inside the body, so the pivot is off the body's centre.
            parts.Add(new(0, 0, 0, .5, .5, .5, 32, 84, 190));
            parts.Add(new(.75, 1, 0, 6, 12, 2, 32, 84, 190));
            foreach (double wheelX in new[] { -2.75, 4.25 })
            foreach (double wheelY in new[] { -3d, 5d })
                parts.Add(new(wheelX, wheelY, 0, 1, 2, 1, 28, 30, 36));
            parts.Add(new(.75, 4, 1.4, 4, 3, 1, 245, 185, 45));
        }
        else
        {
            parts.Add(new(0, 0, 0, 5, 8, 1, 184, 80, 42));
            parts.Add(new(-1, 2, 1, 2, 3, 2, 90, 208, 164));
        }
        var a = obj.Appearance;
        a.Linkset = Guid.NewGuid().ToString("N");
        a.Revision = "1";
        a.RootYaw = 0;
        a.FootprintWidthCm = (uint)Math.Ceiling(100 * (parts.Max(p => p.X + p.ScaleX / 2) - parts.Min(p => p.X - p.ScaleX / 2)));
        a.FootprintHeightCm = (uint)Math.Ceiling(100 * (parts.Max(p => p.Y + p.ScaleY / 2) - parts.Min(p => p.Y - p.ScaleY / 2)));
        _snapshots[(x, y, a.Linkset, a.Revision)] = parts.Select((part, index) => Row(index + 1, part)).ToArray();
    }
}
