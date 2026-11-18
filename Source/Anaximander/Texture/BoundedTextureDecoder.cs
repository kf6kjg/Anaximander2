using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using InWorldz.Data.Assets.Stratus;
using SkiaSharp;

namespace Anaximander;

// Owned, full-resolution, unassociated RGBA bytes. Rows run from top to bottom.
// RGB beneath alpha zero is coordinate data for sculpts and must remain intact.
internal sealed record DecodedTexture(int Width, int Height, byte[] Rgba);

/// <summary>Conservative format preflight followed by a bounded, owned full decode.</summary>
internal static class BoundedTextureDecoder {
    internal const int MaximumCompressedBytes = 8 * 1024 * 1024;
    internal const int MaximumDimension = 4096;
    internal const int MaximumPixels = 4 * 1024 * 1024;
    private const int MaximumBoxes = 32;
    private readonly record struct Header(int Width, int Height, int Components);

    internal static DecodedTexture Decode(StratusAsset asset, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(asset);
        ct.ThrowIfCancellationRequested();
        byte[] bytes = asset.Data;
        Require(bytes != null && bytes.Length > 0 && bytes.Length <= MaximumCompressedBytes, "Invalid compressed texture size.");
        if (asset.Type == 19) return DecodeJpeg(bytes, ct);
        Require(asset.Type == 0, "Unsupported texture asset type.");
        Header header;
        Range codestream;
        if (bytes.AsSpan().StartsWith(new byte[] { 0, 0, 0, 12, 106, 80, 32, 32, 13, 10, 135, 10 }))
            header = PreflightJp2(bytes, out codestream);
        else { header = PreflightCodestream(bytes); codestream = 0..bytes.Length; }
        ct.ThrowIfCancellationRequested();
        Jpeg2000Preflight.Validate(bytes.AsSpan()[codestream], ct);
        try {
            return CoreJ2kDecoder.Decode(bytes.AsMemory()[codestream], header.Width, header.Height, header.Components, ct);
        }
        // Whatever the stored bytes yield is the decode (ADR 0028). Any other exception, including
        // CoreJ2K's damaged-file symptoms and limit errors, means no pixels exist to show.
        catch (Exception error) when (error is not OutOfMemoryException && error is not OperationCanceledException
            && error is not InvalidDataException) {
            throw new InvalidDataException("JPEG2000 decode failed.", error);
        }
    }

    private static Header PreflightJp2(ReadOnlySpan<byte> bytes, out Range codestreamRange) {
        codestreamRange = default;
        int position = 0, count = 0, state = 0;
        Header? wrapper = null, codestream = null;
        while (position < bytes.Length) {
            var (type, start, length) = ReadBox(bytes, ref position, ref count, topLevel: true);
            var payload = bytes.Slice(start, length);
            switch (type) {
                case 0x6a502020: // jP  
                    Require(state == 0 && payload.SequenceEqual(new byte[] { 13, 10, 135, 10 }), "Invalid JP2 signature.");
                    state = 1; break;
                case 0x66747970: // ftyp: only baseline JP2, no JPX/ICC/palette extensions.
                    Require(state == 1 && payload.Length >= 12 && (payload.Length - 8) % 4 == 0
                        && U32(payload) == 0x6a703220 && U32(payload[4..]) == 0, "Unsupported JP2 file type.");
                    bool compatible = false;
                    for (int i = 8; i < payload.Length; i += 4) {
                        Require(U32(payload[i..]) == 0x6a703220, "Unsupported JP2 compatibility brand.");
                        compatible = true;
                    }
                    Require(compatible, "Missing JP2 compatibility brand."); state = 2; break;
                case 0x6a703268: // jp2h, exactly one level of permitted child boxes.
                    Require(state == 2, "Invalid JP2 header ordering.");
                    wrapper = PreflightImageHeader(payload, ref count); state = 3; break;
                case 0x6a703263: // jp2c
                    Require(state == 3, "Duplicate or misplaced JP2 codestream.");
                    codestream = PreflightCodestream(payload); codestreamRange = start..(start + length); state = 4; break;
                default: throw new InvalidDataException("Unsupported JP2 metadata box.");
            }
        }
        Require(state == 4 && wrapper == codestream, "JP2 wrapper/codestream header mismatch.");
        return codestream.Value;
    }

    private static Header PreflightImageHeader(ReadOnlySpan<byte> bytes, ref int count) {
        int position = 0;
        Header? header = null;
        bool color = false, definitions = false;
        while (position < bytes.Length) {
            var (type, start, length) = ReadBox(bytes, ref position, ref count);
            var data = bytes.Slice(start, length);
            if (type == 0x69686472) { // ihdr
                Require(header == null && !color && data.Length == 14, "Invalid JP2 image header.");
                int height = Dimension(U32(data)), width = Dimension(U32(data[4..]));
                int components = BinaryPrimitives.ReadUInt16BigEndian(data[8..]);
                Require(components is >= 1 and <= 4 && data[10] == 7 && data[11] == 7 && data[12] == 0 && data[13] == 0,
                    "Unsupported JP2 image layout.");
                ValidateDimensions(width, height);
                header = new Header(width, height, components);
            }
            else if (type == 0x636f6c72) { // colr: enumerated gray/sRGB only. No ICC allocation surface.
                Require(header.HasValue && !color && !definitions && data.Length == 7
                    && data[0] == 1 && data[1] == 0 && data[2] == 0, "Unsupported JP2 color metadata.");
                Require(U32(data[3..]) == (header.Value.Components <= 2 ? 17u : 16u), "JP2 color/component mismatch.");
                color = true;
            }
            else if (type == 0x63646566) { // cdef: ordered straight RGB/gray, then unassociated alpha.
                Require(header.HasValue && color && !definitions && data.Length >= 2, "Invalid JP2 channel definitions.");
                int components = header.Value.Components;
                Require(BinaryPrimitives.ReadUInt16BigEndian(data) == components && data.Length == 2 + components * 6,
                    "Invalid JP2 channel count.");
                int colors = components <= 2 ? 1 : 3;
                for (int c = 0; c < components; ++c) {
                    var definition = data.Slice(2 + c * 6, 6);
                    Require(BinaryPrimitives.ReadUInt16BigEndian(definition) == c
                        && BinaryPrimitives.ReadUInt16BigEndian(definition[2..]) == (c < colors ? 0 : 1)
                        && BinaryPrimitives.ReadUInt16BigEndian(definition[4..]) == (c < colors ? c + 1 : 0),
                        "Unsupported JP2 channel association.");
                }
                definitions = true;
            }
            else throw new InvalidDataException("Unsupported JP2 header metadata.");
        }
        Require(header.HasValue && color && (header.Value.Components is 1 or 3 || definitions), "Incomplete JP2 image header.");
        return header.Value;
    }

    // A stored file may be cut anywhere (ADR 0028). The final top-level codestream box (jp2c) whose
    // declared size runs past the data is clamped to the end of the data, exactly as a box size of 0
    // already means "to the end"; the codestream preflight and the codec then decide what a partial
    // stream yields. Every other box, and every box inside jp2h, stays strictly inside its parent.
    private static (uint Type, int Start, int Length) ReadBox(ReadOnlySpan<byte> bytes, ref int position, ref int count,
        bool topLevel = false) {
        Require(++count <= MaximumBoxes && bytes.Length - position >= 8, "Invalid or excessive JP2 boxes.");
        int origin = position;
        ulong size = U32(bytes[origin..]);
        uint type = U32(bytes[(origin + 4)..]);
        int header = 8;
        if (size == 1) {
            Require(bytes.Length - origin >= 16, "Truncated extended JP2 box.");
            size = BinaryPrimitives.ReadUInt64BigEndian(bytes[(origin + 8)..]); header = 16;
        }
        else if (size == 0) size = (ulong)(bytes.Length - origin);
        if (topLevel && type == CodestreamBox && size > (ulong)(bytes.Length - origin)) size = (ulong)(bytes.Length - origin);
        Require(size >= (ulong)header && size <= (ulong)(bytes.Length - origin), "JP2 box lies outside its parent.");
        position = checked(origin + (int)size);
        return (type, origin + header, (int)size - header);
    }

    private const uint CodestreamBox = 0x6a703263; // jp2c

    /// <summary>
    /// Locates the codestream of a texture asset without validating it: a raw codestream starts at
    /// zero; a JP2 file is walked box by box (at most 32 top-level boxes, none outside the data) to its
    /// jp2c box, whose size is clamped to the data when the file was cut. Returns false when the
    /// structure is malformed or has no codestream box. Meant for cheap shape checks before a decode
    /// slot is spent; <see cref="Decode"/> still performs every bound.
    /// </summary>
    internal static bool TryLocateCodestream(ReadOnlySpan<byte> bytes, out int start, out int length) {
        start = 0; length = bytes.Length;
        if (!bytes.StartsWith(new byte[] { 0, 0, 0, 12, 106, 80, 32, 32, 13, 10, 135, 10 })) return true;
        int position = 0;
        for (int boxes = 0; boxes < MaximumBoxes && bytes.Length - position >= 8; ++boxes) {
            int count = 0, origin = position;
            try {
                var (type, boxStart, boxLength) = ReadBox(bytes, ref position, ref count, topLevel: true);
                if (type == CodestreamBox) { start = boxStart; length = boxLength; return true; }
            }
            catch (InvalidDataException) { return false; }
            if (position <= origin) return false;
        }
        return false;
    }

    private static Header PreflightCodestream(ReadOnlySpan<byte> bytes) {
        // A final EOC is not required: a stream cut anywhere after the SIZ decodes what it holds.
        Require(bytes.Length >= 44 && bytes[0] == 255 && bytes[1] == 79 && bytes[2] == 255 && bytes[3] == 81,
            "Unsupported JPEG2000 signature.");
        var siz = bytes[2..];
        int components = BinaryPrimitives.ReadUInt16BigEndian(siz[38..]);
        int segment = BinaryPrimitives.ReadUInt16BigEndian(siz[2..]);
        Require(components is >= 1 and <= 4 && segment == 38 + 3 * components && siz.Length >= segment + 2,
            "Invalid JPEG2000 SIZ component layout.");
        uint widthEnd = U32(siz[6..]), heightEnd = U32(siz[10..]);
        uint xOrigin = U32(siz[14..]), yOrigin = U32(siz[18..]);
        uint tileWidth = U32(siz[22..]), tileHeight = U32(siz[26..]);
        uint tileX = U32(siz[30..]), tileY = U32(siz[34..]);
        Require(widthEnd > xOrigin && heightEnd > yOrigin && widthEnd <= MaximumDimension && heightEnd <= MaximumDimension
            && tileWidth > 0 && tileHeight > 0 && tileWidth <= MaximumDimension && tileHeight <= MaximumDimension
            && tileX <= xOrigin && tileY <= yOrigin && (ulong)tileX + tileWidth > xOrigin && (ulong)tileY + tileHeight > yOrigin,
            "Invalid or excessive JPEG2000 dimensions/tiles.");
        int width = Dimension(widthEnd - xOrigin), height = Dimension(heightEnd - yOrigin);
        ValidateDimensions(width, height);
        ulong tilesX = ((ulong)widthEnd - tileX + tileWidth - 1) / tileWidth;
        ulong tilesY = ((ulong)heightEnd - tileY + tileHeight - 1) / tileHeight;
        Require(tilesX * tilesY * (ulong)components <= (ulong)Jpeg2000Preflight.MaximumTileComponents, "Excessive JPEG2000 tile components.");
        for (int c = 0; c < components; ++c)
            Require(siz[40 + c*3] == 7 && siz[41 + c*3] == 1 && siz[42 + c*3] == 1,
                "Unsupported JPEG2000 component depth/subsampling.");
        // Sample memory and the coding-metadata model are checked together by Jpeg2000Preflight.Validate.
        return new Header(width, height, components);
    }

    private const int JpegChunkRows = 64;

    // Viewer-style partial decode (ADR 0028): the scanline decoder reports how many rows it
    // delivered. A missing EOI, truncated entropy data or an error after some rows are ordinary
    // results; rows never delivered stay black. Only a stream that yields no row at all (for
    // example a truncated progressive JPEG, which Skia rejects before the first scanline) fails.
    private static DecodedTexture DecodeJpeg(byte[] bytes, CancellationToken ct) {
        var header = PreflightJpeg(bytes);
        ct.ThrowIfCancellationRequested();
        using var stream = new SKMemoryStream(bytes);
        using var codec = SKCodec.Create(stream);
        Require(codec != null && codec.EncodedFormat == SKEncodedImageFormat.Jpeg
            && codec.Info.Width == header.Width && codec.Info.Height == header.Height, "JPEG codec/header mismatch.");
        var info = new SKImageInfo(header.Width, header.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        int rowBytes = header.Width * 4;
        byte[] rgba = new byte[checked(rowBytes * header.Height)]; // zeroed: undelivered rows stay black
        ct.ThrowIfCancellationRequested();
        Require(codec.StartScanlineDecode(info) == SKCodecResult.Success, "JPEG scanline decode could not start.");
        var pinned = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        int delivered = 0;
        try {
            IntPtr origin = pinned.AddrOfPinnedObject();
            while (delivered < header.Height) {
                ct.ThrowIfCancellationRequested();
                int request = Math.Min(JpegChunkRows, header.Height - delivered);
                int rows = codec.GetScanlines(IntPtr.Add(origin, delivered * rowBytes), request, rowBytes);
                delivered += rows;
                if (rows < request) break;
            }
        }
        finally { pinned.Free(); }
        Require(delivered > 0, "JPEG delivered no rows.");
        ct.ThrowIfCancellationRequested();
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255; // JPEG has no alpha
        return new DecodedTexture(header.Width, header.Height, rgba);
    }

    private static Header PreflightJpeg(ReadOnlySpan<byte> bytes) {
        // The EOI trailer is not required (ADR 0028); the header must still reach a scan.
        Require(bytes.Length >= 4 && bytes[0] == 255 && bytes[1] == 216, "Invalid JPEG signature.");
        int position = 2, count = 0;
        Header? header = null;
        while (position < bytes.Length) {
            Require(++count <= 4096 && bytes[position++] == 255, "Invalid JPEG marker framing.");
            while (position < bytes.Length && bytes[position] == 255) ++position;
            Require(position < bytes.Length, "Truncated JPEG marker.");
            byte marker = bytes[position++];
            Require(marker is not 0 and not 216 and not 217 && marker is not (>= 208 and <= 215), "Unexpected JPEG marker.");
            Require(bytes.Length - position >= 2, "Truncated JPEG segment.");
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[position..]);
            Require(length >= 2 && length <= bytes.Length - position, "JPEG segment outside input.");
            var data = bytes.Slice(position + 2, length - 2); position += length;
            bool frame = marker is >= 192 and <= 207 && marker is not 196 and not 200 and not 204;
            if (frame) {
                Require(header == null && (marker is 192 or 193 or 194) && data.Length >= 6 && data[0] == 8,
                    "Unsupported JPEG frame.");
                int height = BinaryPrimitives.ReadUInt16BigEndian(data[1..]), width = BinaryPrimitives.ReadUInt16BigEndian(data[3..]);
                int components = data[5];
                Require(components is 1 or 3 && data.Length == 6 + components * 3, "Unsupported JPEG component layout.");
                ValidateDimensions(width, height);
                for (int c = 0; c < components; ++c) {
                    byte sample = data[7 + c*3];
                    Require((sample >> 4) is >= 1 and <= 4 && (sample & 15) is >= 1 and <= 4 && data[8 + c*3] <= 3,
                        "Invalid JPEG sampling tables.");
                }
                header = new Header(width, height, components);
            }
            if (marker == 218) {
                Require(header.HasValue && data.Length >= 4 && data[0] >= 1 && data[0] <= header.Value.Components
                    && data.Length == 4 + data[0]*2, "Invalid JPEG scan header.");
                return header.Value; // Entropy data and later scans are bounded by Skia's decoder, which reports how many rows it produced.
            }
            Require(marker != 220, "JPEG deferred dimensions are unsupported.");
        }
        throw new InvalidDataException("JPEG has no scan.");
    }

    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
    private static int Dimension(uint value) {
        Require(value is > 0 and <= MaximumDimension, "Excessive image axis.");
        return (int)value;
    }
    private static void ValidateDimensions(int width, int height) =>
        Require(width > 0 && height > 0 && width <= MaximumDimension && height <= MaximumDimension
            && (long)width * height <= MaximumPixels, "Invalid or excessive image dimensions.");
    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidDataException(message);
    }
}
