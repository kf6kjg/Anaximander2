using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander {
	/// <summary>
	/// The intra-render and composition parallelism of ADR 0085: a render's per-pixel passes split over rows, and the 3D ancestors of one zoom level
	/// composed at once, on the shared thread pool (no thread of its own per region), at most <see cref="Degree"/> at a time. Every pixel of a split
	/// pass is computed from inputs the pass does not change, so the output is the same at any degree. Cancellation is checked per row (or item).
	/// A failure is rethrown as itself, not wrapped, after every started row or item has finished.
	/// </summary>
	internal static class RenderParallelism {
		private static int _configured = -1;
		private static readonly AsyncLocal<int> Override = new();

		/// <summary>Sets the bound from <c>[Startup] MaxParallelism</c> (-1: the processor count). Called once by the program at startup.</summary>
		internal static void Configure(int maxParallelism) {
			if (maxParallelism != -1 && maxParallelism < 1) throw new ArgumentOutOfRangeException(nameof(maxParallelism));
			Volatile.Write(ref _configured, maxParallelism);
		}

		/// <summary>The most rows or items run at once: <c>[Startup] MaxParallelism</c> when positive, else the processor count.</summary>
		internal static int Degree {
			get {
				int forced = Override.Value;
				if (forced > 0) return forced;
				int configured = Volatile.Read(ref _configured);
				return configured > 0 ? configured : Environment.ProcessorCount;
			}
		}

		/// <summary>Test seam: <see cref="Degree"/> is <paramref name="degree"/> for the calling flow (and what it awaits) until disposed.</summary>
		internal static IDisposable Use(int degree) {
			if (degree < 1) throw new ArgumentOutOfRangeException(nameof(degree));
			int previous = Override.Value;
			Override.Value = degree;
			return new Restore(previous);
		}

		private sealed class Restore(int previous) : IDisposable {
			public void Dispose() => Override.Value = previous;
		}

		private static int _busy;

		/// <summary>
		/// Marks one item of an outer parallel loop (a region render, an ocean ring tile) as running until disposed. While several run, each split
		/// pass takes its share of <see cref="Degree"/> (at least 1), so the outer and inner work together stay near the bound instead of every
		/// item splitting over every core; the last items running get the whole bound. The bytes are the same at any degree.
		/// </summary>
		internal static IDisposable Share() {
			Interlocked.Increment(ref _busy);
			return new Leave();
		}

		private sealed class Leave : IDisposable {
			private int _left;
			public void Dispose() { if (Interlocked.Exchange(ref _left, 1) == 0) Interlocked.Decrement(ref _busy); }
		}

		/// <summary>The degree a split pass uses now: <see cref="Degree"/> divided among the outer items running.</summary>
		internal static int PassDegree {
			get {
				int degree = Degree, busy = Volatile.Read(ref _busy);
				return busy <= 1 ? degree : Math.Max(1, degree / busy);
			}
		}

		/// <summary>Runs <paramref name="body"/> for every index in [<paramref name="from"/>, <paramref name="to"/>), checking cancellation before each.</summary>
		internal static void For(int from, int to, CancellationToken cancellationToken, Action<int> body) {
			int degree = PassDegree;
			if (degree <= 1 || to - from <= 1) {
				for (int i = from; i < to; ++i) {
					cancellationToken.ThrowIfCancellationRequested();
					body(i);
				}
				return;
			}
			Run(() => Parallel.For(from, to, Options(degree, cancellationToken), i => {
				cancellationToken.ThrowIfCancellationRequested();
				body(i);
			}));
		}

		/// <summary>
		/// Runs <paramref name="band"/> over contiguous bands of rows [start, end) covering [<paramref name="from"/>, <paramref name="to"/>), each
		/// worker with its own scratch from <paramref name="scratch"/>. At degree 1 it is one band, the whole range, on the calling thread.
		/// </summary>
		internal static void Bands<TScratch>(int from, int to, CancellationToken cancellationToken, Func<TScratch> scratch, Action<int, int, TScratch> band) {
			int rows = to - from;
			if (rows <= 0) return;
			int degree = PassDegree;
			cancellationToken.ThrowIfCancellationRequested();
			if (degree <= 1 || rows == 1) { band(from, to, scratch()); return; }
			int count = Math.Min(rows, degree * 4);
			int Start(int i) => from + (int)((long)rows * i / count);
			Run(() => Parallel.For(0, count, Options(degree, cancellationToken), scratch, (i, _, local) => {
				cancellationToken.ThrowIfCancellationRequested();
				band(Start(i), Start(i + 1), local);
				return local;
			}, _ => { }));
		}

		/// <summary>Runs <paramref name="work"/> <paramref name="times"/> times at once, on this thread and the pool's; returns when every one has ended.</summary>
		internal static void All(int times, Action work) {
			if (times <= 1) { work(); return; }
			Run(() => Parallel.For(0, times, new ParallelOptions { MaxDegreeOfParallelism = times }, _ => work()));
		}

		private static ParallelOptions Options(int degree, CancellationToken cancellationToken) =>
			new() { MaxDegreeOfParallelism = degree, CancellationToken = cancellationToken };

		private static void Run(Action parallel) {
			try { parallel(); }
			catch (AggregateException error) {
				var inner = error.Flatten().InnerExceptions;
				var first = inner.FirstOrDefault(e => e is not OperationCanceledException) ?? inner.FirstOrDefault() ?? error;
				ExceptionDispatchInfo.Capture(first).Throw();
			}
		}
	}
}
