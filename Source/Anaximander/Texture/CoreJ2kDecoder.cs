using System;
using System.IO;
using System.Threading;
using CoreJ2K;
using CoreJ2K.Configuration;
using CoreJ2K.j2k.util;
using CoreJ2K.Util;

namespace Anaximander;

// Managed JPEG2000 decode through CoreJ2K's raw component API (ADR 0028). Whatever the
// stored bytes yield is the decode: concealed, partial or truncated streams are ordinary
// results, matching what a viewer shows. Pixels are read only through
// InterleavedImage.ToComponentBytes, never through CoreJ2K.Skia, As<SKBitmap>() or AssetTools
// ToImage, whose pooled-buffer alias and SKBitmap.Copy() clear RGB beneath alpha zero.
internal static class CoreJ2kDecoder {
    // CoreJ2K reports through one process-global logger whose default writes unstructured WARNING and
    // ERROR lines straight to stderr, outside log4net, once per damaged or merely unusual asset (a stream
    // with 4000 comment markers produces 12,000 lines). Damaged assets are an expected input (ADR 0028),
    // so the library's chatter goes to log4net at Debug instead. This is log hygiene only: it does not
    // change what is decoded, and it does not look at the messages to judge the stream.
    static CoreJ2kDecoder() => FacilityManager.DefaultMsgLogger = new DebugLogger();

    private sealed class DebugLogger : IMsgLogger {
        private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(CoreJ2kDecoder));
        public void printmsg(int sev, string msg) {
            if (Log.IsDebugEnabled) Log.Debug($"CoreJ2K severity {sev}: {msg}");
        }
        public void println(string str, int flind, int ind) {
            if (Log.IsDebugEnabled) Log.Debug(str);
        }
        public void flush() { }
    }

    /// <summary>
    /// Decodes a raw codestream whose JP2 wrapper (if any) was already validated and removed.
    /// The caller has bounded the stream with <see cref="Jpeg2000Preflight"/> first; this method
    /// trusts only the declared layout (<paramref name="width"/> x <paramref name="height"/> x
    /// <paramref name="components"/> 8-bit unsigned) and verifies the decoder returned exactly that.
    /// </summary>
    internal static DecodedTexture Decode(ReadOnlyMemory<byte> codestream, int width, int height, int components,
        CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        // The cancellable entry point returns raw components, so cancellation interrupts the
        // decode at tile and code-block boundaries. Pixel, memory and tile-component limits repeat
        // the application bounds so that CoreJ2K refuses to allocate the output on its own too,
        // but the preflight estimate does not depend on them.
        var configuration = new J2KDecoderConfiguration()
            .WithHighestResolution()
            .WithMaxDegreeOfParallelism(1)
            .WithVerbose(false)
            .WithCancellationToken(ct)
            .WithLimits(DecoderLimits.Strict
                .WithMaxPixels(BoundedTextureDecoder.MaximumPixels)
                .WithMaxMemoryBytes(Jpeg2000Preflight.MaximumDecodeBytes)
                .WithMaxTileComponents(Jpeg2000Preflight.MaximumTileComponents));
        // N1 (accepted by ADR 0028): when construction fails or is cancelled, CoreJ2K's pooled
        // output buffer is returned only by the InterleavedImage finalizer.
        using InterleavedImage image = J2kImage.FromBytes(codestream, configuration);
        ct.ThrowIfCancellationRequested();
        if (image.Width != width || image.Height != height || image.NumberOfComponents != components)
            throw new InvalidDataException("JPEG2000 decoded layout mismatch.");
        for (int c = 0; c < components; ++c)
            if (image.GetBitDepth(c) != 8) throw new InvalidDataException("Unsupported JPEG2000 decoded component depth.");

        int count = checked(width * height);
        byte[] rgba = new byte[checked(count * 4)];
        byte[] plane = new byte[count];
        for (int c = 0; c < components; ++c) {
            ct.ThrowIfCancellationRequested();
            image.ToComponentBytes(c, plane);
            // Gray and gray+alpha share component 0 for all three color channels; alpha is the
            // last component of the two- and four-component layouts, never premultiplied.
            bool gray = components <= 2 && c == 0;
            int channel = gray ? 0 : (components == 2 ? 3 : c);
            for (int y = 0, source = 0; y < height; ++y) {
                ct.ThrowIfCancellationRequested();
                int target = y * width * 4 + channel;
                for (int x = 0; x < width; ++x, ++source, target += 4) {
                    byte value = plane[source];
                    rgba[target] = value;
                    if (gray) { rgba[target + 1] = value; rgba[target + 2] = value; }
                }
            }
        }
        if (components is 1 or 3)
            for (int i = 0; i < count; ++i) {
                if ((i & 16383) == 0) ct.ThrowIfCancellationRequested();
                rgba[i * 4 + 3] = 255;
            }
        ct.ThrowIfCancellationRequested();
        return new DecodedTexture(width, height, rgba);
    }
}
