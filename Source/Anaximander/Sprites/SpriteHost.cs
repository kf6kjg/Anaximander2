using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Anaximander.Sprites;

internal sealed class SpriteHost : IAsyncDisposable {
    private readonly WebApplication _app;
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly SpriteScheduler _scheduler = new(TimeProvider.System);
    private readonly CancellationTokenSource _stop;
    private readonly OBBRenderer _renderer;
    private readonly int _pixels;
    private readonly Func<uint, uint, CancellationToken, Task<EnvironmentFrame>> _environment;
    private readonly Uri _source;
    private readonly byte[] _key;
    private readonly Func<bool> _tileBusy;
    private Task _worker;
    /// <summary>How a snapshot's JSON is read: web names, numbers as numbers, and no member the contract does not name (docs/live-map/appearance-snapshot.md).</summary>
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
        MaxDepth = 8, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true,
        NumberHandling = JsonNumberHandling.Strict
    };

    private SpriteHost(int pixels, OBBRenderer renderer, Func<uint, uint, CancellationToken, Task<EnvironmentFrame>> environment, Func<bool> tileBusy,
            CancellationToken stop) {
        string Required(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value :
            throw new ArgumentException($"Missing {variable}.");
        _source = new Uri(Required("ANAX_DEMO_SPRITE_SNAPSHOT_URL"), UriKind.Absolute);
        if (_source.Scheme is not ("http" or "https") || _source.UserInfo.Length != 0 ||
            _source.Query.Length != 0 || _source.Fragment.Length != 0) throw new ArgumentException("Invalid sprite snapshot endpoint.");
        string renderKey = Required("ANAX_DEMO_SPRITE_RENDER_KEY"), snapshotKey = Required("ANAX_DEMO_SPRITE_SNAPSHOT_KEY");
        if (renderKey == snapshotKey) throw new ArgumentException("Sprite renderer and snapshot reader require separate credentials.");
        _key = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + renderKey));
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", snapshotKey);
        int port = int.Parse(Environment.GetEnvironmentVariable("ANAX_DEMO_SPRITE_PORT") ?? "0", CultureInfo.InvariantCulture);
        if (port is < 0 or > 65535 || pixels < 1) throw new ArgumentException("Invalid sprite listener port or tile density.");
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _pixels = pixels;
        _environment = environment;
        _tileBusy = tileBusy;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => {
            k.Limits.MaxRequestBodySize = 2048;
            k.Limits.MaxConcurrentConnections = 32;
            k.Listen(IPAddress.Loopback, port);
        });
        _app = builder.Build();
        _app.MapPost("/internal/sprites/render", RespondAsync);
    }

    /// <param name="pixels">The region tile's width in pixels.</param>
    /// <param name="renderer">The tile renderer: sprites are drawn by its own per-prim path (ADR 0056).</param>
    /// <param name="environment">The resolved environment of the region at a grid position, or null for none (ADR 0057).</param>
    internal static async Task<SpriteHost> StartAsync(int pixels, OBBRenderer renderer, Func<uint, uint, CancellationToken, Task<EnvironmentFrame>> environment,
            Func<bool> tileBusy, CancellationToken stop) {
        var host = new SpriteHost(pixels, renderer, environment, tileBusy, stop);
        try {
            await host._app.StartAsync(stop);
            host._worker = host.WorkAsync();
            Console.WriteLine("ANAX_SPRITE_ENDPOINT=" + host._app.Urls.Single() + "/internal/sprites/render");
            return host;
        } catch { await host.DisposeAsync(); throw; }
    }

    private async Task RespondAsync(HttpContext context) {
        if (!CryptographicOperations.FixedTimeEquals(_key, SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString())))) {
            context.Response.StatusCode = 401;
            return;
        }
        SpriteRequest key;
        try { key = await JsonSerializer.DeserializeAsync<SpriteRequest>(context.Request.Body, Json, context.RequestAborted); }
        catch (JsonException) { context.Response.StatusCode = 422; return; }
        if (key?.Linkset is not { Length: > 0 and <= 128 } || key.Revision is not { Length: > 0 and <= 128 } ||
            key.Linkset.Any(char.IsControl) || key.Revision.Any(char.IsControl)) { context.Response.StatusCode = 422; return; }
        var result = _scheduler.Request(key);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = result.Status;
        if (result.Retry != 0) context.Response.Headers.RetryAfter = result.Retry.ToString(CultureInfo.InvariantCulture);
        if (result.Image is not { } image) return;
        void Header(string name, double value) => context.Response.Headers[name] = value.ToString("R", CultureInfo.InvariantCulture);
        Header("X-Anax-Width-M", image.WidthM); Header("X-Anax-Height-M", image.HeightM);
        Header("X-Anax-Pivot-X", image.PivotX); Header("X-Anax-Pivot-Y", image.PivotY);
        context.Response.ContentType = "image/png";
        await context.Response.Body.WriteAsync(image.Png, context.RequestAborted);
    }

    private async Task WorkAsync() {
        var stop = _stop.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        while (await timer.WaitForNextTickAsync(stop)) {
            if (_tileBusy?.Invoke() == true || _scheduler.Take() is not { } request) continue;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            SpriteResult result;
            try { result = await FetchAsync(request, deadline.Token); deadline.Token.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            // Only a rejection of the snapshot itself repeats for the same appearance; anything else may pass on a retry.
            catch (Exception ex) when (ex is InvalidDataException or JsonException) { result = new(422); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { result = new(SpriteResult.Transient); }
            _scheduler.Finish(request, result);
        }
    }

    private async Task<SpriteResult> FetchAsync(SpriteRequest key, CancellationToken ct) {
        string query = FormattableString.Invariant($"gridX={key.GridX}&gridY={key.GridY}&linkset={Uri.EscapeDataString(key.Linkset)}&revision={Uri.EscapeDataString(key.Revision)}");
        using var response = await _client.GetAsync(new UriBuilder(_source) { Query = query }.Uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return new(404);
        response.EnsureSuccessStatusCode();
        const int limit = 256 * 1024;
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException();
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(limit + 1);
        try {
            int size = await stream.ReadAtLeastAsync(bytes.AsMemory(0, limit + 1), limit + 1, false, ct);
            if (size > limit) throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
            var snapshot = JsonSerializer.Deserialize<SpriteSnapshot>(bytes.AsSpan(0, size), Json);
            if (snapshot == null) throw new InvalidDataException();
            var prims = snapshot.ToPrims();
            var environment = _environment == null ? null : await _environment(key.GridX, key.GridY, ct);
            return new(200, await _renderer.RenderSpriteAsync(prims, _pixels, environment, ct));
        } finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    public async ValueTask DisposeAsync() {
        _stop.Cancel();
        try { if (_worker != null) await _worker; }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _client.Dispose(); _stop.Dispose();
            Console.Error.WriteLine("ANAX_SPRITE_RENDER_STARTS=" + _scheduler.Starts.ToString(CultureInfo.InvariantCulture));
        }
    }
}
