using System;
using System.IO;
using System.Threading;

namespace Anaximander {
	internal static class AtomicFile {
		/// <summary>As <see cref="Write"/>, but leaves a file alone that holds the same bytes already. Whether it was written.</summary>
		internal static bool WriteIfDifferent(string destination, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) {
			var info = new FileInfo(destination);
			try { if (info.Exists && info.LinkTarget == null && info.Length == bytes.Length && File.ReadAllBytes(destination).AsSpan().SequenceEqual(bytes.Span)) return false; }
			catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // One that cannot be read is replaced.
			Write(destination, stream => stream.Write(bytes.Span), cancellationToken);
			return true;
		}

		// Each rename publishes one complete file. This is not a transaction across files.
		internal static void Write(string destination, Action<Stream> write, CancellationToken cancellationToken = default) {
			string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination)),
				$".anax-{Guid.NewGuid():N}.tmp");
			try {
				cancellationToken.ThrowIfCancellationRequested();
				using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
					write(stream);
					stream.Flush(flushToDisk: true);
				}
				cancellationToken.ThrowIfCancellationRequested();
				File.Move(temporary, destination, overwrite: true);
			}
			finally {
				// Only our exact, unique temporary path. No wildcard sweeps.
				if (File.Exists(temporary)) File.Delete(temporary);
			}
		}
	}
}
