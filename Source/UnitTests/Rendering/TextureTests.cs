using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Chattel;
using ChattelAssetTools;
using InWorldz.Data.Assets.Stratus;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	[TestFixture, Category("Rendering")]
	public class TextureTests {
		[TestCase("texture.jp2", (sbyte)0, "texture-jp2-decoded.rgb", 0)]
		[TestCase("texture.jpg", (sbyte)19, "texture-jpg-decoded.rgb", 2)]
		public void AssetToolsDecodeChannelsAndAverage(string file, sbyte type, string reference, int tolerance) {
			var asset = Fixtures.Asset(name: file, type: type);
			using var bitmap = asset.ToImage();
			Assert.That(bitmap, Is.Not.Null);
			byte[] rgb = File.ReadAllBytes(Fixtures.Input(reference));
			Assert.That((bitmap.Width, bitmap.Height), Is.EqualTo((8, 8)));
			for (int y = 0; y < 8; ++y)
				for (int x = 0; x < 8; ++x) {
					var c = bitmap.GetPixel(x, y); int i = (y * 8 + x) * 3;
					Assert.That(c.Red, Is.EqualTo(rgb[i]).Within((byte)tolerance));
					Assert.That(c.Green, Is.EqualTo(rgb[i + 1]).Within((byte)tolerance));
					Assert.That(c.Blue, Is.EqualTo(rgb[i + 2]).Within((byte)tolerance));
					Assert.That(c.Alpha, Is.EqualTo(255));
				}
			var summary = Texture.FromAsset(asset);
			Assert.That(summary.AverageColor.R, Is.EqualTo(84).Within(tolerance));
			Assert.That(summary.AverageColor.G, Is.EqualTo(84).Within(tolerance));
			Assert.That(summary.AverageColor.B, Is.EqualTo(84).Within(tolerance));
			Fixtures.Review(file + ".png", bitmap);
		}

		[Test]
		public void AverageUsesRgbaChannelsRatherThanPackedByteOrder() {
			using var bitmap = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Bgra8888, SKAlphaType.Premul));
			bitmap.SetPixel(0, 0, new SKColor(255, 0, 0, 128));
			bitmap.SetPixel(1, 0, new SKColor(0, 100, 200, 255));
			var color = Texture.ComputeAverageColor(bitmap);
			Assert.That(color.ToArgb(), Is.EqualTo(Color.FromArgb(191, 85, 66, 133).ToArgb()));
		}

		[Test]
		public async Task OverlappingCallersShareReadAndDecodeDespiteOneCancellation() {
			var asset = Fixtures.Asset(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var completion = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
			int requests = 0, writes = 0;
			await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref requests); started.SetResult(); return completion.Task; },
				persist: _ => Interlocked.Increment(ref writes));
			using var cancelled = new CancellationTokenSource();
			var first = cache.GetAsync(asset.Id, cancellationToken: cancelled.Token);
			await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
			var others = Enumerable.Range(0, 32).Select(_ => cache.GetAsync(asset.Id)).ToArray();
			cancelled.Cancel();
			await Assert.CatchAsync<OperationCanceledException>(async () => await first);
			completion.SetResult(asset);
			var textures = await Task.WhenAll(others);
			Assert.That(textures.All(t => ReferenceEquals(t, textures[0])), Is.True);
			Assert.That(requests, Is.EqualTo(1));
			Assert.That(writes, Is.EqualTo(1), "A surviving caller authorizes one shared raw persistence operation.");
			Assert.That(cache.PendingCount, Is.Zero);
			Assert.That(cache.CachedCount, Is.EqualTo(1));
		}

		[Test]
		public async Task MissingAndCorruptAssetsAreRetriedAndDoNotMemoizeFallbacks() {
			var asset = Fixtures.Asset(); int requests = 0;
			await using var cache = new TextureCache((_, _) => Task.FromResult(++requests switch {
				1 => null,
				2 => new StratusAsset { Id = asset.Id, Type = 0, Data = new byte[] { 1, 2, 3 } },
				_ => asset
			}));
			Assert.That((await cache.GetAsync(asset.Id, Color.Purple)).AverageColor, Is.EqualTo(Color.Purple));
			Assert.That(cache.CachedCount, Is.Zero);
			await Assert.ThrowsAsync<TextureDecodeException>(async () => await cache.GetAsync(asset.Id));
			Assert.That(cache.CachedCount, Is.Zero);
			Assert.That((await cache.GetAsync(asset.Id)).AverageColor.R, Is.EqualTo(84));
			Assert.That(requests, Is.EqualTo(3));
			Assert.That((await cache.GetAsync(asset.Id, Color.Pink)).AverageColor.R, Is.EqualTo(84));
			Assert.That(requests, Is.EqualTo(3));
		}

		[Test]
		public async Task DeadlineAndShutdownNeverPersistLateResponses() {
			var asset = Fixtures.Asset(); var late = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
			int reads = 0, writes = 0;
			await using var cache = new TextureCache((_, _) => Interlocked.Increment(ref reads) == 1 ? late.Task : Task.FromResult(asset),
				readTimeout: TimeSpan.FromMilliseconds(100), persist: _ => Interlocked.Increment(ref writes));
			await Assert.ThrowsAsync<TimeoutException>(async () => await cache.GetAsync(asset.Id));
			Assert.That(cache.PendingCount, Is.Zero);
			Assert.That((await cache.GetAsync(asset.Id)).AverageColor.R, Is.EqualTo(84));
			late.SetResult(asset);
			Assert.That(writes, Is.EqualTo(1));
			var never = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
			int shutdownWrites = 0;
			var stopping = new TextureCache((_, _) => never.Task, persist: _ => Interlocked.Increment(ref shutdownWrites));
			var pending = stopping.GetAsync(asset.Id);
			await stopping.DisposeAsync();
			await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
			never.SetResult(asset);
			Assert.That(shutdownWrites, Is.Zero);
			await Assert.ThrowsAsync<ObjectDisposedException>(async () => await stopping.GetAsync(asset.Id));
		}

		[Test]
		public async Task LruBoundEvictsDecodedColorsWithoutNativeLeases() {
			int reads = 0; var asset = Fixtures.Asset();
			await using var cache = new TextureCache((_, _) => { ++reads; return Task.FromResult(asset); }, capacity: 2);
			var first = Guid.NewGuid(); var second = Guid.NewGuid(); var third = Guid.NewGuid();
			await cache.GetAsync(first); await cache.GetAsync(second); await cache.GetAsync(first); await cache.GetAsync(third);
			Assert.That(cache.CachedCount, Is.EqualTo(2));
			await cache.GetAsync(first); Assert.That(reads, Is.EqualTo(3));
			await cache.GetAsync(second); Assert.That(reads, Is.EqualTo(4));
		}

		private sealed class Server : IAssetServer {
			public Func<Guid, StratusAsset> Read;
			public int Reads;
			public StratusAsset RequestAssetSync(Guid id) { Interlocked.Increment(ref Reads); return Read(id); }
			public void StoreAssetSync(StratusAsset asset) => throw new NotSupportedException();
			public void Dispose() { }
		}

		[Test]
		public async Task RealChattelKeepsSerialFallbackAndFirstHealthyParallelReplica() {
			var asset = Fixtures.Asset(); using var release = new ManualResetEventSlim();
			var missing = new Server { Read = _ => null };
			var stalled = new Server { Read = _ => { release.Wait(); throw new IOException("late transport failure"); } };
			var healthy = new Server { Read = _ => asset };
			try {
				var config = new ChattelConfiguration(new[] { new IAssetServer[] { missing }, new IAssetServer[] { stalled, healthy } }) {
					ReadGroupTimeout = TimeSpan.FromSeconds(2)
				};
				await using var cache = new TextureCache(new ChattelReader(config), readTimeout: TimeSpan.FromSeconds(5));
				Assert.That((await cache.GetAsync(asset.Id)).AverageColor.R, Is.EqualTo(84));
				Assert.That(missing.Reads, Is.EqualTo(1));
				Assert.That(healthy.Reads, Is.EqualTo(1));
			}
			finally { release.Set(); }
		}

		[Test]
		public async Task RealChattelLocalStoreLayoutStillRoundTrips() {
			var directory = Directory.CreateTempSubdirectory("anax-textures-");
			try {
				var asset = Fixtures.Asset(); var config = new ChattelConfiguration(directory.FullName);
				await new ChattelWriter(config).PutAssetAsync(asset);
				string id = asset.Id.ToString("N"); string path = directory.FullName;
				for (int i = 0; i < id.Length; i += 2) path = Path.Combine(path, id.Substring(i, 2));
				Assert.That(File.Exists(path + ".pbasset"), Is.True);
				await using var cache = new TextureCache(new ChattelReader(config), new AssetStorageSimpleFolderTree(config));
				Assert.That((await cache.GetAsync(asset.Id)).AverageColor.R, Is.EqualTo(84));
			}
			finally { directory.Delete(true); }
		}
	}
}
