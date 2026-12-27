using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using SkiaSharp;

namespace Anaximander {
	/// <summary>
	/// The 3D Tiles output on disk (ADR 0058): the only code that writes or removes files in MapTilePath's <c>3d/</c> folder. It runs inside the
	/// serialized update and the output lease (ADR 0018), like every other output write.
	/// <para>
	/// <b>Order.</b> A rendered region's tile is written under its content-addressed name and staged (<see cref="StageRegion"/>); nothing references
	/// it yet. <see cref="Commit"/> then recomposes, bottom-up, every ancestor whose children changed, each under its own content name, replaces
	/// <c>tileset.json</c> last, and only then, with an authoritative membership snapshot and under its cleanup lease, removes our content files
	/// that the new index does not name and that have been unreferenced for longer than the retention period. A reader therefore sees the old tree
	/// or the new one, and a reader that reloads the index at least once per retention period finds every file it names.
	/// </para>
	/// <para>
	/// <b>Retention</b>. When each unreferenced name was first known to be unreferenced is kept in memory only, as the injected
	/// clock's monotonic timestamp, so a wall-clock step cannot remove a file early: names a commit supersedes from that commit,
	/// and every unreferenced owned name found at construction, or later by a cleanup pass, from then. So after a restart nothing is removed
	/// sooner than the retention period after the process started. There is no manifest.
	/// </para>
	/// <para>
	/// <b>Failures.</b> The coordinator and startup call <see cref="CommitOrDefer"/>: a failed 3D commit is a warning, leaves the published
	/// index as it is and is retried by the next commit, so it never fails or stalls the 2D update.
	/// </para>
	/// <para>
	/// <b>Ownership.</b> Ours: <c>tileset.json</c> (replaced, never deleted) and non-empty regular files whose names match
	/// <see cref="Tileset.ParseName"/> or, for structure contents (ADR 0060), <see cref="Tileset.ParseStructureName"/>, and the look file of ADR 0064
	/// (<see cref="Tileset.IsEnvironmentName"/>), written before the index that names it and retained and removed as the content files are. Never touched: symbolic links, directories, empty or special files, any other name and anything outside the
	/// folder's top level. A <c>3d</c> that is a link or not a directory, or an index that is a link or not a non-empty regular file, belongs to the
	/// operator: 3D output is skipped with one warning and nothing in the folder is written or removed.
	/// </para>
	/// </summary>
	internal sealed class RegionTilesetOutput {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(RegionTilesetOutput));

		private readonly string _folder;
		private readonly string _index;
		private readonly int _maxZoom;
		private readonly int _drapePixels;
		private readonly ConcurrentDictionary<(int X, int Y), TileEntry> _staged = new();
		// What each region staged since BeginUpdate is made of, for its change record (ADR 0100).
		private readonly ConcurrentDictionary<(int X, int Y), Reuse.RegionContents> _stagedContents = new();
		private readonly TimeSpan _retain;
		private readonly TimeProvider _clock;
		// Owned names the published index does not name, each with the monotonic timestamp (TimeProvider.GetTimestamp) of when this process
		// first knew it unreferenced, so a wall-clock step cannot age it. Touched only by the constructor and Commit, which the
		// serialized update never runs concurrently.
		private readonly Dictionary<string, long> _unreferencedSince = new(StringComparer.Ordinal);
		// Region tiles whose 2D update succeeded but whose 3D commit failed: the next commit publishes them unless restaged.
		private readonly Dictionary<(int X, int Y), TileEntry> _unpublished = new();
		// A failed full rebuild is owed to the next commit.
		private bool _rebuildPending;
		// As for a rebuild: the checks of a process's first commit.
		private bool _verifyPending;
		// Monotonic timestamp of the last failed commit, null when none is deferred, and whether a skipped retry has warned since.
		private long? _deferredAt;
		private bool _stillDeferredWarned;

		/// <summary>How long a deferred 3D commit waits before it is retried with nothing new staged.</summary>
		internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);
		private Dictionary<NodeKey, TileEntry> _current;
		// The look file the published index names, or null.
		private string _environment;
		// The water normal map the published index names, or null.
		private string _waterNormal;
		// The plain ocean tile the published index names (ADR 0078), which a commit may reuse; empty when none. An index from before ADR 0078 names
		// ring and far tiles instead: they are not reusable, so they appear in no entry here but are protected through _oceanNamed.
		private List<OceanTile> _oceanCurrent = new();
		// Every ocean tile name the published index lists, the plain tile and those of earlier layouts (ring, far): all protected until an index stops
		// naming them, then kept for the retention time from that commit.
		private IReadOnlyCollection<string> _oceanNamed = Array.Empty<string>();
		// The plain ocean's colour, kept by the key of the 2D ocean tile it was made from (it is measured again only when that changes).
		private (string Key, (byte R, byte G, byte B) Colour)? _farColour;
		private int _warned;

		/// <summary>The default of <c>[Tiles3D] RetainHours</c>.</summary>
		internal static readonly TimeSpan DefaultRetention = TimeSpan.FromHours(24);

		/// <summary>The result of a commit, for the log and for tests. <c>Retained</c> counts unreferenced owned files still inside retention.
		/// <c>Failed</c>: <see cref="CommitOrDefer"/> caught a failure; the published index was not replaced and the next commit retries.</summary>
		internal sealed record Result(bool Skipped, int Nodes, int Written, int Composed, int Removed, int Retained = 0, bool Failed = false);

		/// <param name="mapTilePath">MapTilePath; the output lives in its <see cref="Tileset.FolderName"/> folder.</param>
		/// <param name="maxZoom">HighestZoomLevel: the tree has nodes at zoom 1 to this.</param>
		/// <param name="drapePixels">PixelScale: every parent tile's drape is this many pixels square. A region tile's drape is its own size
		/// (<see cref="DrapeDensity.RegionLeafPixels"/>, ADR 0067) and is scaled into a quadrant.</param>
		/// <param name="retain">How long an unreferenced content file is kept (<c>[Tiles3D] RetainHours</c>); <see cref="DefaultRetention"/> when null.</param>
		/// <param name="clock">The retention clock, read only through its monotonic timestamp; the system's when null.</param>
		internal RegionTilesetOutput(string mapTilePath, int maxZoom, int drapePixels, TimeSpan? retain = null, TimeProvider clock = null) {
			if (maxZoom < 1 || maxZoom > Tileset.MaxZoom) throw new ArgumentOutOfRangeException(nameof(maxZoom));
			if (drapePixels < 1) throw new ArgumentOutOfRangeException(nameof(drapePixels));
			if (retain is { } r && r <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retain));
			_folder = Path.Combine(Path.GetFullPath(mapTilePath), Tileset.FolderName);
			_index = Path.Combine(_folder, Tileset.IndexName);
			_maxZoom = maxZoom;
			_drapePixels = drapePixels;
			_retain = retain ?? DefaultRetention;
			_clock = clock ?? TimeProvider.System;
			_current = ReadIndex();
			SeedUnreferenced();
		}

		internal string Folder => _folder;
		/// <summary>The grid's default frame, the look file's void look (ADR 0066): the one most recently resolved; the built-in default when unset.</summary>
		internal Func<Eep.EnvironmentFrame> GridDefault { get; init; }
		/// <summary>The 3D ocean's input (ADR 0078), asked for at each commit: the 2D far ocean tile, or null for no 3D ocean (environments
		/// disabled). With none set there is no ocean.</summary>
		internal Func<OceanInput> Ocean { get; init; }
		/// <summary>The installation's look salt (ADR 0069), which keys the look values' jitter; needed once a region with an environment is staged or a
		/// look file written. Never published or logged.</summary>
		internal Eep.LookSalt LookSalt { get; init; }
		/// <summary>Tests only: called with the new index's nodes just before the index file is replaced.</summary>
		internal Action<IReadOnlyDictionary<NodeKey, TileEntry>> BeforeIndexReplaced { get; set; }
		/// <summary>Tests only: called in a parent's structure bake, with its deadline token, just before the bake.</summary>
		internal Action<NodeKey, CancellationToken> BeforeParentBake { get; set; }
		/// <summary>Tests only: called just before a parent's drape is encoded; it may throw as the encoder does.</summary>
		internal Action<NodeKey> BeforeParentDrape { get; set; }
		/// <summary>Tests only: called as a parent's composition starts, with its cancellation token, before its children are read.</summary>
		internal Action<NodeKey, CancellationToken> BeforeParentCompose { get; set; }
		/// <summary>The deadline of a parent's structure bake (ADR 0060): the render deadline, as for a region's bake.</summary>
		internal TimeSpan StructureDeadline { get; init; } = Timeout.InfiniteTimeSpan;
		/// <summary>The stop lines of a parent's structure bake; tests force a small budget.</summary>
		internal StructureLimits ParentLimits { get; init; } = StructureLimits.Production;
		/// <summary>The cell size asked for (ADR 0093): the parents' cells are its size doubled per zoom, and the index's version names it.</summary>
		internal DetailCell Detail { get; init; }
		/// <summary>Where parents without budgets (<see cref="ParentLimits"/> <see cref="StructureLimits.Unlimited"/>, ADR 0091) ask for their memory; null asks
		/// nowhere.</summary>
		internal MemoryGate Memory { get; init; }
		/// <summary>Makes the drapes and the structures' colour pages KTX2 pictures (ADR 0096); null, without the texture modules, leaves them JPEG and PNG.</summary>
		internal BasisTextures Textures { get; init; }
		/// <summary>The version this output writes in its index, its parents' cell size and pictures included.</summary>
		private string IndexVersion => Textures == null ? Tileset.VersionFor(Detail) : Tileset.VersionFor(Detail) + "-ktx2";
		/// <summary>
		/// Whether the published parents' structures were baked by this bake version for this cell size (the index's <c>asset.tilesetVersion</c>), so a
		/// parent whose children are unchanged may keep its structure.
		/// </summary>
		private bool ParentStructuresCurrent => _publishedVersion == IndexVersion;
		private string _publishedVersion;
		/// <summary>The published index as this process knows it (the one read at startup until the first commit).</summary>
		internal IReadOnlyDictionary<NodeKey, TileEntry> Current => _current;

		private enum Kind { Missing, Regular, Other }

		/// <summary>Missing; a non-empty regular file; or anything else (a link, a directory, an empty file, a FIFO, socket or device).</summary>
		private static Kind Inspect(string path) {
			var info = new FileInfo(path);
			if (info.LinkTarget != null || Directory.Exists(path)) return Kind.Other;
			if (!info.Exists) return Kind.Missing;
			if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return Kind.Other;
			return info.Length > 0 ? Kind.Regular : Kind.Other;
		}

		/// <summary>Whether the folder and index may be used; warns once per process when they belong to the operator.</summary>
		private bool Usable() {
			string reason = null;
			var folder = new DirectoryInfo(_folder);
			if (folder.LinkTarget != null) reason = $"'{_folder}' is a symbolic link";
			else if (File.Exists(_folder)) reason = $"'{_folder}' is not a directory";
			else if (Inspect(_index) == Kind.Other) reason = $"'{_index}' is not a regular file of ours";
			if (reason == null) return true;
			if (Interlocked.Exchange(ref _warned, 1) == 0) LOG.Warn($"3D tiles skipped: {reason}; it belongs to the operator and is left untouched.");
			return false;
		}

		/// <summary>Starts the retention clock now for every owned name already on disk that the published index does not name.</summary>
		private void SeedUnreferenced() {
			if (!Usable() || !Directory.Exists(_folder)) return;
			long now = _clock.GetTimestamp();
			var named = Named(_current, _environment, _waterNormal, _oceanNamed);
			try {
				foreach (string path in Directory.EnumerateFiles(_folder)) {
					string name = Path.GetFileName(path);
					if (Tileset.IsOwnedName(name) && !named.Contains(name)) _unreferencedSince.TryAdd(name, now);
				}
			}
			// A later cleanup pass starts the clock for anything missed here, which only keeps files longer.
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) { LOG.Warn($"3D tile folder cannot be listed: {e.Message}"); }
		}

		/// <summary>Every name an index names: terrain and structure contents, and its look file.</summary>
		private static HashSet<string> Named(IReadOnlyDictionary<NodeKey, TileEntry> nodes, string environment, string waterNormal, IEnumerable<string> ocean = null) {
			var named = new HashSet<string>(StringComparer.Ordinal);
			if (ocean != null) foreach (string name in ocean) named.Add(name);
			if (environment != null) named.Add(environment);
			if (waterNormal != null) named.Add(waterNormal);
			foreach (var entry in nodes.Values) {
				named.Add(entry.Name);
				if (entry.Structure != null) named.Add(entry.Structure);
				if (entry.Plants != null) named.Add(entry.Plants);
			}
			return named;
		}

		private static bool SameContent(TileEntry a, TileEntry b) => a.Name == b.Name && a.Structure == b.Structure && a.Plants == b.Plants;

		private Dictionary<NodeKey, TileEntry> ReadIndex() {
			var empty = new Dictionary<NodeKey, TileEntry>();
			if (!Usable() || Inspect(_index) != Kind.Regular) return empty;
			if (new FileInfo(_index).Length > Tileset.MaxIndexBytes) { LOG.Warn("The 3D tileset index is too large to be ours; it is ignored."); return empty; }
			try {
				byte[] bytes = File.ReadAllBytes(_index);
				var nodes = Tileset.Read(bytes);
				_publishedVersion = Tileset.ReadVersion(bytes);
				_environment = Tileset.ReadEnvironmentName(bytes);
				_waterNormal = Tileset.ReadWaterNormalName(bytes);
				_oceanCurrent = Tileset.ReadOcean(bytes);
				_oceanNamed = Tileset.ReadOceanNames(bytes);
				ReadLooks(nodes);
				return nodes;
			}
			catch (InvalidDataException e) { LOG.Warn($"The 3D tileset index cannot be read and is ignored: {e.Message}"); return empty; }
		}

		/// <summary>
		/// Gives the published region tiles their entries in the published look file, so a region carried over without a render keeps
		/// its looks in the next file. A missing or unreadable file is a warning: those regions are then listed in no look file until drawn again.
		/// </summary>
		private void ReadLooks(Dictionary<NodeKey, TileEntry> nodes) {
			if (_environment == null) return;
			string path = Path.Combine(_folder, _environment);
			try {
				if (Inspect(path) != Kind.Regular || new FileInfo(path).Length > Eep.AerialLookFile.MaxBytes) throw new InvalidDataException("missing or not a regular file of ours");
				byte[] bytes = File.ReadAllBytes(path);
				if (Tileset.Hash(bytes) != Tileset.HashOf(_environment)) throw new InvalidDataException("content does not match its name");
				foreach (var region in Eep.AerialLookFile.Read(bytes)) {
					var key = new NodeKey(1, region.X, region.Y);
					if (nodes.TryGetValue(key, out var entry)) nodes[key] = entry with { Aerial = region };
				}
			}
			catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) {
				LOG.Warn($"The 3D look file {_environment} cannot be read ({e.Message}); regions not drawn again are left out of the next one.");
			}
		}

		/// <summary>Forgets the regions staged by an earlier update that did not commit; every coordinator update starts with this.</summary>
		internal void BeginUpdate() { _staged.Clear(); _stagedContents.Clear(); }

		/// <summary>What the region tile staged at a position since <see cref="BeginUpdate"/> is made of, or null when none is.</summary>
		internal Reuse.RegionContents StagedContents(int x, int y) => _stagedContents.GetValueOrDefault((x, y));

		/// <summary>
		/// Whether a region tile of just these contents, with its looks when it has an environment, is published, staged, or waits for a failed commit to be made again (ADR 0100): then nothing needs to be done
		/// for the region, whose files are still in place.
		/// </summary>
		internal bool Holds(int x, int y, Reuse.RegionContents contents, bool looks) {
			TileEntry entry;
			if (!_staged.TryGetValue((x, y), out entry) && !_unpublished.TryGetValue((x, y), out entry) && !_current.TryGetValue(new NodeKey(1, x, y), out entry)) return false;
			return entry.Name == contents.Terrain && entry.Structure == contents.Structure && entry.Plants == contents.Plants && (entry.Aerial != null) == looks;
		}

		/// <summary>Whether every file of <paramref name="contents"/> is in the folder and holds what its name says.</summary>
		internal bool HasFiles(Reuse.RegionContents contents) => IsPublishedTerrain(contents.Terrain)
			&& (contents.Structure == null || IsPublishedStructure(contents.Structure)) && (contents.Plants == null || IsPublishedPlants(contents.Plants));

		/// <summary>
		/// Writes a region's tile from the terrain and drape it was rendered with and stages it for the next <see cref="Commit"/>. Safe to call from
		/// parallel renders. Nothing references the file until the index is replaced.
		/// </summary>
		internal void StageRegion(int x, int y, DataReader.Terrain terrain, SKBitmap drape, CancellationToken cancellationToken) =>
			StageRegion(x, y, terrain, drape, null, cancellationToken);

		/// <summary>
		/// As <see cref="StageRegion(int, int, DataReader.Terrain, SKBitmap, CancellationToken)"/>, with the region's structures (ADR 0060): a fresh
		/// bake is written under its own content name, a reused one is verified and read back for its height range; then the reuse record, if
		/// the bake allows one, is written with the name staged.
		/// </summary>
		/// <remarks>A reused production bake (ADR 0063) has no drape: its terrain content is the published one named by
		/// <see cref="RegionStructure.ReusedTerrain"/>, verified here, with the height range of the same terrain at the drape's size.</remarks>
		/// <param name="environment">The region's resolved environment field the drape was drawn with (ADR 0064: its look file entry); null with
		/// environments disabled.</param>
		/// <param name="water">The drape's water data (ADR 0068): with a submerged texel, the tile carries view-dependent water; null
		/// otherwise (environments disabled, the classic drape), and the tile is as before.</param>
		internal void StageRegion(int x, int y, DataReader.Terrain terrain, SKBitmap drape, RegionStructure structure, CancellationToken cancellationToken,
				Eep.EnvironmentField environment = null, DrapeWater water = null) {
			cancellationToken.ThrowIfCancellationRequested();
			if (!Usable()) return;
			var key = new NodeKey(1, x, y);
			TileEntry entry;
			var aerial = Eep.AerialRegion.From(x, y, environment, terrain.TerrainHeightMin, terrain.WaterHeight,
				LookSalt ?? (environment == null ? null : throw new InvalidOperationException("Look values need the installation's look salt.")));
			if (drape != null) {
				bool waterTile = water is { Bed: not null } && water.Width == drape.Width && water.Height == drape.Height && water.Any;
				var mesh = TileMesh.ForRegion(terrain, drape.Width, drape.Height);
				entry = WriteContent(key, mesh, waterTile ? WaterTile(mesh, drape, water, terrain, aerial, cancellationToken) : Glb.Write(mesh, EncodeDrape(drape, Textures, cancellationToken)), cancellationToken);
			}
			else if (structure is { Reused: true, ReusedTerrain: string terrainName }) {
				if (Tileset.ParseName(terrainName) != key) throw new IOException($"The reused 3D tile {terrainName} belongs to another node.");
				if (!IsPublishedTerrain(terrainName)) throw new IOException($"The reused 3D tile {terrainName} is no longer published.");
				var (min, max) = TileMesh.ForRegion(terrain, DrapeDensity.RegionLeafPixels, DrapeDensity.RegionLeafPixels).HeightRange();
				entry = new TileEntry(terrainName, min, max);
			}
			else throw new ArgumentNullException(nameof(drape), "A region's 3D tile needs its drape or a reused terrain content.");
			string structureName = null;
			StructureBounds? bounds = null;
			double structureError = 0;
			if (structure?.Mesh != null) {
				structureName = WriteStructureContent(key, structure.Mesh, cancellationToken);
				bounds = structure.Mesh.Bounds();
				structureError = structure.Mesh.Error;
			}
			else if (structure is { Reused: true, ReusedName: string reused }) {
				// The baker reuses only a name of this node; anything else is a defect, isolated as any staging failure. Its extent and
				// error come from its record; the baker verified the file.
				if (Tileset.ParseStructureName(reused) != key) throw new IOException($"The reused 3D structure {reused} belongs to another node.");
				if (structure.ReusedBounds is not { } recorded) throw new IOException($"The reused 3D structure {reused} has no recorded extent.");
				if (!IsPublishedStructure(reused)) throw new IOException($"The reused 3D structure {reused} is no longer published.");
				structureName = reused;
				bounds = recorded;
				structureError = structure.ReusedError;
			}
			if (bounds is { } b) entry = WithStructure(entry, key, structureName, b, structureError);
			// The region's plants (ADR 0080): a fresh content is written under its own name; a reused one is the published one its bake recorded.
			string plantsName = null;
			StructureBounds? plantsExtent = null;
			if (structure?.Plants != null) {
				if (structure.PlantsBounds is not { } plantBounds) throw new ArgumentException("A plant content needs its extent.", nameof(structure));
				plantsName = WriteOwned(Tileset.PlantsNameFor(key, structure.Plants), structure.Plants, "plant content", cancellationToken);
				plantsExtent = plantBounds;
				entry = WithPlants(entry, key, plantsName, plantBounds);
			}
			else if (structure is { Reused: true, ReusedPlants: string reusedPlants }) {
				if (Tileset.ParsePlantsName(reusedPlants) != key) throw new IOException($"The reused 3D plant content {reusedPlants} belongs to another node.");
				if (structure.ReusedPlantsBounds is not { } recorded) throw new IOException($"The reused 3D plant content {reusedPlants} has no recorded extent.");
				if (!IsPublishedPlants(reusedPlants)) throw new IOException($"The reused 3D plant content {reusedPlants} is no longer published.");
				plantsName = reusedPlants;
				plantsExtent = recorded;
				entry = WithPlants(entry, key, plantsName, recorded);
			}
			entry = entry with { Aerial = aerial };
			cancellationToken.ThrowIfCancellationRequested();
			_staged[(x, y)] = entry;
			_stagedContents[(x, y)] = new Reuse.RegionContents(entry.Name, structureName, bounds, structureError, plantsName, plantsExtent);
			// The tile is staged now: a record that cannot be written costs only a bake at the next run.
			try { structure?.Commit(entry.Name, structureName, plantsName, cancellationToken); }
			catch (Exception e) when (!cancellationToken.IsCancellationRequested) {
				LOG.Warn($"3D tile of the region at {x},{y} is staged, but its structure reuse record was not written; it is baked again next time: {e.Message}", e);
			}
		}

		/// <summary>An entry with its node's structure: its name, error, and its extent and height range joined to the terrain's.</summary>
		private static TileEntry WithStructure(TileEntry entry, NodeKey key, string structure, StructureBounds bounds, double error) =>
			entry with {
				Structure = structure, MinUp = Math.Min(entry.MinUp, bounds.MinUp), MaxUp = Math.Max(entry.MaxUp, bounds.MaxUp), StructureError = error,
				Reach = (entry.Reach ?? Extent.Square(key.Size)).Union(bounds.Reach) is var reach && reach != Extent.Square(key.Size) ? reach : null,
			};

		/// <summary>An entry with its node's plant content (ADR 0080): its name, and its extent and height range joined to the entry's.</summary>
		private static TileEntry WithPlants(TileEntry entry, NodeKey key, string plants, StructureBounds bounds) =>
			entry with {
				Plants = plants, MinUp = Math.Min(entry.MinUp, bounds.MinUp), MaxUp = Math.Max(entry.MaxUp, bounds.MaxUp),
				Reach = (entry.Reach ?? Extent.Square(key.Size)).Union(bounds.Reach) is var reach && reach != Extent.Square(key.Size) ? reach : null,
			};

		/// <summary>Whether <paramref name="name"/> is one of our plant content names (ADR 0080) with a regular file in the folder whose content matches it.</summary>
		internal bool IsPublishedPlants(string name) => Tileset.ParsePlantsName(name) != null && IsPublished(name);

		/// <summary>Whether <paramref name="name"/> is one of our structure names with a regular file in the folder whose content matches it.</summary>
		internal bool IsPublishedStructure(string name) => Tileset.ParseStructureName(name) != null && IsPublished(name);

		/// <summary>Whether <paramref name="name"/> is one of our terrain content names with a regular file in the folder whose content matches it.</summary>
		internal bool IsPublishedTerrain(string name) => Tileset.ParseName(name) != null && IsPublished(name);

		/// <summary>
		/// Whether the region tile at a position has structures and all of its files are in place: what a region whose 3D bake is skipped for want of memory keeps
		/// (ADR 0091 amended 2026-12-22). It is the tile the next commit publishes with nothing staged there.
		/// </summary>
		internal bool HasStructures(int x, int y) =>
			(_unpublished.TryGetValue((x, y), out var entry) || _current.TryGetValue(new NodeKey(1, x, y), out entry)) && entry.Structure != null
			&& IsPublishedTerrain(entry.Name) && IsPublishedStructure(entry.Structure) && (entry.Plants == null || IsPublishedPlants(entry.Plants));

		// Files verified in this process, by name, with the length and write time they were verified at: a file is hashed once,
		// and again only when it has changed.
		private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written)> _verified = new(StringComparer.Ordinal);

		private bool IsPublished(string name) {
			string path = Path.Combine(_folder, name);
			try {
				if (Inspect(path) != Kind.Regular) return false;
				var info = new FileInfo(path);
				var stamp = (info.Length, info.LastWriteTimeUtc);
				if (_verified.TryGetValue(name, out var known) && known == stamp) return true;
				if (Tileset.Hash(File.ReadAllBytes(path)) != Tileset.HashOf(name)) return false;
				_verified[name] = stamp;
				return true;
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
		}

		/// <summary>Whether 3D output can be written at all (the folder and index are not the operator's); warns once when not.</summary>
		internal bool CanWrite => Usable();

		/// <summary>
		/// Renders a region's drape with <paramref name="render"/> and stages its tile, isolated from the 2D update (ADR 0058).
		/// Nothing is rendered when 3D output cannot be written. A failure other than the caller's cancellation (a database read, the drape's own
		/// deadline, a file error) is logged as a warning naming the region and leaves its published 3D tile as it is; the caller's cancellation
		/// propagates. A bake skipped for want of memory (<see cref="BakeMemoryException"/>) leaves the published tile too; it has logged its own warning. Returns whether the region was staged.
		/// </summary>
		internal System.Threading.Tasks.Task<bool> StageRegionAsync(int x, int y, string region,
				Func<CancellationToken, System.Threading.Tasks.Task<(DirectBitmap Drape, DataReader.Terrain Terrain)>> render, CancellationToken cancellationToken) =>
			StageRegionAsync(x, y, region, async ct => {
				var (drape, terrain) = await render(ct).ConfigureAwait(false);
				return (drape, terrain, (RegionStructure)null, (Eep.EnvironmentField)null);
			}, cancellationToken);

		/// <summary>As the drape-only overload, with the region's structures from the same render (ADR 0060).</summary>
		internal System.Threading.Tasks.Task<bool> StageRegionAsync(int x, int y, string region,
				Func<CancellationToken, System.Threading.Tasks.Task<(DirectBitmap Drape, DataReader.Terrain Terrain, RegionStructure Structure)>> render,
				CancellationToken cancellationToken) =>
			StageRegionAsync(x, y, region, async ct => {
				var (drape, terrain, structure) = await render(ct).ConfigureAwait(false);
				return (drape, terrain, structure, (Eep.EnvironmentField)null);
			}, cancellationToken);

		/// <summary>As the drape-only overload, with the region's structures from the same render (ADR 0060) and the environment field it was
		/// drawn with; the same isolation applies to all.</summary>
		internal async System.Threading.Tasks.Task<bool> StageRegionAsync(int x, int y, string region,
				Func<CancellationToken, System.Threading.Tasks.Task<(DirectBitmap Drape, DataReader.Terrain Terrain, RegionStructure Structure, Eep.EnvironmentField Environment)>> render,
				CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			if (!CanWrite) return false;
			try {
				var (drape, terrain, structure, environment) = await render(cancellationToken).ConfigureAwait(false);
				using (drape) StageRegion(x, y, terrain, drape?.Bitmap, structure, cancellationToken, environment, drape?.Water);
				return true;
			}
			catch (BakeMemoryException) { return false; }
			catch (Exception e) when (!cancellationToken.IsCancellationRequested) {
				LOG.Warn($"3D tile of region {region} at {x},{y} not updated; its published 3D tile is kept: {e.Message}", e);
				return false;
			}
		}

		/// <summary>A drape's bytes: KTX2 (ADR 0096) by <paramref name="textures"/>, or, without it or for a drape that is not whole blocks, <see cref="EncodeDrape(SKBitmap)"/>'s.</summary>
		internal static byte[] EncodeDrape(SKBitmap bitmap, BasisTextures textures, CancellationToken cancellationToken) {
			if (textures == null || !BasisTextures.Fits(bitmap.Width, bitmap.Height)) return EncodeDrape(bitmap);
			var rgba = new byte[bitmap.Width * bitmap.Height * 4];
			var pixels = new PixelAccess(bitmap);
			for (int y = 0, to = 0; y < bitmap.Height; ++y)
				foreach (uint stored in pixels.Row(y)) {
					var c = pixels.Read(stored);
					rgba[to++] = c.Red; rgba[to++] = c.Green; rgba[to++] = c.Blue; rgba[to++] = 255;
				}
			return textures.Encode(new RgbaPicture(bitmap.Width, bitmap.Height, rgba), PictureKind.Drape, cancellationToken);
		}

		/// <summary>
		/// A parent's drape by <see cref="EncodeDrape(SKBitmap, BasisTextures, CancellationToken)"/>, or as a JPEG, with a warning, when the encoder fails on it: a parent's failure would put off the whole
		/// 3D commit, and on a first render there would be no tileset at all. The node has its KTX2 picture again when it is next composed. A region's failed picture costs that region alone, which keeps
		/// its published tile and is tried again, so it has no such way out.
		/// </summary>
		private byte[] EncodeParentDrape(NodeKey parent, SKBitmap drape, CancellationToken cancellationToken) {
			try {
				BeforeParentDrape?.Invoke(parent);
				return EncodeDrape(drape, Textures, cancellationToken);
			}
			catch (Exception e) when (e is not OperationCanceledException) {
				cancellationToken.ThrowIfCancellationRequested();
				LOG.Warn($"The ground picture of 3D node {parent.Zoom}-{parent.X}-{parent.Y} is written as JPEG, which takes four times the graphics memory: the texture encoder failed on it ({e.Message}).", e);
				return EncodeDrape(drape);
			}
		}

		/// <summary>A drape's bytes without the texture encoder (ADR 0067): JPEG at <see cref="DrapeDensity.JpegQuality"/>, by Skia. A drape is opaque, so no alpha is lost. A parent
		/// reads its children's decoded drapes, so the loss is taken once more per level (measured on the development grid: mean CIEDE2000 1.3 at a region
		/// tile against its lossless drape).</summary>
		internal static byte[] EncodeDrape(SKBitmap bitmap) {
			using var image = SKImage.FromBitmap(bitmap);
			using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, DrapeDensity.JpegQuality) ?? throw new InvalidDataException("Skia cannot encode JPEG.");
			return encoded.ToArray();
		}

		/// <summary>
		/// A picture's texels outside the submerged ones filled from them (ADR 0068): every other texel takes the colour of the nearest
		/// submerged one (a breadth-first fill, 4-neighbour, in a fixed order), so neither filtering nor mipmaps bring land values into the water's edge.
		/// Since ADR 0078 only the water property image is filled; the baked water picture is not shipped.
		/// </summary>
		internal static SKBitmap WaterImage(SKBitmap drape, bool[] submerged) {
			int width = drape.Width, height = drape.Height;
			var image = PixelAccess.Copy(drape) ?? throw new InvalidDataException("Cannot copy the drape.");
			var source = new int[width * height];
			Array.Fill(source, -1);
			var queue = new Queue<int>();
			for (int i = 0; i < source.Length; ++i) if (submerged[i]) { source[i] = i; queue.Enqueue(i); }
			while (queue.Count > 0) {
				int i = queue.Dequeue(), x = i % width, y = i / width;
				void Visit(int n) { if (source[n] < 0) { source[n] = source[i]; queue.Enqueue(n); } }
				if (x > 0) Visit(i - 1);
				if (x + 1 < width) Visit(i + 1);
				if (y > 0) Visit(i - width);
				if (y + 1 < height) Visit(i + width);
			}
			// The copy through the pixel memory (ADR 0085), exactly as Skia's GetPixel and SetPixel would make it.
			var from = new PixelAccess(drape);
			var to = new PixelAccess(image, write: true);
			for (int i = 0; i < source.Length; ++i)
				if (source[i] >= 0 && source[i] != i) to.Set(i % width, i / width, from.Get(source[i] % width, source[i] / width));
			to.Changed();
			return image;
		}

		/// <summary>A parent's composed water property image, made when a child has water; disposed with the composition.</summary>
		private sealed class ParentWater : IDisposable {
			internal SKBitmap Property { get; set; }
			/// <summary>The children's property pictures, drawn into <see cref="Property"/> once every child's depth range is known.</summary>
			internal List<ChildProperty> Children { get; } = new();
			public void Dispose() { Property?.Dispose(); foreach (var child in Children) child.Picture.Dispose(); }
		}

		/// <param name="Range">The depth range the child's file states, or null.</param>
		private sealed record ChildProperty(SKBitmap Picture, SKRect Target, SKSamplingOptions Sampling, double? Range);

		/// <summary>
		/// The depth range of a parent's property picture from its children's (ADR 0076 amended 2026-12-21): the largest stated, or 64 m where none is. A
		/// child that states none and has a saturated code is 64 m deep or deeper, and nothing says how deep (a tile written before ranges were stated):
		/// the parent then states none either, so that child's codes keep that meaning and the page never takes 64 m for its bed.
		/// </summary>
		internal static double ParentRange(IReadOnlyList<(SKBitmap Picture, double? Range)> children) {
			double range = Eep.WaterView.DepthRange;
			foreach (var child in children) range = Math.Max(range, child.Range ?? 0);
			if (range <= Eep.WaterView.DepthRange) return range;
			foreach (var child in children) {
				if (child.Range != null) continue;
				var pixels = new PixelAccess(child.Picture);
				for (int y = 0; y < pixels.Height; ++y)
					foreach (uint stored in pixels.Row(y)) if (pixels.Read(stored).Red == 255) return Eep.WaterView.DepthRange;
			}
			return range;
		}

		/// <summary>A property picture with its depth codes in another range (red alone changes), or null where they are in it already. In a smaller range a
		/// deeper bed saturates.</summary>
		internal static SKBitmap Recoded(SKBitmap picture, double from, double to) {
			if (from == to) return null;
			var codes = new byte[256];
			for (int c = 0; c < 256; ++c) codes[c] = Eep.WaterView.DepthCode(Eep.WaterView.DepthOf(c / 255d, from), to);
			var recoded = new SKBitmap(new SKImageInfo(picture.Width, picture.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
			var source = new PixelAccess(picture);
			var target = new PixelAccess(recoded, write: true);
			for (int y = 0; y < source.Height; ++y) {
				var read = source.Row(y);
				var written = target.Row(y);
				for (int x = 0; x < read.Length; ++x) {
					var c = source.Read(read[x]);
					written[x] = target.Write(new SKColor(codes[c.Red], c.Green, c.Blue, c.Alpha));
				}
			}
			target.Changed();
			return recoded;
		}

		/// <summary>The mean of a picture's texels, as display bytes (the colour of the flat water, ADR 0078). With <paramref name="inside"/>, only the
		/// texels it marks. Null when no texel is counted.</summary>
		internal static (byte R, byte G, byte B)? MeanColour(SKBitmap bitmap, bool[] inside = null) {
			long red = 0, green = 0, blue = 0, count = 0;
			var pixels = new PixelAccess(bitmap);
			for (int y = 0; y < pixels.Height; ++y) {
				var row = pixels.Row(y);
				for (int x = 0; x < row.Length; ++x) {
					if (inside != null && !inside[y * pixels.Width + x]) continue;
					var c = pixels.Read(row[x]);
					red += c.Red; green += c.Green; blue += c.Blue; ++count;
				}
			}
			return count == 0 ? null : MeanOf(new[] { (red, green, blue, count) });
		}

		/// <summary>The mean colour of sums: each entry holds the sum of its texels' channels and their count; the result is the channel's total over the total count.</summary>
		private static (byte R, byte G, byte B) MeanOf(IEnumerable<(long Red, long Green, long Blue, long Count)> sums) {
			long red = 0, green = 0, blue = 0, count = 0;
			foreach (var (r, g, b, n) in sums) { red += r; green += g; blue += b; count += n; }
			byte Mean(long total) => (byte)Math.Clamp((total + count / 2) / count, 0, 255);
			return (Mean(red), Mean(green), Mean(blue));
		}

		/// <summary>A region tile with view-dependent water: the bed, the water's flat colour (the mean of the drape's baked water on the
		/// submerged texels, ADR 0078) and the property image; and the water's side panes where it stands above what lies across an edge (ADR 0068),
		/// in the same flat colour.</summary>
		private byte[] WaterTile(TileMesh mesh, SKBitmap drape, DrapeWater water, DataReader.Terrain terrain, Eep.AerialRegion aerial, CancellationToken cancellationToken) {
			// Panes only where the tile has a look (as before ADR 0078, when the look coloured their ramp).
			if (aerial != null && water.Across != null) mesh.AddRegionPanes(TileMesh.RegionHeights(terrain), terrain.WaterHeight, water.Across);
			var colour = MeanColour(drape, water.Submerged) ?? throw new InvalidDataException("A water tile has no submerged texel.");
			return Glb.WriteWater(mesh, EncodeDrape(water.Bed, Textures, cancellationToken), colour, new WaterProperty(water.Width, water.Height, water.Depth, water.Lit, water.Sun), water.Range);
		}

		/// <summary>
		/// A parent's water side panes: along each side of every region cell with water and a look, where the water
		/// stands above what lies across (the neighbour region's water from its look file entry, or <see cref="TileMesh.DefaultWaterHeight"/> where no
		/// region is published, and the parent's own surface at the edge). They are flat-coloured in the file (ADR 0078), so no look colours them. Returns
		/// how many pane segments were added.
		/// </summary>
		internal static int AddParentPanes(NodeKey parent, TileMesh mesh, double[] heights, double[] waterCells, int cells,
				IReadOnlyDictionary<NodeKey, TileEntry> next) {
			if (cells < 1 || cells > TileMesh.GridSize - 1) return 0;
			int n = (TileMesh.GridSize - 1) / cells;
			double spacing = parent.Size / (TileMesh.GridSize - 1);
			Eep.AerialRegion RegionAt(int i, int j) => next.TryGetValue(new NodeKey(1, parent.X + i, parent.Y + j), out var e) ? e.Aerial : null;
			int added = 0;
			for (int j = 0; j < cells; ++j)
				for (int i = 0; i < cells; ++i) {
					if (double.IsNaN(waterCells[j * cells + i]) || RegionAt(i, j) == null) continue;
					double water = waterCells[j * cells + i];
					for (int edge = 0; edge < 4; ++edge) {
						var (di, dj) = edge switch { 0 => (1, 0), 1 => (-1, 0), 2 => (0, 1), _ => (0, -1) };
						double level;
						if (!next.TryGetValue(new NodeKey(1, parent.X + i + di, parent.Y + j + dj), out var neighbour)) level = TileMesh.DefaultWaterHeight;
						else if (neighbour.Aerial != null) level = neighbour.Aerial.Water / 256d;
						else continue; // A neighbour drawn without environments: its water is not known here.
						var points = new List<(double, double)>(n + 1);
						var floor = new List<double>(n + 1);
						for (int k = 0; k <= n; ++k) {
							var (gx, gy) = edge switch { 0 => ((i + 1) * n, j * n + k), 1 => (i * n, j * n + k), 2 => (i * n + k, (j + 1) * n), _ => (i * n + k, j * n) };
							points.Add((gx * spacing, gy * spacing));
							double ground = heights[gy * TileMesh.GridSize + gx];
							floor.Add(double.IsNaN(ground) ? level : Math.Max(ground, level));
						}
						added += mesh.AddPanes(points, floor, water);
					}
				}
			return added;
		}

		/// <summary>Whether texel (<paramref name="px"/>, <paramref name="py"/>) of a parent's <paramref name="pixels"/>-wide picture (row 0 north)
		/// lies in a region cell with water.</summary>
		internal static bool[] WaterTexels(double[] waterCells, int cells, int pixels) {
			var mask = new bool[pixels * pixels];
			for (int py = 0; py < pixels; ++py)
				for (int px = 0; px < pixels; ++px) {
					int i = Math.Min(px * cells / pixels, cells - 1), j = cells - 1 - Math.Min(py * cells / pixels, cells - 1);
					mask[py * pixels + px] = !double.IsNaN(waterCells[j * cells + i]);
				}
			return mask;
		}

		/// <summary>Writes a tile under its content name unless a regular file with that name and hash is already there.</summary>
		private TileEntry WriteContent(NodeKey key, TileMesh mesh, byte[] bytes, CancellationToken cancellationToken) {
			string name = Tileset.NameFor(key, bytes);
			string path = Path.Combine(_folder, name);
			var (min, max) = mesh.HeightRange();
			var entry = new TileEntry(name, min, max);
			switch (Inspect(path)) {
				case Kind.Other: throw new IOException($"The 3D tile name '{path}' is taken by a link, directory or special file; remove it to let 3D output continue.");
				case Kind.Regular:
					if (Tileset.Hash(File.ReadAllBytes(path)) == Tileset.HashOf(name)) return entry;
					break; // Ours by name, but damaged: replaced below.
			}
			Directory.CreateDirectory(_folder);
			AtomicFile.Write(path, stream => stream.Write(bytes), cancellationToken);
			return entry;
		}

		/// <summary>About what encoding a structure's pages takes at most (ADR 0096): an instance for each strip worked on at once, and a batch of pictures with their levels.</summary>
		private static long EncodingBytes(StructureMesh mesh) {
			long texels = 0, largest = 0;
			foreach (var page in mesh.Pages ?? []) { texels += (long)page.Width * page.Height; largest = Math.Max(largest, (long)page.Width * page.Height); }
			long strips = Math.Min(RenderParallelism.Degree, texels / (BasisTextures.StripRows * 256) + 1);
			return strips * BasisTextures.InstanceBytes + Math.Min(texels, 8 * largest) * 8;
		}

		/// <summary>Writes a structure content under its content name unless a regular file with that name and hash is already there.</summary>
		private string WriteStructureContent(NodeKey key, StructureMesh mesh, CancellationToken cancellationToken) {
			byte[] bytes;
			// A composition's lease covers its encoding; a region's bake has given its own back.
			using (var lease = key.Zoom == 1 && ParentLimits.IsUnlimited && Textures != null ? Memory?.Open($"The pictures of the 3D node {key.Zoom}-{key.X}-{key.Y}") : null) {
				lease?.ReserveAsync(EncodingBytes(mesh), cancellationToken).GetAwaiter().GetResult();
				bytes = Glb.WriteStructure(mesh, Textures, cancellationToken);
			}
			string name = Tileset.StructureNameFor(key, bytes);
			string path = Path.Combine(_folder, name);
			switch (Inspect(path)) {
				case Kind.Other: throw new IOException($"The 3D structure name '{path}' is taken by a link, directory or special file; remove it to let 3D output continue.");
				case Kind.Regular:
					if (Tileset.Hash(File.ReadAllBytes(path)) == Tileset.HashOf(name)) return name;
					break; // Ours by name, but damaged: replaced below.
			}
			Directory.CreateDirectory(_folder);
			AtomicFile.Write(path, stream => stream.Write(bytes), cancellationToken);
			return name;
		}

		/// <summary>
		/// Publishes the regions staged since <see cref="BeginUpdate"/> and recomposes the ancestors that changed (every ancestor when
		/// <paramref name="rebuildAll"/>), then replaces the index and cleans up as the class comment describes.
		/// </summary>
		/// <param name="members">The positions of every current member with a known location, offline members too.</param>
		/// <param name="authoritative">The membership snapshot may drop absent positions and authorize removals.</param>
		/// <param name="cleanupLease">Takes the database's cleanup lease (ADR 0011) for the removals.</param>
		/// <param name="verify">Check every published file this commit would keep (the first commit of a process, ADR 0100): a region tile that is damaged is left out of the tree
		/// as in a full rebuild, and a parent that is damaged, or whose structures an earlier commit could not bake, is composed again. With parents of another version all are.</param>
		internal Result Commit(IReadOnlySet<(int X, int Y)> members, bool authoritative, bool rebuildAll, Func<IDisposable> cleanupLease,
				CancellationToken cancellationToken, bool verify = false) {
			cancellationToken.ThrowIfCancellationRequested();
			if (!Usable()) return new Result(true, _current.Count, 0, 0, 0);
			verify |= _verifyPending;
			rebuildAll |= _rebuildPending || verify && !ParentStructuresCurrent;
			var old = _current;
			var next = new Dictionary<NodeKey, TileEntry>();
			// Region tiles: staged now, else left unpublished by a failed commit, else as published; without an authoritative snapshot nothing
			// published is dropped. Written or composed for this commit: a read failure on these fails it; others were carried over.
			var fresh = new HashSet<NodeKey>();
			var regions = new Dictionary<(int X, int Y), TileEntry>();
			foreach (var (position, entry) in _unpublished) {
				if (_staged.ContainsKey(position)) continue; // Restaged since: the newer tile wins, unverified old one or not.
				if (Verified(entry)) regions[position] = entry;
				else LOG.Warn($"3D tile {entry.Name} left unpublished by a failed commit is missing or damaged; its region keeps its published 3D tile.");
			}
			foreach (var (position, entry) in _staged) regions[position] = entry;
			foreach (var (position, entry) in regions)
				if (!authoritative || members.Contains(position)) { next[new NodeKey(1, position.X, position.Y)] = entry; fresh.Add(new NodeKey(1, position.X, position.Y)); }
			foreach (var (key, entry) in old) {
				if (key.Zoom != 1 || next.ContainsKey(key) || (authoritative && !members.Contains((key.X, key.Y)))) continue;
				// A full rebuild re-verifies carried-over region tiles too, so damage from outside never stays published.
				if ((rebuildAll || verify) && !Verified(entry)) {
					LOG.Warn($"3D tile {entry.Name} is missing or damaged; it is left out of the tree until its region is drawn again.");
					continue;
				}
				next[key] = entry;
			}
			int written = regions.Count;
			var dirty = new HashSet<NodeKey>();
			foreach (var key in old.Keys.Where(k => k.Zoom == 1).Union(next.Keys.Where(k => k.Zoom == 1)))
				if (!old.TryGetValue(key, out var a) || !next.TryGetValue(key, out var b) || !SameContent(a, b)) dirty.Add(key);
			int composed = 0;
			var dirtyRegions = dirty.Where(k => k.Zoom == 1).Select(k => (k.X, k.Y)).ToHashSet();
			for (int zoom = 2; zoom <= _maxZoom; ++zoom) {
				var parents = next.Keys.Where(k => k.Zoom == zoom - 1).Select(k => k.Parent).ToHashSet().OrderBy(k => k).ToList();
				// A changed region just outside the parent changes the panes along its edge. Whether a parent is recomposed
				// depends only on the levels below, which are finished, so it is known for the whole level at once.
				var recompose = parents.Select(parent => rebuildAll || !old.TryGetValue(parent, out var was) || verify && (was.StaleStructure || was.StructureFailures > 0 || !Verified(was)) || parent.Children().Any(dirty.Contains) || RingChanged(parent, dirtyRegions)).ToArray();
				// ADR 0085: the level's compositions run at once, then merge here in this order, so the tree, the names and the index are a serial run's.
				var composedAhead = RenderParallelism.Degree > 1 && recompose.Count(r => r) > 1 ? ComposeLevel(parents, recompose, old, next, dirty, fresh, cancellationToken) : null;
				var invalid = new bool[parents.Count];
				for (int i = 0; i < parents.Count; ++i) {
					var parent = parents[i];
					cancellationToken.ThrowIfCancellationRequested();
					if (!recompose[i]) { next[parent] = old[parent]; continue; }
					TileEntry entry;
					if (composedAhead != null && !invalid[i] && !ReferenceEquals(composedAhead[i], Deferred)) entry = composedAhead[i];
					else {
						// The serial composition: a parent with a child that cannot be read (which may rebuild it or drop what lies below it), or one
						// whose ring lost a region to such a drop since it was composed ahead.
						var dropsBelow = new List<NodeKey>();
						entry = Compose(parent, old, next, dirty, fresh, ref composed, cancellationToken, removed: dropsBelow);
						var dropped = dropsBelow.Where(k => k.Zoom == 1).Select(k => (k.X, k.Y)).ToHashSet();
						if (composedAhead != null && dropped.Count > 0)
							for (int later = i + 1; later < parents.Count; ++later) invalid[later] |= RingChanged(parents[later], dropped);
					}
					if (entry == null) { dirty.Add(parent); continue; }
					next[parent] = entry;
					fresh.Add(parent);
					composed++;
					if (!old.TryGetValue(parent, out var was) || !SameContent(was, entry)) dirty.Add(parent);
				}
				// A parent that lost every child is gone; its own parent must notice.
				foreach (var key in old.Keys.Where(k => k.Zoom == zoom && !next.ContainsKey(k))) dirty.Add(key);
			}
			cancellationToken.ThrowIfCancellationRequested();
			// The look file from the published region leaves, before the index that names it.
			string environment = WriteLooks(next, cancellationToken);
			// The water normal map with the look file: the page's water needs both.
			string waterNormal = environment == null ? null : WriteOwned(Tileset.WaterNormalNameFor(WaterNormalTexture.Bytes), WaterNormalTexture.Bytes, "water normal map", cancellationToken);
			// The 3D ocean (ADR 0070): with the look file, since the page's ocean shading reads the void's look from it.
			var ocean = BuildOcean(next, members, environment, cancellationToken);
			byte[] index = Tileset.Write(next, _maxZoom, environment, waterNormal, ocean, IndexVersion);
			Directory.CreateDirectory(_folder);
			BeforeIndexReplaced?.Invoke(next);
			// Parent last: every file it names is complete on disk.
			AtomicFile.WriteIfDifferent(_index, index, cancellationToken);
			string oldEnvironment = _environment, oldWaterNormal = _waterNormal;
			var oldOcean = _oceanNamed;
			_oceanCurrent = ocean ?? new List<OceanTile>();
			_oceanNamed = _oceanCurrent.Select(t => t.Name).ToList();
			_current = next;
			_environment = environment;
			_waterNormal = waterNormal;
			_publishedVersion = IndexVersion;
			BeginUpdate();
			_unpublished.Clear();
			_rebuildPending = _verifyPending = false;
			// Retention clock: what the new index names is protected; what it superseded starts its clock now.
			long now = _clock.GetTimestamp();
			var named = Named(next, environment, waterNormal, _oceanNamed);
			foreach (string name in named) _unreferencedSince.Remove(name);
			foreach (string name in Named(old, oldEnvironment, oldWaterNormal, oldOcean))
				if (!named.Contains(name)) _unreferencedSince.TryAdd(name, now);
			int removed = 0, retained = 0;
			// The index is published: cleanup is deferrable and never fails the commit. Cancellation stops it quietly; a file that
			// cannot be removed is warned about and the rest go on, and any other failure stops it with a warning. A later
			// authoritative commit removes what is left.
			if (authoritative && !cancellationToken.IsCancellationRequested) {
				var seen = new HashSet<string>(StringComparer.Ordinal);
				bool complete = true;
				try {
					using var lease = cleanupLease?.Invoke();
					foreach (string path in Directory.EnumerateFiles(_folder)) {
						if (cancellationToken.IsCancellationRequested) { complete = false; break; }
						string name = Path.GetFileName(path);
						if (!Tileset.IsOwnedName(name) || named.Contains(name)) continue;
						seen.Add(name);
						// The age is an extra condition on top of ownership, never a replacement for it.
						if (_unreferencedSince.TryAdd(name, now) || _clock.GetElapsedTime(_unreferencedSince[name], now) <= _retain) { retained++; continue; }
						try {
							if (Inspect(path) != Kind.Regular) continue;
							File.Delete(path);
						}
						catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
							LOG.Warn($"Superseded 3D tile '{path}' cannot be removed now; a later update tries again: {e.Message}");
							continue;
						}
						_unreferencedSince.Remove(name);
						removed++;
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { complete = false; }
				catch (Exception e) when (e is not OperationCanceledException) {
					complete = false;
					LOG.Warn($"3D cleanup stopped; the published tileset is complete and a later update finishes it: {e.Message}", e);
				}
				// Forget names that have left the folder, so the map stays as small as the folder.
				if (complete)
					foreach (string name in _unreferencedSince.Keys.Where(n => !seen.Contains(n)).ToList()) _unreferencedSince.Remove(name);
			}
			return new Result(false, next.Count, written, composed, removed, retained);
		}

		/// <summary>
		/// <see cref="Commit"/> for the coordinator and startup: a failure other than the caller's cancellation (a tile that
		/// cannot be read back, a content name taken by a directory, the index write) is a warning, never a failed 2D update or startup. The
		/// published index is not replaced (the index write is atomic and last); the regions staged for it are kept, and a failed full rebuild is
		/// owed, so a later commit retries. The caller's cancellation propagates.
		/// <para>
		/// Backoff: while a commit is deferred, a call with nothing newly staged is skipped until <see cref="RetryInterval"/> has
		/// passed on the monotonic clock since the failure, with one short warning per failure (so at most one per interval), so a persistent
		/// fault does not repeat the full 3D work inside every serialized update. A call with something staged retries at once.
		/// </para>
		/// </summary>
		internal Result CommitOrDefer(IReadOnlySet<(int X, int Y)> members, bool authoritative, bool rebuildAll, Func<IDisposable> cleanupLease,
				CancellationToken cancellationToken, bool verify = false) {
			cancellationToken.ThrowIfCancellationRequested();
			if (_deferredAt is long failedAt && _staged.IsEmpty && _clock.GetElapsedTime(failedAt) < RetryInterval) {
				if (!_stillDeferredWarned) {
					_stillDeferredWarned = true;
					LOG.Warn($"3D commit still deferred; it is retried when a region is drawn or {RetryInterval.TotalMinutes:0} minutes after the failure.");
				}
				_rebuildPending |= rebuildAll;
				_verifyPending |= verify;
				return new Result(false, _current.Count, 0, 0, 0, Failed: true);
			}
			try {
				var result = Commit(members, authoritative, rebuildAll, cleanupLease, cancellationToken, verify);
				_deferredAt = null;
				return result;
			}
			catch (Exception e) when (!cancellationToken.IsCancellationRequested) {
				foreach (var (position, entry) in _staged) _unpublished[position] = entry;
				BeginUpdate();
				_rebuildPending |= rebuildAll;
				_verifyPending |= verify;
				_deferredAt = _clock.GetTimestamp();
				_stillDeferredWarned = false;
				LOG.Warn($"3D tileset not updated; the published one is kept and the next update or run retries the 3D commit: {e.Message}", e);
				return new Result(false, _current.Count, 0, 0, 0, Failed: true);
			}
		}

		/// <summary>The version of the plain ocean tile's layout, in its source: a tile of another layout is made again.</summary>
		internal const int OceanLayout = 2;

		/// <summary>What the 3D ocean is made from (ADR 0078): the 2D far ocean tile, keyed by a hash of its bytes, and a loader for its picture. The
		/// key is null when there is no far tile file.</summary>
		internal sealed record OceanInput(string FarKey, Func<SKBitmap> LoadFar);

		/// <summary>
		/// The plain 3D ocean tile for this commit (ADR 0078): one tile of flat rectangles over every 256 m cell within 32 km of the regions that
		/// is not a region, in the 2D far ocean tile's mean colour. A tile whose source (the far tile's key, the regions, the layout) is the published
		/// one's and whose file is still there is kept as it is; otherwise it is written under its content name (not yet named by any index). Null with no
		/// look file, no ocean input, no far tile or no regions.
		/// </summary>
		private List<OceanTile> BuildOcean(Dictionary<NodeKey, TileEntry> next, IReadOnlySet<(int X, int Y)> members, string environment, CancellationToken cancellationToken) {
			if (environment == null || Ocean == null) return null;
			var input = Ocean();
			if (input == null || input.FarKey == null || input.LoadFar == null) return null;
			var regions = new HashSet<(int X, int Y)>(members);
			foreach (var key in next.Keys) if (key.Zoom == 1) regions.Add((key.X, key.Y));
			var plain = OceanMesh.Plain(regions);
			if (plain == null) return null;
			var cells = regions.OrderBy(p => p.Y).ThenBy(p => p.X).SelectMany(p => System.Text.Encoding.ASCII.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{p.X},{p.Y};")));
			string source = Tileset.Hash(System.Text.Encoding.UTF8.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture,
				$"ocean-plain/{OceanLayout}/{input.FarKey}/{Tileset.Hash(cells.ToArray())}")));
			var area = new Extent(plain.OriginEast, plain.OriginNorth, plain.OriginEast + plain.Width, plain.OriginNorth + plain.HeightAcross);
			var known = _oceanCurrent.FirstOrDefault();
			if (known != null && known.Source == source && IsPublished(known.Name)) return new List<OceanTile> { known };
			if (_farColour is not { } cached || cached.Key != input.FarKey) {
				using var picture = input.LoadFar();
				_farColour = (input.FarKey, MeanColour(picture) ?? throw new InvalidDataException("The far ocean tile has no pixels."));
			}
			byte[] bytes = Glb.WritePlainOcean(plain, _farColour.Value.Colour);
			// A name taken by an operator's entry, or a write failure, fails the commit as any other owned name does.
			string name = WriteOwned(Tileset.OceanPlainNameFor(bytes), bytes, "ocean tile", cancellationToken);
			return new List<OceanTile> { new OceanTile(name, source, area) };
		}

		/// <summary>
		/// Writes the look file of the region leaves of <paramref name="nodes"/> that have an entry under its content name, unless a regular
		/// file with that name and hash is already there, and returns the name; null, and nothing written, when no leaf has one (environments
		/// disabled). A name taken by a link, directory or special file fails the commit, as a content name does.
		/// </summary>
		private string WriteLooks(IReadOnlyDictionary<NodeKey, TileEntry> nodes, CancellationToken cancellationToken) {
			var regions = nodes.Where(p => p.Key.Zoom == 1 && p.Value.Aerial != null).Select(p => p.Value.Aerial).ToList();
			if (regions.Count == 0) return null;
			byte[] bytes = Eep.AerialLookFile.Write(regions, GridDefault?.Invoke() ?? Eep.EnvironmentFrame.Default,
				LookSalt ?? throw new InvalidOperationException("Look values need the installation's look salt."));
			return WriteOwned(Tileset.EnvironmentNameFor(bytes), bytes, "look file", cancellationToken);
		}

		/// <summary>Writes an owned, content-named file (a look file or the water normal map) unless a regular file with that name and hash is already
		/// there; a name taken by a link, directory or special file fails the commit, as a content name does.</summary>
		private string WriteOwned(string name, byte[] bytes, string what, CancellationToken cancellationToken) {
			string path = Path.Combine(_folder, name);
			switch (Inspect(path)) {
				case Kind.Other: throw new IOException($"The 3D {what} name '{path}' is taken by a link, directory or special file; remove it to let 3D output continue.");
				case Kind.Regular:
					if (Tileset.Hash(File.ReadAllBytes(path)) == Tileset.HashOf(name)) return name;
					break; // Ours by name, but damaged: replaced below.
			}
			Directory.CreateDirectory(_folder);
			AtomicFile.Write(path, stream => stream.Write(bytes), cancellationToken);
			return name;
		}

		/// <summary>Whether a published tile's files (terrain, and structure and plants when it has them) are regular files whose content matches their names.</summary>
		private bool Verified(TileEntry entry) {
			bool Matches(string name) {
				string path = Path.Combine(_folder, name);
				return Inspect(path) == Kind.Regular && Tileset.Hash(File.ReadAllBytes(path)) == Tileset.HashOf(name);
			}
			try { return Matches(entry.Name) && (entry.Structure == null || Matches(entry.Structure)) && (entry.Plants == null || Matches(entry.Plants)); }
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
		}

		/// <summary>
		/// A parent tile from its present children's published files: their visible surfaces sampled at the parent's spacing and their drapes
		/// scaled into its quadrants. A carried-over parent child that cannot be read is rebuilt from its own children; a
		/// carried-over region child that cannot be read, or a parent child with nothing left to rebuild from, is dropped from
		/// <paramref name="next"/> with a warning. A child written or composed for this commit that cannot be read fails it. Null when no child
		/// is left.
		/// </summary>
		/// <param name="ahead">Composed ahead, at once with the level's other parents (<see cref="ComposeLevel"/>): nothing shared is changed, and a child
		/// that cannot be read returns <see cref="Deferred"/> before anything is written, for the serial composition to handle.</param>
		/// <param name="removed">Receives the keys dropped from <paramref name="next"/>.</param>
		private TileEntry Compose(NodeKey parent, IReadOnlyDictionary<NodeKey, TileEntry> old, Dictionary<NodeKey, TileEntry> next, HashSet<NodeKey> dirty,
				HashSet<NodeKey> fresh, ref int composed, CancellationToken cancellationToken, bool ahead = false, List<NodeKey> removed = null, MemoryGate.Lease within = null) {
			BeforeParentCompose?.Invoke(parent, cancellationToken);
			// Without budgets (ADR 0091): the children's meshes and then the bake are asked for as they become known. A child rebuilt inside this
			// composition raises this one's lease (taking one of its own while this one holds memory could wait for ever).
			using var opened = within == null && ParentLimits.IsUnlimited ? Memory?.Open($"The 3D node {parent.Zoom}-{parent.X}-{parent.Y}") : null;
			var lease = within ?? opened;
			long before = lease?.Held ?? 0;
			void Reserve(long bytes) { if (bytes >= LargeParentBytes) lease?.ReserveAsync(before + bytes, cancellationToken).GetAwaiter().GetResult(); }
			var heights = new double[TileMesh.GridSize * TileMesh.GridSize];
			Array.Fill(heights, double.NaN);
			double spacing = parent.Size / (TileMesh.GridSize - 1);
			using var drape = new SKBitmap(new SKImageInfo(_drapePixels, _drapePixels, SKColorType.Bgra8888, SKAlphaType.Premul));
			drape.Erase(SKColors.Black);
			int present = 0;
			// The children's published structures, kept as loaded: expanded only if the parent is baked.
			var structures = new List<StructureBake.ParentPart>();
			// The children's plants (ADR 0080), placed in the parent's frame: the parent takes the ones large enough for its zoom, as cheaper models.
			var plants = new List<(Tiles3D.Plants.PlantContent Content, double East, double North)>();
			// ADR 0068: a child with view-dependent water gives the parent water rectangles at its own water height, its property
			// picture and (ADR 0078) one flat water colour, the mean of the children's; the drape above is then the composed bed. Made only when a child has water, so other parents keep their bytes.
			int cells = (int)Math.Round(parent.Size / 256);
			var waterCells = new double[cells * cells];
			Array.Fill(waterCells, double.NaN);
			using var pictures = new ParentWater();
			var waterColours = new List<(long Red, long Green, long Blue, long Count)>();
			using (var canvas = new SKCanvas(drape))
			using (var paint = new SKPaint { BlendMode = SKBlendMode.Src }) {
				foreach (var child in parent.Children()) {
					if (!next.TryGetValue(child, out var entry)) continue;
					cancellationToken.ThrowIfCancellationRequested();
					if (!TryLoad(entry, out var content, out var image, out var structure, out var childPlants, out string error)) {
						// Written or composed moments ago for this commit: a transient fault, so fail the commit and let it be retried.
						if (fresh.Contains(child)) throw new IOException($"3D tile {entry.Name} written in this update cannot be read back: {error}");
						// Composed ahead: the rebuild or the drop below changes shared state, so the serial merge composes this parent instead.
						if (ahead) return Deferred;
						// A missing or damaged parent file is derived data: rebuild it from its children, which stay in the tree. A
						// name now taken by a link, directory or special file is the operator's: never rebuilt over, it is dropped.
						string path = Path.Combine(_folder, entry.Name);
						bool operatorOwned = Inspect(path) == Kind.Other;
						if (operatorOwned) error = $"'{path}' is now a link, directory or special file and is left alone";
						var rebuilt = child.Zoom > 1 && !operatorOwned ? Compose(child, old, next, dirty, fresh, ref composed, cancellationToken, removed: removed, within: lease) : null;
						if (rebuilt != null) {
							LOG.Warn($"3D tile {entry.Name} cannot be read ({error}); it is rebuilt from its children.");
							next[child] = rebuilt;
							fresh.Add(child);
							composed++;
							if (!SameContent(rebuilt, entry)) dirty.Add(child);
							if (!TryLoad(rebuilt, out content, out image, out structure, out childPlants, out error))
								throw new IOException($"3D tile {rebuilt.Name} written in this update cannot be read back: {error}");
						}
						else {
							LOG.Warn($"3D tile {entry.Name} cannot be read ({error}); it is left out of the tree until its region is drawn again.");
							// What is left below it goes too, so the in-memory index matches the published one.
							foreach (var key in next.Keys.Where(k => k.Zoom <= child.Zoom && NodeKey.Holding(k.X, k.Y, child.Zoom) == child).ToList()) {
								next.Remove(key);
								dirty.Add(key);
								removed?.Add(key);
							}
							continue;
						}
					}
					using (image) {
						double east = (child.X - parent.X) * 256d, north = (child.Y - parent.Y) * 256d;
						TileMesh.SampleSurface(content, heights, spacing, east, north);
						if (structure != null) {
							structures.Add(new StructureBake.ParentPart(structure, east, north));
							Reserve(structures.Sum(part => part.Mesh.Bytes()));
						}
						if (childPlants != null) plants.Add((childPlants, east, north));
						// Image rows run north to south: the northern children take the top half.
						float half = _drapePixels / 2f;
						float left = child.X > parent.X ? half : 0, top = child.Y > parent.Y ? 0 : half;
						using var source = SKImage.FromBitmap(image);
						// A child more than twice the quadrant's size (a 1024 px region drape into a quadrant of at most 512, ADR 0067) is averaged by
						// area (mip levels), so the parent shows the mean of its texels, not a sparse sample of them; up to twice, linear sampling is
						// exactly the 2 x 2 mean it always was.
						var target = new SKRect(left, top, left + half, top + half);
						var sampling = image.Width > 2 * half ? Imaging.AreaSampling : Imaging.Sampling;
						canvas.DrawImage(source, target, sampling, paint);
						if (content.HasWater) {
							TileMesh.MarkWater(content, waterCells, cells, east, north);
							if (pictures.Property == null) {
								pictures.Property = new SKBitmap(drape.Info);
								pictures.Property.Erase(SKColors.Black);
							}
							// The flat water colour of the tile; a tile written before ADR 0078 has its baked water picture instead, whose mean stands in.
							if (content.WaterColour is { } own) waterColours.Add((own.R, own.G, own.B, 1));
							else {
								using var oldPicture = SKBitmap.Decode(content.WaterImage) ?? throw new IOException($"3D tile {entry.Name}: its water picture cannot be decoded.");
								if (MeanColour(oldPicture) is { } mean) waterColours.Add((mean.R, mean.G, mean.B, 1));
							}
							SKBitmap propertyImage;
							try { propertyImage = content.PropertyPicture(); }
							catch (InvalidDataException e) { throw new IOException($"3D tile {entry.Name}: its water properties cannot be decoded: {e.Message}", e); }
							pictures.Children.Add(new ChildProperty(propertyImage, target, propertyImage.Width > 2 * half ? Imaging.AreaSampling : Imaging.Sampling, content.DepthRange));
						}
					}
					present++;
				}
			}
			if (present == 0) return null;
			// The children's depth codes in one range (ADR 0076 amended 2026-12-21), then scaled into their quadrants.
			double depthRange = ParentRange(pictures.Children.ConvertAll(c => (c.Picture, c.Range)));
			if (pictures.Property != null) {
				using var propertyCanvas = new SKCanvas(pictures.Property);
				using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
				foreach (var child in pictures.Children) {
					using var recoded = Recoded(child.Picture, child.Range ?? Eep.WaterView.DepthRange, depthRange);
					using var propertySource = SKImage.FromBitmap(recoded ?? child.Picture);
					propertyCanvas.DrawImage(propertySource, child.Target, child.Sampling, paint);
				}
			}
			var presentQuadrants = parent.Children().Select(next.ContainsKey).ToArray();
			ExtendIntoEmptyQuadrants(drape, presentQuadrants);
			var mesh = new TileMesh(parent.Size);
			mesh.AddSurface(heights, spacing, TileMesh.MaxError(parent.Zoom));
			if (mesh.Terrain.Count == 0) return null;
			byte[] bytes;
			if (pictures.Property != null && waterColours.Count > 0 && mesh.AddWaterCells(waterCells, cells) > 0) {
				// Texels outside the water cells (dry quadrants and dry regions) take the nearest water texel's properties, so neither filtering nor
				// mipmaps bring land into a child's water edge. The water is one flat colour: the mean of the children's.
				var inWater = WaterTexels(waterCells, cells, _drapePixels);
				using var property = WaterImage(pictures.Property, inWater);
				AddParentPanes(parent, mesh, heights, waterCells, cells, next);
				bytes = Glb.WriteWater(mesh, EncodeParentDrape(parent, drape, cancellationToken), MeanOf(waterColours), WaterProperty.Of(property), depthRange);
			}
			else bytes = Glb.Write(mesh, EncodeParentDrape(parent, drape, cancellationToken));
			var composedEntry = WriteContent(parent, mesh, bytes, cancellationToken);
			if (plants.Count > 0 && Tiles3D.Plants.PlantContent.Compose(plants, parent.Zoom,
					ParentLimits.IsUnlimited ? int.MaxValue : Tiles3D.Plants.PlantContent.MaxParentInstances) is { InstanceCount: > 0 } parentPlants && parentPlants.Bounds() is { } plantBounds) {
				byte[] plantBytes = parentPlants.Write();
				composedEntry = WithPlants(composedEntry, parent, WriteOwned(Tileset.PlantsNameFor(parent, plantBytes), plantBytes, "plant content", cancellationToken), plantBounds);
			}
			if (structures.Count == 0) return composedEntry;
			old.TryGetValue(parent, out var published);
			// The failure count and stale mark belong to the bake that published them: under another bake version they start again.
			if (published != null && !ParentStructuresCurrent) published = published with { StaleStructure = false, StructureFailures = 0 };
			// The published structure of this node, with its own height range (an index entry's range is its box, descendants included), or null.
			TileEntry Keep(TileEntry was) {
				if (was?.Structure == null || Tileset.ParseStructureName(was.Structure) != parent || !TryLoadStructure(was.Structure, out var kept, out _)) return null;
				return WithStructure(composedEntry, parent, was.Structure, kept.Bounds(), kept.Error);
			}
			// Reuse: a parent's structure is a function of its children's published files (content-addressed names) and its zoom, so
			// with every child's names unchanged and the same bake version it is kept, also in a full rebuild.
			if (ParentStructuresCurrent && published?.Structure != null && !published.StaleStructure && published.StructureFailures == 0 && parent.Children().All(child =>
					old.TryGetValue(child, out var a) ? next.TryGetValue(child, out var b) && SameContent(a, b) : !next.ContainsKey(child))
				&& Keep(published) is { } unchanged)
				return unchanged;
			// The parent's structures (ADR 0060): the children's published structures clustered on the parent's cell grid (owner, 2026-12-13).
			string node = $"{parent.Zoom}-{parent.X}-{parent.Y}";
			try {
				StructureBake.ParentBake bake;
				// A bake without budgets counts memory instead of slots: a composition holding a lease must not wait for a slot a lease's waiter may hold.
				if (ParentLimits.IsUnlimited) Reserve(StructureBake.EstimateParentBytes(structures));
				else RegionStructureBaker.Slots.Wait(cancellationToken);
				try {
					using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
					deadline.CancelAfter(StructureDeadline);
					BeforeParentBake?.Invoke(parent, deadline.Token);
					bake = StructureBake.BakeParent(structures, parent.Zoom, ParentLimits, deadline.Token, leaf: Detail.Metres);
				}
				finally { if (!ParentLimits.IsUnlimited) RegionStructureBaker.Slots.Release(); }
				var parentStructure = bake.Mesh;
				if (bake.Passed != null)
					LOG.Warn($"3D structures of node {node} clustered with {bake.Cell} m cells ({bake.Passed})"
						+ (parentStructure != null ? $"; its geometric error is at least {StructureBake.CoarseningError(bake.Cell)} m, and it does not meet its neighbours at its edges." : "."));
				if (parentStructure == null) return composedEntry;
				return WithStructure(composedEntry, parent, WriteStructureContent(parent, parentStructure, cancellationToken), parentStructure.Bounds(),
					parentStructure.Error);
			}
			catch (StructureLimitException limit) {
				LOG.Warn($"3D structures of node {node} omitted: {limit.Message}.");
				return composedEntry;
			}
			catch (Exception e) when (!cancellationToken.IsCancellationRequested) {
				// Isolated per node: a deterministic fault must not block every later commit. After a first failure the node keeps its
				// published structure, marked stale; after a second in a row, whatever the cause, it has terrain only until a bake succeeds (owner
				// 2026-12-13). The count is published with the node.
				string reason = e is OperationCanceledException ? $"it passed the render deadline of {StructureDeadline.TotalSeconds:0} s" : e.Message;
				int failures = Math.Min(published?.StructureFailures ?? 0, 1 << 20) + 1;
				var kept = failures == 1 ? Keep(published) : null;
				LOG.Warn($"3D structures of node {node} not rebuilt ({reason}); " + (kept != null
					? "its published structure is kept, marked stale, and rebuilt when the node is next composed (a child changes, or the next start); a second failure in a row leaves the node with terrain only."
					: $"it has terrain only until a bake succeeds ({failures} failure(s) in a row)."), e);
				return kept != null ? kept with { StaleStructure = true, StructureFailures = failures } : composedEntry with { StructureFailures = failures };
			}
		}

		/// <summary>Below this a composition does not ask for memory: a zoom level's parents composed at once stay small together.</summary>
		private const long LargeParentBytes = 256L << 20;

		/// <summary>The marker of a composition ahead that met a child it cannot read: the serial merge composes the parent itself.</summary>
		private static readonly TileEntry Deferred = new("deferred", 0, 0);

		/// <summary>
		/// ADR 0085: composes a zoom level's parents that need it (<paramref name="recompose"/>) at once, at most <see cref="RenderParallelism.Degree"/>
		/// at a time, each from the finished level below and changing nothing shared (<c>ahead</c>): each writes only its own content-named files,
		/// per-file atomically. Returns each parent's entry (null for none, <see cref="Deferred"/> for the serial merge), by index. Every started
		/// composition finishes before this returns or throws: one failure cancels the others and, once they are drained, the failure of the first
		/// such parent in order is rethrown; the caller's cancellation is rethrown as itself.
		/// </summary>
		private TileEntry[] ComposeLevel(List<NodeKey> parents, bool[] recompose, IReadOnlyDictionary<NodeKey, TileEntry> old, Dictionary<NodeKey, TileEntry> next,
				HashSet<NodeKey> dirty, HashSet<NodeKey> fresh, CancellationToken cancellationToken) {
			var results = new TileEntry[parents.Count];
			var failures = new Exception[parents.Count];
			using var siblings = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			var items = Enumerable.Range(0, parents.Count).Where(i => recompose[i]).ToList();
			// No ParallelOptions token: a body never throws, so every started composition is waited for, and those not started see the cancellation.
			Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = RenderParallelism.Degree }, i => {
				try {
					siblings.Token.ThrowIfCancellationRequested();
					int ignored = 0;
					results[i] = Compose(parents[i], old, next, dirty, fresh, ref ignored, siblings.Token, ahead: true);
				}
				catch (Exception e) {
					failures[i] = e;
					siblings.Cancel();
				}
			});
			cancellationToken.ThrowIfCancellationRequested();
			var failure = failures.FirstOrDefault(e => e != null && e is not OperationCanceledException) ?? failures.FirstOrDefault(e => e != null);
			if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
			return results;
		}

		/// <summary>Whether a region in the ring of cells just outside <paramref name="parent"/>'s square changed in this commit.</summary>
		private static bool RingChanged(NodeKey parent, HashSet<(int X, int Y)> dirtyRegions) {
			if (dirtyRegions.Count == 0) return false;
			int cells = (int)Math.Round(parent.Size / 256);
			for (int k = -1; k <= cells; ++k)
				if (dirtyRegions.Contains((parent.X + k, parent.Y - 1)) || dirtyRegions.Contains((parent.X + k, parent.Y + cells))
					|| dirtyRegions.Contains((parent.X - 1, parent.Y + k)) || dirtyRegions.Contains((parent.X + cells, parent.Y + k))) return true;
			return false;
		}

		/// <summary>
		/// Reads a published tile's content, decoded drape and structure (null when it has none); false, with the reason, when any of its files
		/// is missing, damaged or unreadable.
		/// </summary>
		private bool TryLoad(TileEntry entry, out GlbContent content, out SKBitmap image, out StructureMesh structure, out Tiles3D.Plants.PlantContent plants,
				out string error) {
			content = null;
			image = null;
			structure = null;
			plants = null;
			error = null;
			try {
				string path = Path.Combine(_folder, entry.Name);
				if (Inspect(path) != Kind.Regular) throw new InvalidDataException("missing or not a regular file");
				var bytes = File.ReadAllBytes(path);
				if (Tileset.Hash(bytes) != Tileset.HashOf(entry.Name)) throw new InvalidDataException("content does not match its name");
				content = Glb.Read(bytes);
				if (entry.Structure != null && !TryLoadStructure(entry.Structure, out structure, out string structureError))
					throw new InvalidDataException($"its structure {entry.Structure}: {structureError}");
				if (entry.Plants != null) plants = LoadPlants(entry.Plants);
				image = Glb.DecodePicture(content.Image);
				return true;
			}
			catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) {
				image?.Dispose();
				image = null;
				content = null;
				structure = null;
				plants = null;
				error = e.Message;
				return false;
			}
		}

		/// <summary>Reads a published plant content (ADR 0080); throws <see cref="InvalidDataException"/> when it is missing, damaged or unreadable.</summary>
		private Tiles3D.Plants.PlantContent LoadPlants(string name) {
			string path = Path.Combine(_folder, name);
			if (Inspect(path) != Kind.Regular) throw new InvalidDataException($"its plants {name}: missing or not a regular file");
			var bytes = File.ReadAllBytes(path);
			if (Tileset.Hash(bytes) != Tileset.HashOf(name)) throw new InvalidDataException($"its plants {name}: content does not match its name");
			try { return Tiles3D.Plants.PlantContent.Read(bytes); }
			catch (Exception e) when (e is not InvalidDataException and not IOException and not OperationCanceledException) {
				throw new InvalidDataException($"its plants {name}: {e.Message}", e);
			}
		}

		/// <summary>Reads a published structure content; false, with the reason, when it is missing, damaged or unreadable.</summary>
		private bool TryLoadStructure(string name, out StructureMesh structure, out string error) {
			structure = null;
			error = null;
			try {
				string path = Path.Combine(_folder, name);
				if (Inspect(path) != Kind.Regular) throw new InvalidDataException("missing or not a regular file");
				var bytes = File.ReadAllBytes(path);
				if (Tileset.Hash(bytes) != Tileset.HashOf(name)) throw new InvalidDataException("content does not match its name");
				structure = Glb.ReadStructure(bytes);
				return true;
			}
			catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) {
				error = e.Message;
				return false;
			}
		}

		/// <summary>
		/// Fills each empty quadrant of a parent's drape (no geometry there) by extending the adjacent edge of a present one, so trilinear mipmaps
		/// never average black into the present quadrants' borders. A horizontal neighbour gives its edge column, else a vertical one
		/// its edge row, else the diagonal one its corner texel. <paramref name="present"/> is in <see cref="NodeKey.Children"/> order: south-west,
		/// south-east, north-west, north-east.
		/// </summary>
		internal static void ExtendIntoEmptyQuadrants(SKBitmap drape, bool[] present) {
			if (present.All(p => p) || !present.Any(p => p)) return;
			int half = drape.Width / 2, full = drape.Width;
			using var copy = PixelAccess.Copy(drape) ?? throw new InvalidDataException("Cannot copy the drape.");
			using var source = SKImage.FromBitmap(copy);
			using var canvas = new SKCanvas(drape);
			using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
			var nearest = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
			// Image rectangle of quadrant (east, north): north is the top half.
			SKRectI Quadrant(int east, int north) => SKRectI.Create(east * half, north == 1 ? 0 : half, east == 1 ? full - half : half, north == 1 ? half : drape.Height - half);
			bool Present(int east, int north) => present[north * 2 + east];
			for (int north = 0; north < 2; ++north)
				for (int east = 0; east < 2; ++east) {
					if (Present(east, north)) continue;
					var target = Quadrant(east, north);
					SKRectI from;
					if (Present(1 - east, north)) {
						var q = Quadrant(1 - east, north);
						int column = east == 1 ? q.Right - 1 : q.Left;
						from = SKRectI.Create(column, q.Top, 1, q.Height);
					}
					else if (Present(east, 1 - north)) {
						var q = Quadrant(east, 1 - north);
						int row = north == 1 ? q.Top : q.Bottom - 1;
						from = SKRectI.Create(q.Left, row, q.Width, 1);
					}
					else {
						var q = Quadrant(1 - east, 1 - north);
						from = SKRectI.Create(east == 1 ? q.Right - 1 : q.Left, north == 1 ? q.Top : q.Bottom - 1, 1, 1);
					}
					canvas.DrawImage(source, from, target, nearest, paint);
				}
		}
	}
}
