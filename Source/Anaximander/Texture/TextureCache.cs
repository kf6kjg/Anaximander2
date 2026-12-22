using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chattel;
using Chattel.Stratus;

namespace Anaximander {
	/// <summary>Bounded LRU of immutable decoded colors, with one read/decode per in-flight ID.</summary>
	public sealed partial class TextureCache : IAsyncDisposable {
		private readonly object _gate = new object();
		private readonly Dictionary<Guid, (Texture Texture, LinkedListNode<Guid> Node)> _colors = new();
		private readonly LinkedList<Guid> _lru = new();
		private readonly Dictionary<Guid, Task<Texture>> _pending = new();
		private readonly Dictionary<Guid, List<CancellationToken>> _waiters = new();
		private readonly CancellationTokenSource _stop = new();
		private readonly SemaphoreSlim _decoders;
		/// <summary>
		/// The 3D structure bake's share of <see cref="_decoders"/> (ADR 0060): a read started by a bake takes one of these before a
		/// shared slot, so bake reads hold at most half the slots and 2D reads always find the rest. With one slot there is nothing to reserve.
		/// </summary>
		private readonly SemaphoreSlim _bakeDecoders;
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
			_bakeDecoders = new SemaphoreSlim(Math.Max(1, maxDecoders / 2));
		}

		public int CachedCount { get { lock (_gate) return _colors.Count; } }
		public int PendingCount { get { lock (_gate) return _pending.Count; } }

		public async Task<Texture> GetAsync(Guid id, Color? fallback = null, CancellationToken cancellationToken = default) {
			var texture = await GetIfPresentAsync(id, cancellationToken).ConfigureAwait(false);
			if (texture != null) return texture;
			AssetMisses.Note(AssetMissKind.Texture, id); // The 3D bake's reuse record lists it (ADR 0060); nothing else reads it.
			return new Texture(fallback);
		}

		/// <summary>
		/// As <see cref="GetAsync"/>, but null instead of a fallback when the id is null or the asset store has no such asset (a miss is never
		/// memoized). A projector needs to tell a missing image from a real one of any colour (ADR 0047).
		/// </summary>
		internal async Task<Texture> GetIfPresentAsync(Guid id, CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			var scope = _regionScope.Value;
			if (scope != null && scope.TryGet(id, out var processed)) {
				lock (_gate) {
					ObjectDisposedException.ThrowIf(_disposal != null, this);
					Remember(id, processed);
				}
				return processed;
			}
			Task<Texture> operation;
			List<CancellationToken> waiters;
			bool bake = AssetMisses.InBake; // Read on the caller's flow: the flight below runs without it.
			lock (_gate) {
				ObjectDisposedException.ThrowIf(_disposal != null, this);
				if (id == Guid.Empty) return null;
				if (_colors.TryGetValue(id, out var cached)) {
					_lru.Remove(cached.Node); _lru.AddFirst(cached.Node);
					scope?.Use(id, cached.Texture);
					return cached.Texture;
				}
				if (!_pending.TryGetValue(id, out operation)) {
					// Start outside the caller's thread, including connector entry/local I/O.
					waiters = new List<CancellationToken>();
					using (ExecutionContext.SuppressFlow()) operation = Task.Run(() => LoadAsync(id, waiters, bake));
					_pending.Add(id, operation);
					_waiters.Add(id, waiters);
					_ = operation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
						TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
						TaskScheduler.Default);
				}
				else waiters = _waiters[id];
				waiters.Add(cancellationToken);
			}
			// Caller cancellation never cancels another waiter's shared read.
			try {
				var result = await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
				cancellationToken.ThrowIfCancellationRequested();
				if (result != null) scope?.Use(id, result);
				return result;
			}
			finally { lock (_gate) waiters.Remove(cancellationToken); }
		}

		/// <summary>
		/// The raw bytes and asset type of an asset that is not a texture (the grid's default day cycle, ADR 0066), or null when the asset store has
		/// no such asset (a miss is never memoized, and nothing is kept: the caller keeps what it needs). Bounded by the cache's read deadline
		/// (<see cref="TimeoutException"/>) and the caller's cancellation. Nothing is persisted to local storage.
		/// </summary>
		internal async Task<(byte[] Bytes, int Type)?> GetAssetBytesIfPresentAsync(Guid id, CancellationToken cancellationToken = default) {
			cancellationToken.ThrowIfCancellationRequested();
			lock (_gate) ObjectDisposedException.ThrowIf(_disposal != null, this);
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
			deadline.CancelAfter(_readTimeout);
			var ct = deadline.Token;
			try {
				Task<StratusAsset> read = Task.Run(() => _read(id, ct));
				_ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
					TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
				var asset = await read.WaitAsync(ct).ConfigureAwait(false);
				return asset == null ? null : (asset.Data, (int)asset.Type);
			}
			catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && !_stop.IsCancellationRequested) {
				throw new TimeoutException($"Asset {id} exceeded its {_readTimeout} read deadline.", error);
			}
		}

		/// <summary>Takes a decoder slot: for a read a 3D bake started (<paramref name="bake"/>), its share first.</summary>
		private async Task AcquireDecoderAsync(bool bake, CancellationToken ct) {
			if (bake) await _bakeDecoders.WaitAsync(ct).ConfigureAwait(false);
			try { await _decoders.WaitAsync(ct).ConfigureAwait(false); }
			catch { if (bake) _bakeDecoders.Release(); throw; }
		}

		private void ReleaseDecoder(bool bake) {
			_decoders.Release();
			if (bake) _bakeDecoders.Release();
		}

		/// <summary>Tests only: the decoder slots a 3D bake's reads may still take.</summary>
		internal int BakeDecoderSlotsAvailable => _bakeDecoders.CurrentCount;
		/// <summary>Tests only: the texture reads started as a 3D bake's (so their decode takes the bake's share).</summary>
		internal int BakeTextureReads => Volatile.Read(ref _bakeTextureReads);
		private int _bakeTextureReads;

		private async Task<Texture> LoadAsync(Guid id, List<CancellationToken> waiters, bool bake) {
			if (bake) Interlocked.Increment(ref _bakeTextureReads);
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
				await AcquireDecoderAsync(bake, ct).ConfigureAwait(false);
				Texture texture;
				try {
					ct.ThrowIfCancellationRequested();
					texture = Texture.FromAsset(asset, ct);
					ct.ThrowIfCancellationRequested();
					// Only a live caller may authorize raw persistence. A late read with
					// every waiter cancelled may still seed memory, never local storage.
					lock (_gate) {
						ct.ThrowIfCancellationRequested();
						if (waiters.Any(waiter => !waiter.IsCancellationRequested)) _persist?.Invoke(asset);
					}
				}
				finally { ReleaseDecoder(bake); }
				lock (_gate) {
					ct.ThrowIfCancellationRequested();
					Remember(id, texture);
				}
				return texture;
			}
			catch (OperationCanceledException error) when (!_stop.IsCancellationRequested) {
				throw new TimeoutException($"Texture {id} exceeded its {_readTimeout} read/decode deadline.", error);
			}
			finally { lock (_gate) { _pending.Remove(id); _waiters.Remove(id); } }
		}

		// Called under _gate, also when a region file supplies an existing result.
		private void Remember(Guid id, Texture texture) {
			if (_colors.TryGetValue(id, out var existing)) { _lru.Remove(existing.Node); _colors.Remove(id); }
			var node = _lru.AddFirst(id);
			_colors.Add(id, (texture, node));
			if (_colors.Count > _capacity) { _colors.Remove(_lru.Last.Value); _lru.RemoveLast(); }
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
			try { await DrainSculptsAsync().ConfigureAwait(false); }
			catch { /* Sculpt loads are observed by their callers. */ }
			try { await DrainMeshesAsync().ConfigureAwait(false); }
			catch { /* Mesh loads are observed by their callers. */ }
			try { await DrainMasksAsync().ConfigureAwait(false); }
			catch { /* Mask loads are observed by their callers. */ }
			try { await DrainDetailsAsync().ConfigureAwait(false); }
			catch { /* Terrain detail loads are observed by their callers. */ }
			try { await DrainPlantPicturesAsync().ConfigureAwait(false); }
			catch { /* Plant picture loads are observed by their callers. */ }
			try { await DrainSharpAsync().ConfigureAwait(false); }
			catch { /* Finer chains are observed by their callers. */ }
			try { await DrainRigsAsync().ConfigureAwait(false); }
			catch { /* Rig and animation loads are observed by their callers. */ }
			lock (_gate) { _colors.Clear(); _lru.Clear(); _details.Clear(); _detailLru.Clear(); _plantPictures.Clear(); _sharp.Clear(); _sharpLru.Clear(); _sharpBytes = 0; _materials.Clear(); _materialLru.Clear();
				_rigs.Clear(); _rigSkins.Clear(); _animations.Clear(); }
			_decoders.Dispose(); _bakeDecoders.Dispose(); _stop.Dispose();
		}
	}
}
