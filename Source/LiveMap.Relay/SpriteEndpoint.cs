using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;

namespace Anaximander.LiveMap.Relay;

internal sealed record SpriteKey(Guid RegionId, uint GridX, uint GridY, string Linkset, string Revision);

internal sealed class SpriteEndpoint : IDisposable
{
    private const int CacheBytes = 16 * 1024 * 1024;
    private static readonly string[] Headers = { "X-Anax-Width-M", "X-Anax-Height-M", "X-Anax-Pivot-X", "X-Anax-Pivot-Y" };
    private sealed record Result(int Status, byte[] Bytes = null, string[] Metadata = null);
    private readonly RelayCore _core;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = CacheBytes });
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 };
    private readonly Dictionary<SpriteKey, Task<Result>> _pending = new();

    public SpriteEndpoint(RelayCore core) => _core = core;

    private SpriteKey Resolve(string reference)
    {
        if (reference.Length != 32 || !reference.All(Uri.IsHexDigit)) return null;
        foreach (var hub in _core.Registry.Published)
            if (hub.ResolveSprite(reference) is SpriteKey key) return key;
        return null;
    }

    internal async Task ServeAsync(HttpContext context, string reference)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        var origin = context.Request.Headers.Origin.ToString();
        // The demonstration's page is on another loopback port; a deployment would need its own origin policy (ADR 0056).
        if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme is "http" or "https"
            && origin == uri.GetLeftPart(UriPartial.Authority))
        {
            response.Headers.AccessControlAllowOrigin = origin;
            response.Headers.AccessControlExposeHeaders = string.Join(", ", Headers.Append("Retry-After"));
            response.Headers.Vary = "Origin";
        }

        var key = Resolve(reference);
        if (key == null) { response.StatusCode = 404; return; }
        Task<Result> task;
        lock (_pending)
        {
            if (_cache.TryGetValue(key, out Result cached)) task = Task.FromResult(cached);
            else if (!_pending.TryGetValue(key, out task))
            {
                if (_pending.Count >= 4) task = Task.FromResult(new Result(429));
                else
                {
                    task = RenderAsync(key);
                    _pending.Add(key, task);
                    _ = FinishAsync(key, task);
                }
            }
        }

        var result = await task.WaitAsync(context.RequestAborted);
        response.StatusCode = Resolve(reference) == key ? result.Status : 404;
        if (response.StatusCode is 429 or 202) response.Headers.RetryAfter = response.StatusCode == 429 ? "10" : "1";
        if (response.StatusCode != 200) return;
        response.ContentType = "image/png";
        for (int i = 0; i < Headers.Length; i++) response.Headers[Headers[i]] = result.Metadata[i];
        await response.Body.WriteAsync(result.Bytes, context.RequestAborted);
    }

    private async Task FinishAsync(SpriteKey key, Task<Result> task)
    {
        Result result = null;
        try { result = await task.ConfigureAwait(false); }
        finally
        {
            // Whatever the outcome, the key must leave the pending set, or it and its slot stay taken until restart.
            lock (_pending)
            {
                if (result?.Status == 200) _cache.Set(key, result, new MemoryCacheEntryOptions().SetSize(result.Bytes.Length + 512));
                _pending.Remove(key);
            }
        }
    }

    private async Task<Result> RenderAsync(SpriteKey key)
    {
        try
        {
            Uri url = _core.Options.SpriteRenderUrl?.Invoke();
            if (url == null) return new Result(202);
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(new { key.GridX, key.GridY, key.Linkset, key.Revision }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _core.Options.SpriteRenderKey);
            using var response = await _http.SendAsync(request);
            if ((int)response.StatusCode is 202 or 429) return new Result((int)response.StatusCode);
            if ((int)response.StatusCode != 200 || response.Content.Headers.ContentType?.MediaType != "image/png") return new Result(404);
            var metadata = new string[4];
            for (int i = 0; i < Headers.Length; i++)
            {
                if (!response.Headers.TryGetValues(Headers[i], out var values)) return new Result(404);
                string value = values.FirstOrDefault();
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) || !double.IsFinite(n)
                    || (i < 2 ? n <= 0 : n < 0 || n > 1)) return new Result(404);
                metadata[i] = value;
            }
            var bytes = await response.Content.ReadAsByteArrayAsync();
            return bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? new Result(200, bytes, metadata) : new Result(404);
        }
        catch (HttpRequestException) { return new Result(202); }
        catch (OperationCanceledException) { return new Result(202); }
        // Every viewer of this sprite awaits the one task: answer them with the marker fallback instead of a fault.
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new Result(404); }
    }

    public void Dispose()
    {
        _http.Dispose();
        _cache.Dispose();
    }
}
