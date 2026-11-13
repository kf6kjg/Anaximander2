using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chattel;
using InWorldz.Data.Assets.Stratus;

namespace Anaximander {
	/// <summary>Bounded LRU of immutable decoded colors, with one read/decode per in-flight ID.</summary>
	public sealed class TextureCache : IAsyncDisposable {
		private readonly object _gate = new object();
		private readonly Dictionary<Guid, (Texture Texture, LinkedListNode<Guid> Node)> _colors = new();
		private readonly LinkedList<Guid> _lru = new();
		private readonly Dictionary<Guid, Task<Texture>> _pending = new();
		private readonly CancellationTokenSource _stop = new();
		private readonly SemaphoreSlim _decoders;
		private readonly Func<Guid, CancellationToken, Task<StratusAsset>> _read;
		private readonly Action<StratusAsset> _persist;
		private readonly TimeSpan _readTimeout;
		private readonly int _capacity;
		private Task _disposal;

		public TextureCache(ChattelReader reader, IChattelLocalStorage storage = null,
				int capacity = 4096, TimeSpan? readTimeout = null, int maxDecoders = 4)
			: this((id, ct) => reader.GetAssetAsync(id, ChattelReader.CacheRule.SkipWrite, ct),
				capacity, readTimeout, maxDecoders, asset => {
					// Chattel's uncancellable shared read never writes. Persist only accepted results
					// in this tracked operation, and do not rewrite an existing immutable asset.
					if (storage != null && !storage.TryGetAsset(asset.Id, out _)) storage.StoreAsset(asset);
				}) { }

		internal TextureCache(Func<Guid, CancellationToken, Task<StratusAsset>> read,
				int capacity = 4096, TimeSpan? readTimeout = null, int maxDecoders = 4,
				Action<StratusAsset> persist = null) {
			if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
			if (maxDecoders < 1) throw new ArgumentOutOfRangeException(nameof(maxDecoders));
			_readTimeout = readTimeout ?? TimeSpan.FromSeconds(60);
			if (_readTimeout <= TimeSpan.Zero || _readTimeout.TotalMilliseconds > uint.MaxValue - 1)
				throw new ArgumentOutOfRangeException(nameof(readTimeout));
			_read = read; _persist = persist; _capacity = capacity;
			_decoders = new SemaphoreSlim(maxDecoders);
		}

		public int CachedCount { get { lock (_gate) return _colors.Count; } }
		public int PendingCount { get { lock (_gate) return _pending.Count; } }

		public async Task<Texture> GetAsync(Guid id, Color? fallback = null, CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			Task<Texture> operation;
			lock (_gate) {
				ObjectDisposedException.ThrowIf(_disposal != null, this);
				if (id == Guid.Empty) return new Texture(fallback);
				if (_colors.TryGetValue(id, out var cached)) {
					_lru.Remove(cached.Node); _lru.AddFirst(cached.Node);
					return cached.Texture;
				}
				if (!_pending.TryGetValue(id, out operation)) {
					// Start outside the caller's thread, including connector entry/local I/O.
					operation = Task.Run(() => LoadAsync(id));
					_pending.Add(id, operation);
					_ = operation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
						TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
						TaskScheduler.Default);
				}
			}
			// Caller cancellation never cancels another waiter's shared read.
			return await operation.WaitAsync(cancellationToken).ConfigureAwait(false) ?? new Texture(fallback);
		}

		private async Task<Texture> LoadAsync(Guid id) {
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
			deadline.CancelAfter(_readTimeout);
			var ct = deadline.Token;
			try {
				Task<StratusAsset> read = Task.Run(() => _read(id, ct));
				_ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
					TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default);
				var asset = await read.WaitAsync(ct).ConfigureAwait(false);
				if (asset == null) return null; // Never memoize misses or caller-specific fallback.
				await _decoders.WaitAsync(ct).ConfigureAwait(false);
				Texture texture;
				try {
					ct.ThrowIfCancellationRequested();
					texture = Texture.FromAsset(asset);
					ct.ThrowIfCancellationRequested();
					_persist?.Invoke(asset);
				}
				finally { _decoders.Release(); }
				lock (_gate) {
					ct.ThrowIfCancellationRequested();
					var node = _lru.AddFirst(id);
					_colors.Add(id, (texture, node));
					if (_colors.Count > _capacity) {
						_colors.Remove(_lru.Last.Value); _lru.RemoveLast();
					}
				}
				return texture;
			}
			catch (OperationCanceledException error) when (!_stop.IsCancellationRequested) {
				throw new TimeoutException($"Texture {id} exceeded its {_readTimeout} read/decode deadline.", error);
			}
			finally { lock (_gate) _pending.Remove(id); }
		}

		public ValueTask DisposeAsync() {
			lock (_gate) {
				if (_disposal == null) {
					_stop.Cancel();
					_disposal = FinishDisposalAsync(_pending.Values.ToArray());
				}
				return new ValueTask(_disposal);
			}
		}

		private async Task FinishDisposalAsync(Task<Texture>[] pending) {
			try { await Task.WhenAll(pending).ConfigureAwait(false); }
			catch { /* Failures are observed here and by each caller. Shutdown still releases ownership. */ }
			lock (_gate) { _colors.Clear(); _lru.Clear(); }
			_decoders.Dispose(); _stop.Dispose();
		}
	}
}
