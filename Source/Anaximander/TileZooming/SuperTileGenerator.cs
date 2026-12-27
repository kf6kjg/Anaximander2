// SuperTileGenerator.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2017 Richard Curtice
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using DataReader;
using Anaximander.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.IO;
using System.Threading;
using SkiaSharp;

namespace Anaximander {
	public class SuperTileGenerator : IDisposable {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

		private readonly int _tilePixelSize;

		private readonly int _maxZoomLevel;

		private readonly RDBMap _rdbMap;

		private readonly Dictionary<string, TileTreeNode> _allNodesById = new Dictionary<string, TileTreeNode>();
		public IEnumerable<string> AllNodesById => _allNodesById.Keys;
		private readonly List<string> _rootNodeIds = new List<string>();
		private readonly TileImageWriter _imageWriter;

		private readonly Color _oceanColor;

		private bool _rebuildAll;

		// ADR 0051: the base positions holding a ring tile of ours (leaves like regions), and the far ocean tile's fill per level (index 1: one
		// tile; index k: 2^(k-1) tiles a side reduced to one tile), or null for the one-colour fill.
		private readonly HashSet<(int X, int Y)> _ring;
		private readonly List<SKBitmap> _fills;
		// ADR 0051 amendment: zoom tiles holding the far ocean fill are textured water; they are written at the fast PNG level.
		private readonly bool _fastPng;

		/// <param name="environmentEnabled">The resolved [Environment] Enabled the tiles are drawn under (ADR 0048). Empty space is then the void
		/// ocean (ADR 0049); null takes the configured value, where <c>auto</c> is off because nothing resolved it.</param>
		/// <param name="voidOcean">The void ocean colour when enabled: the wave field's mean (<c>TileGenerator.VoidOceanColorAsync</c>, ADR 0050
		/// amendment), which production always passes so the zoom fill equals the ocean tile; without it the flat surface's colour is used.</param>
		/// <param name="farOcean">With environments enabled, the far ocean tile (ADR 0051): empty space is then that tile repeated at every level,
		/// as a tree of far tiles would reduce, instead of one colour. Copied; the caller keeps ownership.</param>
		/// <param name="ringTiles">The positions holding a ring tile of ours (ADR 0051): zoom leaves like regions.</param>
		public SuperTileGenerator(AppConfiguration config, RDBMap rdbmap, bool? environmentEnabled = null, SKColor? voidOcean = null,
				SKBitmap farOcean = null, IEnumerable<(int X, int Y)> ringTiles = null) {
			var tileInfo = config.MapTileInfo;
			_tilePixelSize = tileInfo.PixelScale;

			var zoomInfo = config.TileZooming;
			_maxZoomLevel = zoomInfo.HighestZoomLevel;

			_imageWriter = new TileImageWriter(config);

			_rdbMap = rdbmap;

			var _tileInfo = config.MapTileInfo;

			bool enabled = environmentEnabled ?? config.Environment.Enabled.Explicit == true;
			_oceanColor = OceanFill(_tileInfo, enabled, voidOcean);

			_ring = enabled && ringTiles != null ? ringTiles.ToHashSet() : new HashSet<(int X, int Y)>();
			_fastPng = enabled && farOcean != null;
			if (enabled && farOcean != null) {
				_fills = new List<SKBitmap> { null, Imaging.Resize(farOcean, _tilePixelSize, _tilePixelSize) };
				for (int level = 2; level < _maxZoomLevel; ++level) {
					using var square = new SKBitmap(new SKImageInfo(_tilePixelSize * 2, _tilePixelSize * 2, SKColorType.Bgra8888, SKAlphaType.Premul));
					FillQuadrants(square, _fills[level - 1]);
					_fills.Add(Imaging.Resize(square, _tilePixelSize, _tilePixelSize));
				}
			}
		}

		/// <summary>The base positions of the ring tiles this generator treats as leaves.</summary>
		internal IReadOnlySet<(int X, int Y)> RingTiles => _ring;

		private void FillQuadrants(SKBitmap canvas, SKBitmap fill) {
			for (int dx = 0; dx < 2; dx++)
				for (int dy = 0; dy < 2; dy++)
					Imaging.Composite(canvas, fill, new SKRect(dx * _tilePixelSize, dy * _tilePixelSize, (dx + 1) * _tilePixelSize, (dy + 1) * _tilePixelSize), SKBlendMode.Src);
		}

		/// <summary>Empty space of a parent at <paramref name="zoom"/> (its canvas twice the tile size): the far ocean pattern of its children's
		/// level, or the one colour.</summary>
		private void FillEmpty(SKBitmap canvas, int zoom) {
			if (_fills == null) { canvas.Erase(_oceanColor.ToSkia()); return; }
			FillQuadrants(canvas, _fills[zoom - 1]);
		}

        /// <summary>
        /// What an ancestor tile shows where no region is: with environments enabled the void ocean of the grid's default environment, the colour
        /// of the void ocean tile (passed in; ADR 0049, 0050 amendment); disabled, the configured OceanColor.
        /// </summary>
        internal static Color OceanFill(MapTileInfoOptions tileInfo, bool environmentEnabled, SKColor? voidOcean = null) {
            if (!environmentEnabled) return Color.FromArgb(tileInfo.OceanColorRed, tileInfo.OceanColorGreen, tileInfo.OceanColorBlue);
            var ocean = voidOcean ?? Eep.EnvironmentLook.VoidOcean(Eep.EnvironmentFrame.Default);
            return Color.FromArgb(ocean.Red, ocean.Green, ocean.Blue);
        }

        // Build from current membership, never a stale raw quadrant. Each affected
        // ancestor is generated once, bottom-up, with all of its live siblings.
        public IEnumerable<string> LiveNodeIds() => LiveNodes().Select(node => TileTreeNode.MakeId(node.X, node.Y, node.Zoom)).ToHashSet();

        private HashSet<(int X, int Y, int Zoom)> LiveNodes() {
            var live = new HashSet<(int, int, int)>();
            var regions = _rdbMap.GetRegionUUIDs().Select(id => _rdbMap.GetRegionByUUID(id).Location).Where(location => location.HasValue)
                .Select(location => ((int)location.Value.X, (int)location.Value.Y));
            foreach (var (x, y) in regions.Concat(_ring))
                for (int z = 1; z <= _maxZoomLevel; z++) live.Add(((x >> (z - 1)) << (z - 1), (y >> (z - 1)) << (z - 1), z));
            return live;
        }

        /// <summary>Whether every zoom tile above the current leaves has its public file and its lossless cache, so that some of them can be composed from the others (ADR 0100).</summary>
        internal bool HasEveryZoomTile() => LiveNodes().Where(node => node.Zoom > 1).All(node => _imageWriter.HasZoomTile(node.X, node.Y, node.Zoom));

        public void RegenerateAncestors(IEnumerable<LibreMetaverse.Vector2> changed, CancellationToken ct) {
            var live = new HashSet<string>(LiveNodeIds());
            var coordinates = changed.ToArray();
            for (int z = 2; z <= _maxZoomLevel; z++) {
                var parents = coordinates.Select(p => (X: ((int)p.X >> (z - 1)) << (z - 1), Y: ((int)p.Y >> (z - 1)) << (z - 1))).Distinct();
                foreach (var parent in parents) {
                    ct.ThrowIfCancellationRequested();
                    if (!live.Contains(TileTreeNode.MakeId(parent.X, parent.Y, z))) continue; // Removed by authoritative cleanup after all renders succeed.
                    using var image = new SKBitmap(_tilePixelSize * 2, _tilePixelSize * 2);
                    FillEmpty(image, z);
                    int step = 1 << (z - 2);
                    for (int dx = 0; dx < 2; dx++)
                    for (int dy = 0; dy < 2; dy++) {
                        int x = parent.X + dx * step, y = parent.Y + dy * step;
                        if (!live.Contains(TileTreeNode.MakeId(x, y, z - 1))) continue;
                        using var child = LoadCurrentChild(x, y, z - 1);
                        Imaging.Composite(image, child, new SKRect(dx * _tilePixelSize, (1 - dy) * _tilePixelSize, (dx + 1) * _tilePixelSize, (2 - dy) * _tilePixelSize));
                    }
                    _imageWriter.WriteRawTile(parent.X, parent.Y, z, image, ct, _fastPng);
                    using var reduced = Imaging.Resize(image, _tilePixelSize, _tilePixelSize);
                    _imageWriter.WriteTile(parent.X, parent.Y, z, Guid.Empty, reduced, ct, _fastPng);
                }
            }
        }

        private SKBitmap LoadCurrentChild(int x, int y, int zoom) {
            // Current child caches avoid introducing another JPEG generation into
            // unchanged sibling quadrants. Never reuse the parent being recomposed.
            if (zoom > 1) {
                try {
                    using var raw = _imageWriter.LoadRawTile(x, y, zoom);
                    if (raw != null) return Imaging.Resize(raw, _tilePixelSize, _tilePixelSize);
                } catch (Exception error) when (error is IOException or InvalidDataException) {
                    LOG.Warn($"Child cache {TileTreeNode.MakeId(x, y, zoom)} unavailable; using its public tile.");
                }
            }
            return _imageWriter.LoadTile(x, y, zoom);
        }

		public void PreloadTileTrees(IEnumerable<Guid> region_ids, bool rebuildAll = false) {
			_rebuildAll = rebuildAll;
			BuildTrees(region_ids);
			if (rebuildAll) return;
			foreach (var node in _allNodesById.Values.Where(n => n.Zoom > 1)) {
				bool valid;
				try { using var cached = _imageWriter.LoadRawTile(node.X, node.Y, node.Zoom); valid = cached != null; }
				catch (Exception error) when (error is IOException or InvalidDataException) { LOG.Warn($"Raw cache for {node.Id} cannot be reused; rebuilding zoom trees.", error); valid = false; }
				if (!valid) {
					_rebuildAll = true;
					BuildTrees(_rdbMap.GetRegionUUIDs());
					break;
				}
			}
		}

		private void BuildTrees(IEnumerable<Guid> region_ids) {
			foreach (var node in _allNodesById.Values) node.Dispose();
			_allNodesById.Clear();
			_rootNodeIds.Clear();

			LOG.Debug($"Preparing tree: loading bottom layer of {region_ids?.Count()} tiles...");
			// Preload the base layer as given.
			foreach (var region_id in region_ids) {
				var region = _rdbMap.GetRegionByUUID(region_id);
				if (region == null || !region.HasKnownCoordinates()) {
					continue; // Skip over the regions that have no known location.
				}

				// Add all regions that would show on the same super tile to make sure a full picture is generated.
				var super_x = ((int)region.Location?.X >> 1) << 1;
				var super_y = ((int)region.Location?.Y >> 1) << 1;

				if (_rdbMap.GetRegionByLocation(super_x, super_y) != null) {
					var node = new TileTreeNode(super_x, super_y, 1);

					try { // Might already be added.
						_allNodesById.Add(node.Id, node);
						_rootNodeIds.Add(node.Id);
					}
					catch (ArgumentException) {
						// Don't care.
					}
				}

				if (_rdbMap.GetRegionByLocation(super_x + 1, super_y) != null) {
					var node = new TileTreeNode(super_x + 1, super_y, 1);

					try { // Might already be added.
						_allNodesById.Add(node.Id, node);
						_rootNodeIds.Add(node.Id);
					}
					catch (ArgumentException) {
						// Don't care.
					}
				}

				if (_rdbMap.GetRegionByLocation(super_x, super_y + 1) != null) {
					var node = new TileTreeNode(super_x, super_y + 1, 1);

					try { // Might already be added.
						_allNodesById.Add(node.Id, node);
						_rootNodeIds.Add(node.Id);
					}
					catch (ArgumentException) {
						// Don't care.
					}
				}

				if (_rdbMap.GetRegionByLocation(super_x + 1, super_y + 1) != null) {
					var node = new TileTreeNode(super_x + 1, super_y + 1, 1);

					try { // Might already be added.
						_allNodesById.Add(node.Id, node);
						_rootNodeIds.Add(node.Id);
					}
					catch (ArgumentException) {
						// Don't care.
					}
				}
			}

			// The ring tiles of ours are leaves too (ADR 0051).
			foreach (var (x, y) in _ring.Order()) {
				var node = new TileTreeNode(x, y, 1);
				if (_allNodesById.TryAdd(node.Id, node)) _rootNodeIds.Add(node.Id);
			}

			// Generate tree of tiles using a bottom-up breadth-first algorithm.
			for (int zoom_level = 1; zoom_level < _maxZoomLevel; ++zoom_level) {
				LOG.Debug($"Preparing tree: loading zoom level {zoom_level + 1}...");
				var current_layer_ids = new List<string>();

				// Move the top layer into the current layer for the next pass.
				current_layer_ids.AddRange(_rootNodeIds);
				_rootNodeIds.Clear();

				foreach (var node_id in current_layer_ids) {
					var branch = _allNodesById[node_id];

					// Find super tile.
					var super_x = (branch.X >> zoom_level) << zoom_level; // = Math.floor(region.x / Math.pow(2, zoom_level)) * Math.pow(2, zoom_level)
					var super_y = (branch.Y >> zoom_level) << zoom_level; // = Math.floor(region.y / Math.pow(2, zoom_level)) * Math.pow(2, zoom_level)
					var super = new TileTreeNode(super_x, super_y, zoom_level + 1);
					try {
						// Super tile might not exist, so try adding it.
						_allNodesById.Add(super.Id, super);
						_rootNodeIds.Add(super.Id);
					}
					catch (ArgumentException) {
						// Tile exists, go get it using the already computed ID.
						super = _allNodesById[super.Id];
					}

					// Graft the current branch onto the tree.
					branch.SetParent(super.Id);
					super.AddChild(node_id);
				}
			}

			LOG.Debug($"Preparing tree complete.");
		}

		public void GeneratePreloadedTree(CancellationToken cancellationToken = default) {
			try {
				// Build the tile images using a post-order depth-first algorithm on the above trees.
				// Turns out this is not a trivial problem to solve.  Many thanks to Dave Remy: http://blogs.msdn.com/b/daveremy/archive/2010/03/16/non-recursive-post-order-depth-first-traversal.aspx
				var count = 0;
				foreach (var node_id in _rootNodeIds) {
					var ids_to_visit = new Stack<string>();
					var visited_ancestor_ids = new Stack<string>();
					ids_to_visit.Push(node_id);

					LOG.Debug($"Drawing tree: processing root node {++count} of {_rootNodeIds.Count}...");

					var children = 0;
					while (ids_to_visit.Count > 0) {
						cancellationToken.ThrowIfCancellationRequested();
						LOG.Debug($"Drawing tree: processing (grand)child node {++children} of {ids_to_visit.Count} and appending any further children to this list...");

						var branch_id = ids_to_visit.Peek();
						var branch = _allNodesById[branch_id];

						if (branch.ChildNodeCount > 0) {
							if (visited_ancestor_ids.Count == 0 || visited_ancestor_ids.Peek() != branch_id) {
								visited_ancestor_ids.Push(branch_id);

								// Append the child list, but in reverse.
								var index = branch.ChildNodeCount;
								while (--index >= 0) {
									ids_to_visit.Push(branch.ChildNodeIds[index]);
								}

								continue;
							}

							visited_ancestor_ids.Pop();
						}

						if (branch.Zoom == 1) {
							// Zoom 1 is the definition of a leaf.
							using var image = _imageWriter.LoadTile(branch.X, branch.Y, branch.Zoom);

							// Missing/corrupt base tiles abort this branch; retain its last public parent.
							branch.CreateImage(_tilePixelSize, _tilePixelSize, image);
						}

						// Ah, you are ready for reduction, export, and compiling into your parent then!

						// But if you are a leaf (region tile) then we'll let you slide...
						else { //if (branch.Zoom > 1) {
						  // Save off fullres uncompressed bitmaps of the super tile for helping with future partial updates.
							_imageWriter.WriteRawTile(branch.X, branch.Y, branch.Zoom, branch.Image, cancellationToken, _fastPng);

							// Scale down to _tilePixelSize
							branch.CreateImage(_tilePixelSize, _tilePixelSize, branch.Image);

							// Save to disk.
							_imageWriter.WriteTile(branch.X, branch.Y, branch.Zoom, Guid.Empty, branch.Image, cancellationToken, _fastPng);
						}

						// Compile into parent tile.  Unless we are at the root of this tree!
						if (!string.IsNullOrWhiteSpace(branch.ParentNodeId) && branch.Image != null) {
							var parent = _allNodesById[branch.ParentNodeId];

							if (parent.Image == null) {
								// Attempt to load from disk and update it instead of just wiping out all the data during partial updates.
								using var image = !_rebuildAll ? _imageWriter.LoadRawTile(parent.X, parent.Y, parent.Zoom) : null;

								if (image != null) {
									parent.CreateImage(_tilePixelSize * 2, _tilePixelSize * 2, image); // In theory there won't be any scaling - unless the resolution was changed between runs.
								}
								else {
									if (!_rebuildAll)
										throw new InvalidDataException($"Raw cache disappeared during partial update: {parent.Id}. Retry to rebuild all zoom trees.");
									// Full rebuilds visit every known child; empty grid quadrants remain ocean.
									parent.CreateImage(_tilePixelSize * 2, _tilePixelSize * 2, _oceanColor);
									if (_fills != null) FillEmpty(parent.Image, parent.Zoom);
								}
							}

							var offset_x = Math.Abs(((branch.X - parent.X) * _tilePixelSize) >> (branch.Zoom - 1));
							var offset_y = _tilePixelSize - Math.Abs(((branch.Y - parent.Y) * _tilePixelSize) >> (branch.Zoom - 1)); // Y coordinates are reversed between images (+Y is down) and grid maps (+Y is up).

							// Composite the branch image onto the parent image at the offset position.
							Imaging.Composite(parent.Image, branch.Image,
								new SKRect(offset_x, offset_y, offset_x + _tilePixelSize, offset_y + _tilePixelSize));
						}

						// Remove from memory.
						branch.DisposeImage();

						// Done.
						ids_to_visit.Pop();
					}
				}


				LOG.Debug($"Drawing tree: cleanup...");

				// All trees have been compiled, no need to keep this data in memory!
				_rootNodeIds.Clear();

				LOG.Debug($"Drawing tree complete.");
			}
			finally { Dispose(); }

		}
		public void Dispose() {
			foreach (var node in _allNodesById.Values) node.Dispose();
			_allNodesById.Clear(); _rootNodeIds.Clear();
			if (_fills != null) foreach (var fill in _fills) fill?.Dispose();
			_fills?.Clear();
		}

	}
}

