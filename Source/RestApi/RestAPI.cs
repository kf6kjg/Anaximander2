// RestAPI.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2016 Richard Curtice
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RestApi {
	/// <summary>Isolated Kestrel host and bounded, single-worker update scheduler.</summary>
	public sealed class RestAPI : IAsyncDisposable {
		private sealed record Work(Guid Id, ChangeInfo Changes, CancellationToken Aborted, TaskCompletionSource Completion);
		private readonly WebApplication _application;
		private readonly HostOptions _options;
		private readonly Handlers _handlers;
		private readonly byte[][] _keys;
		private readonly Channel<Work> _queue;
		private readonly CancellationTokenSource _shutdown = new();
		private readonly Task _worker;
		private readonly object _lifetime = new();
		private Task _dispose;
		private bool _started;
		private volatile bool _stopping;
        private volatile bool _ready, _initialized;
		private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(RestAPI));
		private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
			DefaultIgnoreCondition = JsonIgnoreCondition.Never,
			UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
			MaxDepth = 16,
			Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
		};

		public RestAPI(HostOptions options, Handlers handlers) {
			_options = options ?? throw new ArgumentNullException(nameof(options));
			_handlers = handlers ?? throw new ArgumentNullException(nameof(handlers));
			var keys = (options.ApiKeys ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct().ToArray();
			if (keys.Length == 0) throw new ArgumentException("Configure at least one nonblank API key before starting server mode.");
			if (options.Port < 0 || options.Port > 65535 || options.UpdateQueueCapacity < 1 || options.MaxRequestBodyBytes < 1)
				throw new ArgumentException("Invalid server port, queue capacity or request body limit.");
			if (string.IsNullOrWhiteSpace(options.Domain)) throw new ArgumentException("Domain is required.");
			if (options.AdvertisedBaseUri != null && (!options.AdvertisedBaseUri.IsAbsoluteUri ||
				(options.AdvertisedBaseUri.Scheme != "http" && options.AdvertisedBaseUri.Scheme != "https")))
				throw new ArgumentException("AdvertisedBaseUri must be an absolute HTTP(S) URI.");
			string listen = options.ListenAddress ?? options.Domain;
			var address = listen.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? IPAddress.Loopback
				: IPAddress.TryParse(listen, out var parsed) ? parsed
				: throw new ArgumentException("ListenAddress must be an IP address or localhost; use Domain/AdvertisedBaseUri for public DNS.");
			if (options.UseSsl && string.IsNullOrWhiteSpace(options.CertificatePath))
				throw new ArgumentException("UseSSL requires CertificatePath, or terminate TLS at a reverse proxy and configure AdvertisedBaseUri.");
			_keys = keys.Select(k => SHA256.HashData(Encoding.UTF8.GetBytes(k))).ToArray();
			var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = Array.Empty<string>(), ApplicationName = typeof(RestAPI).Assembly.FullName });
			builder.Configuration.Sources.Clear();
			builder.Logging.ClearProviders();
			builder.WebHost.ConfigureKestrel(server => {
				server.Limits.MaxRequestBodySize = options.MaxRequestBodyBytes;
				server.Listen(address, options.Port, endpoint => {
					if (options.UseSsl) endpoint.UseHttps(options.CertificatePath, options.CertificatePassword);
				});
			});
			_application = builder.Build();
			_queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(options.UpdateQueueCapacity) {
				SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false
			});
			_worker = ProcessUpdatesAsync();
			_application.MapGet("/health/live", () => Health(!_worker.IsCompleted));
            _application.MapGet("/health/ready", () => Health(_ready && !_stopping && !_worker.IsCompleted));
            _application.MapGet("/health/startup", () => Health(_initialized));
            _application.MapGet("/test", () => Results.Text("OK", "text/plain"));
			_application.MapGet("/maprules", (Delegate)((HttpContext context) => RulesAsync(context, Guid.Empty)));
			_application.MapGet("/maprules/{uuid}", (HttpContext context, string uuid) =>
				Guid.TryParse(uuid, out var id) ? RulesAsync(context, id) : Task.FromResult(Invalid()));
			_application.MapPost("/updateregion/{uuid}", UpdateAsync);
		}

		public Uri BoundUri => new(_application.Urls.Single());
		public Uri AdvertisedUri => _options.AdvertisedBaseUri ?? new UriBuilder(_options.UseSsl ? "https" : "http", _options.Domain, BoundUri.Port).Uri;
		public int PendingUpdates => _queue.Reader.Count;
		public CancellationToken ApplicationStopping => _application.Lifetime.ApplicationStopping;

		public async Task StartAsync(CancellationToken cancellationToken = default, bool ready = true) {
			lock (_lifetime) {
				if (_started || _dispose != null) throw new InvalidOperationException("Host may only be started once.");
				_started = true;
			}
			try { await _application.StartAsync(cancellationToken).ConfigureAwait(false); if (ready) MarkReady(); }
			catch { await DisposeAsync(); throw; }
		}

		public void MarkReady() { if (!_stopping) { _initialized = true; _ready = true; } }
        private static IResult Health(bool healthy) => Results.Json(new { status = healthy ? "Healthy" : "Unhealthy" }, statusCode: healthy ? 200 : 503);

        private bool Authorized(HttpContext context) {
			if (context.Request.Headers.Authorization.Count != 1) return false;
			string value = context.Request.Headers.Authorization[0];
			if (string.IsNullOrWhiteSpace(value)) return false;
			var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
			bool accepted = false;
			foreach (var key in _keys) accepted |= CryptographicOperations.FixedTimeEquals(hash, key);
			return accepted;
		}
		private static IResult Invalid() => Results.Json(new { error = "Invalid request." }, statusCode: 400);
		private static IResult Unavailable() => Results.Json(new { error = "Handler unavailable." }, statusCode: 502);
		private static IResult Failure() => Results.Json(new { error = "Server error." }, statusCode: 500);

		private async Task<IResult> RulesAsync(HttpContext context, Guid id) {
			if (!_ready || _stopping) return Results.StatusCode(503);
            if (_handlers.GetMapRules == null) return Unavailable();
			try {
				var result = await _handlers.GetMapRules(id, context.RequestAborted).ConfigureAwait(false);
				if (result == null) return Unavailable();
				return Results.Json(result, Json);
			}
			catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(499); }
			catch (Exception error) { Log.Error("Map rules failed: " + error.GetType().Name); return Failure(); }
		}

		private async Task<IResult> UpdateAsync(HttpContext context, string uuid) {
			if (!Guid.TryParse(uuid, out var id) || id == Guid.Empty) return Invalid();
			if (!Authorized(context)) return Results.StatusCode(403);
			if (_stopping || !_ready) return Results.StatusCode(503);
			if (_handlers.UpdateRegion == null) return Unavailable();
			bool force = false;
			if (context.Request.Query.TryGetValue("force", out var asked) && (asked.Count != 1 || !bool.TryParse(asked[0], out force))) return Invalid();
			ChangeInfo changes;
			try {
				if (context.Request.ContentLength > _options.MaxRequestBodyBytes) return Results.StatusCode(413);
				if (!context.Request.HasJsonContentType()) return Invalid();
				using var body = await JsonDocument.ParseAsync(context.Request.Body,
					new JsonDocumentOptions { MaxDepth = 16 }, context.RequestAborted).ConfigureAwait(false);
				if (body.RootElement.ValueKind != JsonValueKind.Object) return Invalid();
				var properties = body.RootElement.EnumerateObject().ToArray();
				if (properties.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != properties.Length) return Invalid();
				var property = properties.FirstOrDefault(p => p.Name.Equals("changes", StringComparison.OrdinalIgnoreCase));
				if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() is < 1 or > 64) return Invalid();
				var names = Enum.GetNames<ChangeCategory>();
				foreach (var value in property.Value.EnumerateArray())
					if (value.ValueKind != JsonValueKind.String || !names.Contains(value.GetString(), StringComparer.Ordinal)) return Invalid();
				changes = body.RootElement.Deserialize<ChangeInfo>(Json);
				if (changes?.Changes == null || changes.Changes.Count == 0 || changes.Changes.Any(c => !Enum.IsDefined(c))) return Invalid();
				changes.Changes = changes.Changes.Distinct().ToList();
				changes.Force = force;
			}
			catch (JsonException) { return Invalid(); }
			catch (BadHttpRequestException error) { return Results.StatusCode(error.StatusCode == 413 ? 413 : 400); }
			catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(499); }
			var work = new Work(id, changes, context.RequestAborted, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
			// Observe failures even if a disconnected client no longer awaits its result.
			_ = work.Completion.Task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
				TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
			if (!_queue.Writer.TryWrite(work)) {
				context.Response.Headers.RetryAfter = "1";
				return Results.StatusCode(_stopping ? 503 : 429);
			}
			try { await work.Completion.Task.WaitAsync(context.RequestAborted).ConfigureAwait(false); return Results.NoContent(); }
			catch (OperationCanceledException) { return Results.StatusCode(context.RequestAborted.IsCancellationRequested ? 499 : 503); }
			catch (Exception error) { Log.Error("Region update failed: " + error.GetType().Name); return Failure(); }
		}

		private async Task ProcessUpdatesAsync() {
			await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false)) {
				using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, work.Aborted);
				try {
					cancellation.Token.ThrowIfCancellationRequested();
					await _handlers.UpdateRegion(work.Id, work.Changes, cancellation.Token).ConfigureAwait(false);
					cancellation.Token.ThrowIfCancellationRequested();
					work.Completion.TrySetResult();
				}
				catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { work.Completion.TrySetCanceled(cancellation.Token); }
				catch (Exception error) { work.Completion.TrySetException(error); }
			}
		}

		public ValueTask DisposeAsync() {
			lock (_lifetime) return new ValueTask(_dispose ??= StopCoreAsync());
		}
		private async Task StopCoreAsync() {
			_stopping = true; _ready = false; _queue.Writer.TryComplete();
			try { _shutdown.Cancel(); } catch (AggregateException) { Log.Error("Update cancellation callback failed."); }
			await _worker.ConfigureAwait(false); // Never release renderer ownership while an accepted callback still runs.
			using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await _application.StopAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { Log.Warn("Listener shutdown exceeded 30 seconds after updates drained."); }
			finally { await _application.DisposeAsync().ConfigureAwait(false); _shutdown.Dispose(); }
		}
	}
}
