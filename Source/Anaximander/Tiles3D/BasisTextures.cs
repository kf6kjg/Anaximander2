using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Wasmtime;

namespace Anaximander.Tiles3D {
	/// <summary>How a picture is encoded (ADR 0096): the settings the owner accepted from the trial's close-ups.</summary>
	internal enum PictureKind {
		/// <summary>A structure's colour page: UASTC level 1.</summary>
		StructurePage,
		/// <summary>A drape: UASTC level 0 with rate-distortion optimization 1, which makes its file about half as large.</summary>
		Drape,
	}

	/// <summary>A colour picture: RGBA rows from the top, the colour never multiplied by the alpha. The drapes and structure pages are opaque; the encoder, the file and the page take alpha too.</summary>
	internal sealed record RgbaPicture(int Width, int Height, byte[] Rgba);

	/// <summary>
	/// The 3D tiles' KTX2 pictures (ADR 0096), made and read by basis_universal 2.50 as its authors' own WebAssembly modules, run by Wasmtime in this process.
	/// <list type="bullet">
	/// <item><b>Same input, same bytes</b>, on any thread count and processor: WebAssembly defines every result, and a picture is cut into the same strips
	/// (<see cref="StripRows"/> rows of one mip level) whatever works on them.</item>
	/// <item><b>Contained.</b> A module sees its own memory and nothing else, so a fault in it, or a hostile file, is an exception here and never this process's end.</item>
	/// <item><b>Bounded.</b> At most <see cref="RenderParallelism.Degree"/> strips are worked on at once in the process, each by an instance of its own; cancellation
	/// is checked before each strip (about a second's work).</item>
	/// </list>
	/// The modules are files beside the application (<c>basis/</c>), fetched by <c>eng/vendor-basis.py</c> and checked against the hashes below when they are loaded.
	/// Without them <see cref="Shared"/> is null and the tiles keep their JPEG and PNG pictures.
	/// </summary>
	internal sealed class BasisTextures {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(BasisTextures));

		internal const string FolderName = "basis";
		internal const string EncoderFile = "basisu_module_st.wasm", DecoderFile = "basisu_transcoder_module_st.wasm";
		private const string EncoderHash = "6bb6dd89c28e0bc1b639da2b897781de753d5b50e6ddbbf287212182c3a2b0b8";
		private const string DecoderHash = "55d9480cca82d8d97c5a18eaf8e4debfbdc5667da6729eab5a85efc059e5a4e9";
		/// <summary>What makes the modules appear, for messages.</summary>
		internal const string FetchHint = "python3 eng/vendor-basis.py";

		/// <summary>The rows of a mip level encoded at once. A drape's optimization starts afresh at each strip, so this is part of what its bytes are.</summary>
		internal const int StripRows = 256;
		/// <summary>The most a strip's instance holds, for the memory gate: about 55 MB was measured for a strip 2048 texels wide.</summary>
		internal const long InstanceBytes = 96L << 20;
		/// <summary>The largest side read or written.</summary>
		internal const int MaxSide = 16384;
		private const int ZstandardLevel = 19;

		private readonly Engine _engine;
		private readonly Lazy<Module> _encoder, _decoder;
		private readonly ConcurrentBag<Decoder> _decoders = new();
		private static readonly Lazy<BasisTextures> Default = new(() => Open(Path.Combine(AppContext.BaseDirectory, FolderName), message => LOG.Warn(message)));

		/// <summary>The modules beside the application, or null (with one warning) when they are not there or are not the pinned ones.</summary>
		internal static BasisTextures Shared => Default.Value;

		private BasisTextures(byte[] encoder, byte[] decoder) {
			// Everything that could make a result depend on the processor is off.
			_engine = new Engine(new Config().WithOptimizationLevel(OptimizationLevel.Speed).WithRelaxedSIMD(false, false).WithCraneliftNaNCanonicalization(true)
				.WithWasmThreads(false));
			_encoder = new Lazy<Module>(() => Module.FromBytes(_engine, "basisu-encoder", encoder));
			_decoder = new Lazy<Module>(() => Module.FromBytes(_engine, "basisu-transcoder", decoder));
		}

		/// <summary>The modules in <paramref name="folder"/>, or null with a message to <paramref name="missing"/>.</summary>
		internal static BasisTextures Open(string folder, Action<string> missing) {
			byte[] Load(string name, string hash) {
				byte[] bytes = File.ReadAllBytes(Path.Combine(folder, name));
				return Convert.ToHexStringLower(SHA256.HashData(bytes)) == hash ? bytes : throw new InvalidDataException($"{name} is not the pinned file");
			}
			try {
				return new BasisTextures(Load(EncoderFile, EncoderHash), Load(DecoderFile, DecoderHash));
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or DllNotFoundException or TypeInitializationException) {
				missing?.Invoke($"The 3D tiles' pictures are written as JPEG and PNG, which take four times the graphics memory of KTX2: the texture encoder is not available ({e.Message}). "
					+ $"In a source checkout run `{FetchHint}` and build again.");
				return null;
			}
		}

		/// <summary>Whether a picture of this size can be a KTX2 one: its sides are whole blocks, as WebGL asks of a block-compressed texture.</summary>
		internal static bool Fits(int width, int height) => width >= 4 && height >= 4 && width % 4 == 0 && height % 4 == 0 && width <= MaxSide && height <= MaxSide;

		private sealed record Strip(int Picture, int Level, int Width, int Rows, byte[] Rgba, int Offset, byte[] Blocks, int BlockOffset);

		/// <summary>One picture; see <see cref="Encode(IReadOnlyList{RgbaPicture}, PictureKind, CancellationToken)"/>.</summary>
		internal byte[] Encode(RgbaPicture picture, PictureKind kind, CancellationToken cancellationToken) => Encode([picture], kind, cancellationToken)[0];

		/// <summary>
		/// The KTX2 files of <paramref name="pictures"/>: UASTC blocks for every mip level down to one texel (<see cref="NextLevel"/>), each level Zstandard-compressed.
		/// </summary>
		internal byte[][] Encode(IReadOnlyList<RgbaPicture> pictures, PictureKind kind, CancellationToken cancellationToken) {
			var levels = new List<(int Width, int Height, byte[] Blocks)>[pictures.Count];
			var strips = new List<Strip>();
			for (int p = 0; p < pictures.Count; ++p) {
				cancellationToken.ThrowIfCancellationRequested();
				var level = pictures[p];
				if (!Fits(level.Width, level.Height) || level.Rgba.Length != level.Width * level.Height * 4) throw new ArgumentException("A KTX2 picture is whole blocks of RGBA texels.");
				levels[p] = new();
				while (true) {
					int across = (level.Width + 3) / 4;
					var blocks = new byte[across * ((level.Height + 3) / 4) * Ktx2.BlockBytes];
					for (int y = 0; y < level.Height; y += StripRows)
						strips.Add(new Strip(p, levels[p].Count, level.Width, Math.Min(StripRows, level.Height - y), level.Rgba, y * level.Width * 4, blocks, y / 4 * across * Ktx2.BlockBytes));
					levels[p].Add((level.Width, level.Height, blocks));
					if (level.Width == 1 && level.Height == 1) break;
					level = NextLevel(level);
				}
			}
			// The large ones first, so that the last to finish are short.
			var order = strips.OrderByDescending(s => s.Width * s.Rows).ToList();
			int next = -1;
			Run(order.Count, cancellationToken, () => {
				Encoder encoder = null;
				try {
					for (int i; (i = Interlocked.Increment(ref next)) < order.Count;) {
						cancellationToken.ThrowIfCancellationRequested();
						encoder ??= new Encoder(_engine, _encoder.Value);
						encoder.Encode(order[i], kind);
					}
				}
				finally { encoder?.Dispose(); }
			});
			var files = new byte[pictures.Count][];
			next = -1;
			Run(files.Length, cancellationToken, () => {
				for (int p; (p = Interlocked.Increment(ref next)) < files.Length;) {
					cancellationToken.ThrowIfCancellationRequested();
					files[p] = Ktx2.Write(levels[p], ZstandardLevel, HasAlpha(pictures[p]));
				}
			});
			return files;
		}

		private static bool HasAlpha(RgbaPicture picture) {
			for (int i = 3; i < picture.Rgba.Length; i += 4) if (picture.Rgba[i] != 255) return true;
			return false;
		}

		// The workers of the whole process. One that works waits for nothing, so a wait for a place always ends.
		private static readonly object Places = new();
		private static int _workers;

		/// <summary>Runs <paramref name="work"/> on this thread, once the process has a place for it, and on as many more as have one now, at most <paramref name="items"/> in all.</summary>
		private static void Run(int items, CancellationToken cancellationToken, Action work) {
			int bound = RenderParallelism.Degree, taken;
			lock (Places) {
				while (_workers >= bound) {
					cancellationToken.ThrowIfCancellationRequested();
					Monitor.Wait(Places, 100);
				}
				taken = Math.Max(1, Math.Min(items, bound - _workers));
				_workers += taken;
			}
			try { RenderParallelism.All(taken, work); }
			finally {
				lock (Places) { _workers -= taken; Monitor.PulseAll(Places); }
			}
		}

		/// <summary>
		/// The next mip level: the mean of each 2 x 2 texels' stored values, rounded to nearest, which is what the page's card makes of a picture without levels.
		/// A side of odd length drops its last row or column.
		/// </summary>
		internal static RgbaPicture NextLevel(RgbaPicture from) {
			int width = Math.Max(1, from.Width / 2), height = Math.Max(1, from.Height / 2), right = from.Width > 1 ? 4 : 0, below = from.Height > 1 ? from.Width * 4 : 0;
			var source = from.Rgba;
			var target = new byte[width * height * 4];
			for (int y = 0; y < height; ++y) {
				int at = 2 * y * from.Width * 4, to = y * width * 4;
				for (int x = 0; x < width; ++x, at += 8, to += 4)
					for (int k = 0; k < 4; ++k)
						target[to + k] = (byte)((source[at + k] + source[at + right + k] + source[at + below + k] + source[at + below + right + k] + 2) >> 2);
			}
			return new RgbaPicture(width, height, target);
		}

		/// <summary>The first level of a KTX2 picture. Throws <see cref="InvalidDataException"/> for anything that is not one this class could have written.</summary>
		internal RgbaPicture Decode(byte[] ktx2) {
			var (width, height) = Ktx2.Size(ktx2);
			if (!_decoders.TryTake(out var decoder)) decoder = new Decoder(_engine, _decoder.Value);
			RgbaPicture picture;
			try { picture = decoder.Decode(ktx2, width, height); }
			catch { decoder.Dispose(); throw; } // whatever state it is in goes with it
			if (_decoders.Count < 4) _decoders.Add(decoder); else decoder.Dispose();
			return picture;
		}

		/// <summary>An instance of a module with a memory of its own. One thread at a time.</summary>
		private abstract class Instance : IDisposable {
			private readonly Linker _linker;
			private readonly Store _store;
			protected readonly Wasmtime.Instance Exports;
			protected readonly Memory Memory;

			protected Instance(Engine engine, Module module, string initialize) {
				_linker = new Linker(engine);
				_store = new Store(engine);
				try {
					// The module asks for the system interface, and gets one with no files, no arguments and no output.
					_linker.DefineWasi();
					_store.SetWasiConfiguration(new WasiConfiguration());
					Exports = _linker.Instantiate(_store, module);
					// A library has no main: its constructors have run when _start stops.
					try { Exports.GetAction("_start")?.Invoke(); } catch (WasmtimeException) { }
					Memory = Exports.GetMemory("memory") ?? throw new InvalidDataException("The texture module has no memory.");
					Call(() => { Exports.GetAction(initialize)(); return 0; });
				}
				catch { Dispose(); throw; }
			}

			/// <summary>A call into the module: whatever stops it is an <see cref="InvalidDataException"/>.</summary>
			protected static T Call<T>(Func<T> call) {
				try { return call(); }
				catch (WasmtimeException e) { throw new InvalidDataException($"The texture module stopped: {e.Message.Split('\n')[0]}", e); }
			}

			protected Span<byte> At(long address, long length) =>
				address > 0 && length >= 0 && length <= int.MaxValue && address + length <= Memory.GetLength() ? Memory.GetSpan(address, (int)length)
					: throw new InvalidDataException("The texture module gave no memory.");

			public void Dispose() { _store?.Dispose(); _linker?.Dispose(); }
		}

		private sealed class Encoder : Instance {
			private const int Uastc = 1, Ktx2Output = 1 << 11, Srgb = 1 << 13;
			private readonly Func<long, long> _allocate, _dataAt, _dataSize;
			private readonly Action<long> _free;
			private readonly Func<long, int, long, int, int, int, int> _setImage;
			private readonly Func<long, int, int, int, long, float, int> _compress;
			private readonly long _parameters;

			internal Encoder(Engine engine, Module module) : base(engine, module, "bu_init") {
				_allocate = Exports.GetFunction<long, long>("bu_alloc");
				_free = Exports.GetAction<long>("bu_free");
				_dataAt = Exports.GetFunction<long, long>("bu_comp_params_get_comp_data_ofs");
				_dataSize = Exports.GetFunction<long, long>("bu_comp_params_get_comp_data_size");
				_setImage = Exports.GetFunction<long, int, long, int, int, int, int>("bu_comp_params_set_image_rgba32");
				_compress = Exports.GetFunction<long, int, int, int, long, float, int>("bu_compress_texture");
				_parameters = Call(Exports.GetFunction<long>("bu_new_comp_params"));
			}

			/// <summary>Encodes a strip's texels into its place among its level's blocks.</summary>
			internal void Encode(Strip strip, PictureKind kind) => Call(() => {
				int bytes = strip.Width * strip.Rows * 4;
				long image = _allocate(bytes);
				strip.Rgba.AsSpan(strip.Offset, bytes).CopyTo(At(image, bytes));
				bool set = _setImage(_parameters, 0, image, strip.Width, strip.Rows, strip.Width * 4) != 0;
				_free(image);
				// The low bits are the UASTC level; -1 twice leaves the settings to them and to the optimization's strength.
				if (!set || _compress(_parameters, Uastc, -1, -1, (kind == PictureKind.Drape ? 0 : 1) | Ktx2Output | Srgb, kind == PictureKind.Drape ? 1 : 0) == 0)
					throw new InvalidDataException("The texture encoder refused a picture.");
				var file = At(_dataAt(_parameters), _dataSize(_parameters));
				var blocks = Ktx2.OnlyLevel(file);
				int expected = (strip.Width + 3) / 4 * ((strip.Rows + 3) / 4) * Ktx2.BlockBytes;
				if (blocks.Length != expected) throw new InvalidDataException("The texture encoder gave another size.");
				blocks.CopyTo(strip.Blocks.AsSpan(strip.BlockOffset, expected));
				return 0;
			});
		}

		private sealed class Decoder : Instance {
			private const int Rgba32 = 13;
			internal Decoder(Engine engine, Module module) : base(engine, module, "bt_init") { }

			internal RgbaPicture Decode(byte[] ktx2, int width, int height) => Call(() => {
				var allocate = Exports.GetFunction<long, long>("bt_alloc");
				var free = Exports.GetAction<long>("bt_free");
				long source = allocate(ktx2.Length), file = 0, target = 0;
				try {
					ktx2.CopyTo(At(source, ktx2.Length));
					file = Exports.GetFunction<long, int, long>("bt_ktx2_open")(source, ktx2.Length);
					int Ask(string name) => Exports.GetFunction<long, int>(name)(file);
					if (file == 0 || Ask("bt_ktx2_is_uastc_ldr_4x4") == 0 || Ask("bt_ktx2_get_width") != width || Ask("bt_ktx2_get_height") != height || Ask("bt_ktx2_start_transcoding") == 0)
						throw new InvalidDataException("Not a UASTC picture.");
					int bytes = checked(width * height * 4);
					target = allocate(bytes);
					At(target, bytes).Clear();
					var transcode = Exports.GetFunction("bt_ktx2_transcode_image_level");
					if ((int)transcode.Invoke(file, 0, 0, 0, target, width * height, Rgba32, 0, 0, 0, -1, -1, 0L) == 0) throw new InvalidDataException("A KTX2 picture cannot be decoded.");
					return new RgbaPicture(width, height, At(target, bytes).ToArray());
				}
				finally {
					if (target != 0) free(target);
					if (file != 0) Exports.GetAction<long>("bt_ktx2_close")(file);
					if (source != 0) free(source);
				}
			});
		}
	}

	/// <summary>The KTX2 container as the 3D tiles use it: one UASTC picture with its mip levels, Zstandard-compressed, sRGB as glTF's <c>KHR_texture_basisu</c> asks.</summary>
	internal static class Ktx2 {
		internal const int BlockBytes = 16;
		private const int HeaderBytes = 80, LevelBytes = 24, Zstandard = 2;
		private static ReadOnlySpan<byte> Identifier => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];
		// The basic data format descriptor of UASTC 4 x 4 (model 166), BT.709 primaries, sRGB transfer, alpha not multiplied in, 16 bytes a block, one sample: RGB, or
		// RGBA with AlphaChannel in its first word.
		private const int SampleAt = 7;
		private const uint AlphaChannel = 3u << 24;
		private static readonly uint[] Descriptor = [44, 0, 2 | 40 << 16, 166 | 1 << 8 | 2 << 16, 3 | 3 << 8, 16, 0, 127 << 16, 0, 0, uint.MaxValue];
		private static readonly byte[] Writer = [.. "KTXwriter\0Anaximander2 basis_universal 2.50\0"u8];

		/// <summary>Whether the bytes start as a KTX2 file does.</summary>
		internal static bool Is(ReadOnlySpan<byte> bytes) => bytes.Length > HeaderBytes && bytes[..12].SequenceEqual(Identifier);

		/// <summary>The file of a picture's levels (largest first), each compressed; stored smallest first, as the format asks.</summary>
		internal static byte[] Write(IReadOnlyList<(int Width, int Height, byte[] Blocks)> levels, int quality, bool alpha) {
			var packed = levels.Select(level => Compress(level.Blocks, quality)).ToArray();
			int descriptorAt = HeaderBytes + LevelBytes * levels.Count, writerAt = descriptorAt + Descriptor.Length * 4;
			int writerBytes = (4 + Writer.Length + 3) / 4 * 4;
			long at = writerAt + writerBytes;
			var file = new byte[at + packed.Sum(p => (long)p.Length)];
			void U32(long offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan((int)offset), value);
			void U64(long offset, long value) => BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan((int)offset), value);
			Identifier.CopyTo(file);
			// No Vulkan format, one byte a component, no depth, no layers, one face.
			U32(16, 1); U32(20, (uint)levels[0].Width); U32(24, (uint)levels[0].Height); U32(36, 1); U32(40, (uint)levels.Count); U32(44, Zstandard);
			U32(48, (uint)descriptorAt); U32(52, (uint)Descriptor.Length * 4); U32(56, (uint)writerAt); U32(60, (uint)writerBytes);
			for (int i = 0; i < Descriptor.Length; ++i) U32(descriptorAt + 4 * i, Descriptor[i] | (alpha && i == SampleAt ? AlphaChannel : 0));
			U32(writerAt, (uint)Writer.Length);
			Writer.CopyTo(file, writerAt + 4);
			for (int level = levels.Count - 1; level >= 0; --level) {
				int entry = HeaderBytes + LevelBytes * level;
				U64(entry, at); U64(entry + 8, packed[level].Length); U64(entry + 16, levels[level].Blocks.Length);
				packed[level].CopyTo(file, at);
				at += packed[level].Length;
			}
			return file;
		}

		private static byte[] Compress(byte[] bytes, int quality) {
			var target = new byte[System.IO.Compression.ZstandardEncoder.GetMaxCompressedLength(bytes.Length)];
			if (!System.IO.Compression.ZstandardEncoder.TryCompress(bytes, target, out int written, quality, 0)) throw new InvalidDataException("Zstandard cannot compress a picture.");
			return target[..written];
		}

		/// <summary>The blocks of the only level of the file the encoder makes of a strip, which is not compressed.</summary>
		internal static ReadOnlySpan<byte> OnlyLevel(ReadOnlySpan<byte> file) {
			if (!Is(file) || U32(file, 40) != 1 || U32(file, 44) != 0) throw new InvalidDataException("The texture encoder gave no KTX2 file.");
			long at = BinaryPrimitives.ReadInt64LittleEndian(file[HeaderBytes..]), length = BinaryPrimitives.ReadInt64LittleEndian(file[(HeaderBytes + 8)..]);
			if (at < HeaderBytes || length < 0 || length > file.Length - at) throw new InvalidDataException("The texture encoder gave a damaged KTX2 file.");
			return file.Slice((int)at, (int)length);
		}

		/// <summary>The size a KTX2 file states, after a check that it is a plain picture with its levels inside the file.</summary>
		internal static (int Width, int Height) Size(ReadOnlySpan<byte> file) {
			if (!Is(file)) throw new InvalidDataException("Not a KTX2 file.");
			uint width = U32(file, 20), height = U32(file, 24), levels = U32(file, 40);
			if (width is 0 or > BasisTextures.MaxSide || height is 0 or > BasisTextures.MaxSide || !BasisTextures.Fits((int)width, (int)height)) throw new InvalidDataException("A KTX2 picture's size is out of range.");
			if (U32(file, 12) != 0 || U32(file, 28) != 0 || U32(file, 32) != 0 || U32(file, 36) != 1 || levels is 0 or > 15 || file.Length < HeaderBytes + LevelBytes * levels)
				throw new InvalidDataException("Not a plain KTX2 picture.");
			for (int level = 0; level < levels; ++level) {
				var entry = file[(HeaderBytes + LevelBytes * level)..];
				ulong at = BinaryPrimitives.ReadUInt64LittleEndian(entry), length = BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]);
				if (at > (ulong)file.Length || length > (ulong)file.Length - at) throw new InvalidDataException("A KTX2 picture's level is not in its file.");
			}
			return ((int)width, (int)height);
		}

		private static uint U32(ReadOnlySpan<byte> file, int at) => BinaryPrimitives.ReadUInt32LittleEndian(file[at..]);
	}
}
