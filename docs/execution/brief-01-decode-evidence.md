# Brief 01 full-resolution decode evidence

Read-only implementation investigation on 2026-11-17. This establishes decoder
behavior and candidate bounds; it does **not** implement or accept stages 3/4.
Only this record and the ignored `artifacts/brief-01/decode-probe/` workspace
were written. No solution build, service, Halcyon edit, or production edit ran.

## Reproducible inputs and exact APIs

NuGet `CoreJ2K` and `CoreJ2K.Skia` 2.4.1.108 both declare source revision
`f5895ac7f8371d6cf1c23828516c66675e07a87a`. Probe assembly informational
versions confirm that revision. SkiaSharp 3.119.4 declares and reports source
revision `f568ac94dd768ef9a2f593537cfde2dd0d348ef5`.

Primary source locations, all at those revisions:

- [CoreJ2K `SKBitmapImage`, lines 20–80](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K.Skia/SKBitmapImage.cs#L20): four components become `Rgba8888`, `Unpremul`; `InstallPixels` retains and pins the supplied array. Three components become `Rgb888x`, with an independent pooled conversion buffer. Five components become RGBA using the first four, an unsuitable implicit policy for uncertain sculpt inputs.
- [CoreJ2K `InterleavedImage`, lines 184–210](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/Util/InterleavedImage.cs#L184): `As<T>()` rents scaled bytes and returns the array to `ArrayPool<byte>.Shared` in its `finally`. This conflicts with the Skia creator's retention of those bytes for one, two, or four components.
- [CoreJ2K Skia facade, lines 188–198](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K.Skia/SKBitmapJ2kExtensions.cs#L188): `FromJ2KBytes` calls `J2kImage.FromBytes` then `As<SKBitmap>()`. Its `InterleavedImage` local is not disposed; the pooled integer array waits for finalization.
- [SkiaSharp `SKBitmap`, lines 160–217](https://github.com/mono/SkiaSharp/blob/f568ac94dd768ef9a2f593537cfde2dd0d348ef5/binding/SkiaSharp/SKBitmap.cs#L160): `Copy()` retains the source alpha type but copies via a shader and canvas paint. It is not a byte-for-byte copy.
- [Halcyon `ToImage`, lines 125–146](https://github.com/HalcyonGrid/Halcyon/blob/aad4d4b7939b188eb3cadfaaae398aac55bfd6a9/InWorldz/Chattel-AssetTools/StratusAssetExtensions.cs#L125): the JPEG2000 branch calls that facade and `decoded.Copy()`; JPEG calls `SKBitmap.Decode`. The pinned revision was inspected with `git show`; the sibling working tree currently has a later HEAD and was not used as its revision authority.
- [CoreJ2K raw component API, lines 363–395](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/Util/InterleavedImage.cs#L363): `ToComponentBytes(int, Span<byte>)` scales each component independently, with no alpha multiplication. `GetSample(x,y,c)` at line 429 permits direct integer geometry samples without another full-image copy. `CopyDataTo(Span<int>)` is also public. Dispose `InterleavedImage` deterministically.

## Native probe and observed outputs

The disposable console project references existing package DLLs directly
(`CoreJ2K`/`CoreJ2K.Skia` net10.0, `SkiaSharp` net6.0), has its own
`Directory.Build.props`, and uses only its own intermediates/output. The loaded
Linux native library SHA256 is
`c8a0ee6f954bc6cf80673c34c6d6ba3345700e0ad1305172066e427954214c6b`, identical
to `SkiaSharp.NativeAssets.Linux.NoDependencies` 3.119.4's linux-x64 asset.

Reproduction from the repository root:

```sh
mise exec -- dotnet build artifacts/brief-01/decode-probe/Probe.csproj --no-restore
env LD_LIBRARY_PATH="$PWD/artifacts/smoke-publish" mise exec -- dotnet artifacts/brief-01/decode-probe/out/net11.0/Probe.dll
```

The ignored `Program.cs`, downloaded source, build output, stripped `plane.j2c`,
synthetic JPEG, and full `probe-output.txt` are disposable supporting evidence.
The initial project restore had no package dependencies. The final build passed
with zero warnings/errors. Fixtures remain unchanged.

| Fixture | Full decode / raw mismatch | `SKBitmap.Copy()` result |
| --- | --- | --- |
| `sculpts/plane-alpha-zero-16.jp2` | 16×16, RGBA8 Unpremul; every raw channel equals `GetComponentBytes` | Still reports Unpremul, but **736 RGB channels differ**, all nonzero RGB under alpha0 become zero |
| `textures/alpha-zero-rgb.jp2` | 16×16, RGBA8 Unpremul; zero mismatches | **720 RGB channels differ**, hidden RGB cleared |
| `textures/alpha-mask.jp2` | 4×4, RGBA8 Unpremul; zero mismatches; mean alpha111.75 | 12 channels differ (the four alpha0 texels lose RGB) |
| `textures/hidden-picture.jp2` | 64×64, RGBA8; exact mean RGB128 and alpha255 | Zero mismatches |
| `textures/asymmetric-repeat.jp2` | 16×16 RGBA8; zero mismatches | Zero mismatches |

Plane corner/center coordinates from raw components, also returned exactly by
the original bitmap's `GetPixel`, are:

```text
(0,0)   = (0,0,32,0)
(15,0)  = (255,0,77,0)
(0,15)  = (0,255,107,0)
(15,15) = (255,255,152,0)
(8,8)   = (136,136,96,0)
```

Every corresponding copied pixel is `(0,0,0,0)`. Therefore Halcyon `ToImage`
**cannot supply sculpt coordinate RGB under alpha0**, even though both bitmap
objects report Unpremul. The raw component scan has top-to-bottom image rows,
left-to-right columns, matching the asymmetric fixture's expected points.
This establishes decoded row orientation, not the later sculpt UV/winding policy.

Pool alias reproduction is deterministic in this process: after decoding the
plane through `FromJ2KBytes`, rent 1024 bytes from the shared byte pool and fill
them with 99. The still-live bitmap's first pixel changes:

```text
POOL_REUSE before=#00000020 after=#63636363 copy=#63636363 rentedBytes=1024
```

`SKColor` text is AARRGGBB. Immediate copying does not provide isolation against
a concurrent renter. Do not build the later stage around this facade.

The alternative `J2kImage.DecodeToImage<SKBitmap>(bytes, parameters)` 8-bit fast
path allocates its own `new byte[totalBytes]` and survived the same pool-overwrite
probe unchanged. However, >8-bit images fall back to `As<T>()` and inherit its
aliasing problem. It is a possible optimization only after strict validation of
the **decoded** component depths; the raw `InterleavedImage` route is simpler.
[Fast-path source, lines 325–347](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/J2kImage.FastPath.cs#L325).

The plane's `jp2c` payload, decoded alone as raw J2C, gives the same 16×16,
four components and first sample `(0,0,32,0)`. An owned JPEG generated from the
asymmetric PNG reports `SKCodec.Info` 16×16 Bgra8888/Opaque before bitmap
allocation; explicit RGBA8888/Unpremul `GetPixels` returns `Success` and first
pixel `(230,20,45,255)` (JPEG is lossy).

Most directly, hidden-picture reduced decode is 2×2 with mean RGB**130.5**,
whereas every exact full-resolution area average is RGB**128**. Reduced wavelet
reconstruction demonstrably fails this fixture's area-average requirement.
Never substitute `WithResolutionLevel(0)` for full-resolution accumulation.

## Bounds available in the pinned decoder

`new J2KDecoderConfiguration().WithHighestResolution()` plus per-call
`WithLimits(DecoderLimits.Strict.WithMaxPixels(...).WithMaxMemoryBytes(...)
.WithMaxTileComponents(...))`, `WithMaxDegreeOfParallelism(1)`, and
`WithCancellationToken(token)` is supported by the exact tested package.
Do not mutate `DecoderLimits.Default` process-wide to express application limits.

[DecoderLimits source](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/DecoderLimits.cs)
sets Default to 1Gpixel / 2GiB estimated memory / 4Mi tile-components and Strict
to 64Mpixel / 512MiB / 256Ki tile-components. Both presets are much larger than
a small map texture needs. Its memory figure is an **estimate**, not a process
cap: output samples×4 plus largest-tile samples×4 for `InterleavedImage`.
Caller component arrays, pools, wrapper metadata and native allocations add more.
The probe's `WithMaxPixels(1)` rejected every tested image as
`DecoderLimitException` with correct requested pixel counts, e.g.256 for16×16.

[HeaderDecoder SIZ read, lines 726–817](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/j2k/codestream/reader/HeaderDecoder.cs#L726)
checks tile×component structure before per-tile tables. Output limits run before
the image-sized output buffer, after the decode chain is constructed.
[EnforceDecoderLimits](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/J2kImage.FastPath.cs#L136)
uses final post-colorspace component counts. It does not replace preflight.

In particular, `FileFormatReader` allocates arrays using declared JP2 box
lengths (`ReadBoxPayload` at line1229 and several metadata/color readers).
A compressed-input byte cap alone does not prove such lengths fit the input.
[Pinned reader source](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/j2k/fileformat/reader/FileFormatReader.cs#L1223).

## Suggested extraction and preflight for later implementation

Use separate sculpt/color consumers of a shared bounded full-resolution decode:
`using var image = J2kImage.FromBytes(bytes, config)`. Validate returned width,
height, components and depths against preflight, then use independent component
bytes or `GetSample`. Sculpt RGB ignores alpha entirely. Color accumulates each
original pixel with area weights and RGB×alpha; publish straight RGB as
sum(RGB×alpha)/sum(alpha), area alpha as sum(alpha)/area. Count opaque/cutoff
coverage from original alpha, never from averaged alpha. Dispose before returning
immutable summaries; caller cancellation must still prevent persistence.

Suggested policy values for review, **not established runtime limits**: compressed
input ≤8MiB, each axis≤4096, pixels≤4,194,304, components limited to proven formats,
decoder estimated memory≤192MiB, tile-components≤4096, one active decode initially.
For four-component images at that pixel cap the integer image alone is64MiB;
component byte arrays add16MiB and the single full-size tile estimate adds64MiB.
Tighten sculpt dimensions/pixels separately if its chosen grid needs less.

Perform application preflight before calling either decoder:

1. Reject empty/oversized compressed input. Sniff exact JP2 signature, raw J2C
   `FF4F FF51`, or JPEG SOI; reject type/format mismatches. Use checked 64-bit
   offset, length, dimension and pixel arithmetic throughout.
2. For JP2, walk all accepted box lengths without payload allocation; handle
   8-byte/16-byte headers and length0 explicitly, require every child entirely
   inside its parent and the byte buffer, enforce box count/depth budgets, and
   locate exactly one permitted `jp2c`. Read `jp2h/ihdr` height,width,components,
   depth and cross-check against codestream SIZ. A conservative first version
   can whitelist the observed simple wrapper (`jP  `, `ftyp`, `jp2h` containing
   `ihdr`, enumerated `colr`, `cdef`, then `jp2c`), omitting unsupported palette,
   ICC, JPX and other allocation-bearing metadata explicitly. Reject duplicates,
   uncertain channel definitions and unsupported alpha association. Do not simply
   remove the wrapper: its colorspace/channel definitions may affect meaning.
3. For J2C (and the located JP2 payload), read fixed SIZ before decode. Relative
   to the first SIZ marker byte: Lsiz at+2, Rsiz+4, Xsiz+6, Ysiz+10, XOsiz+14,
   YOsiz+18, XTsiz+22, YTsiz+26, XTOsiz+30, YTOsiz+34, Csiz+38; component
   triplets start+40. Require segment length `38+3*Csiz`, complete bytes,
   positive `Xsiz-XOsiz`/`Ysiz-YOsiz`, valid tile origins/sizes, bounded axis,
   pixel and tile×component counts. Reject zero subsampling, unsupported signed
   or depth/component layouts; for initial sculpt coordinates accept proven
   unsigned RGB/RGBA8, unsubsampled channels. Complete marker/packet validation
   remains the decoder's work, under the per-call limits and cancellation.
4. For JPEG, a bounded marker walker can read SOF dimensions without pixel
   allocation: require SOI, checked segment lengths, a supported SOF and valid
   precision/components, positive bounded dimensions, and reject unresolved DNL
   dimensions. Alternatively `SKCodec.Create`/`Info` exposes bounds before
   bitmap allocation, but native header parsing still has allocations. A
   compressed-size and structural marker preflight makes that boundary clearer.
   Recheck `codec.EncodedFormat == Jpeg` and `codec.Info` before allocating an
   explicit `SKImageInfo(width,height,Rgba8888,Unpremul)`. Decode with
   `GetPixels(info,pointer,rowBytes,SKCodecOptions.Default)` and accept only
   `Success`; the convenience `SKBitmap.Decode` accepts `IncompleteInput` and
   changes Unpremul to Premul by default.

The JPEG API/source statements are pinned at
[SKBitmap decode lines 420–459](https://github.com/mono/SkiaSharp/blob/f568ac94dd768ef9a2f593537cfde2dd0d348ef5/binding/SkiaSharp/SKBitmap.cs#L420)
and [SKCodec lines 94–136](https://github.com/mono/SkiaSharp/blob/f568ac94dd768ef9a2f593537cfde2dd0d348ef5/binding/SkiaSharp/SKCodec.cs#L94).

This probe did not implement/fuzz the preflight walkers, establish hard RSS/time
bounds, exercise all JPEG variants or JP2 channel/palette/ICC encodings, or prove
later mesh winding, sampling and cache semantics. Those remain explicit stage
fixtures/review work. The verified result here is the alpha0 loss/pool alias in
the existing facade, raw-component preservation, decoded orientation, supported
resource-limit APIs, and failure of reduced decode as an exact area mean.
