using System;
using System.Collections.Generic;
using System.Threading;
using Anaximander.Eep;
using DataReader;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// Which surfaces of a region bake are painted into the tile's ground picture instead of being made solid (ADR 0097): those that face up and lie within
	/// <see cref="Limit"/> of the ground the tile shows (<see cref="DrawnGround"/>). It is decided in columns of <see cref="Cell"/>, one texel of the drape, at every voxel
	/// size, so a bake that is made coarser paints the same.
	/// <list type="number">
	/// <item><b>Points.</b> The upward faces of the bake's sources are sampled as the bake samples them, whatever their opacity: a path's clear rim is part of it,
	/// so its side goes with it. Points of one column within a height step are one node, with its height over the ground and its slope.</item>
	/// <item><b>Surfaces.</b> A node goes on into the neighbouring column's node that lies where its slope leads, within <see cref="Joint"/>. A riser therefore parts two
	/// treads, and a ramp joins the path it starts from.</item>
	/// <item><b>The vote.</b> A node close to the limit follows its own surface: the mean height, each counted as 0 to twice the limit, over the surface round it, up to
	/// <see cref="Reach"/> metres away. A flat slab over bumps is therefore all one thing, and where a surface leaves the ground for good the change still falls
	/// at the limit. Within a quarter of the limit a node is always ground, past twice the limit never.</item>
	/// <item><b>What is left between.</b> A node voted over the limit by less than half goes with paint found on its surface within <see cref="Join"/> metres, unless the surface rises
	/// higher within the same way: a hollow under a slab leaves no block standing in the paint, and a ramp steeper than 1 in 16 is not touched.</item>
	/// <item><b>What goes through the ground.</b> An opaque surface that comes up out of the ground and goes on past twice the limit, each within <see cref="Through"/> metres of the node, is a mound's or a
	/// rock's flank and does not lie on anything: it stays solid down into the ground, and is painted under itself so that no other ground shows beside it. It leaves the ground all along the way: a cover
		/// that follows the ground for a stretch, and only dips into it at its rim or passes over a hole in it, lies on it and is painted.</item>
		/// <item><b>Where paint turns solid.</b> The solid goes on for <see cref="LapSteps"/> columns under the painted surface, sinking into the ground, so that no gap shows between the two.</item>
	/// </list>
	/// All in whole numbers of 2^-10 m, from vertices that are the same in every region's frame, and no farther than <see cref="Decision"/>, so two neighbouring regions, which both read the
	/// strip along their edge that far (<see cref="StructureLimits.ReadMarginFor"/>), decide it alike. Not changed after <see cref="Show"/>; any number of threads may then ask it.
	/// </summary>
	internal sealed class GroundPaint {
		/// <summary>
		/// The height over the ground, metres, up to which an upward surface is painted into it. The owner's constant (2026-12-22: one cell): lower keeps more kerbs and
		/// steps as blocks, higher flattens more. It is in the reuse key of every region it can matter to, so those are baked again when it changes.
		/// </summary>
		internal const double Limit = 0.25;
		/// <summary>The version of the rule and of how paint is drawn, in the same key term as <see cref="Limit"/>: raise it when either can change a tile.</summary>
		internal const int Version = 3;
		/// <summary>The side of a column the decision is made for, metres: a texel of the drape and the finest voxel.</summary>
		internal const double Cell = DrapeDensity.MetresPerTexel;
		/// <summary>The farthest part of its own surface that a node's vote takes in, along each axis, metres: two rounds of a mean over 1.5 m each way.</summary>
		internal const double Reach = 2 * HalfWindow * Cell;
		/// <summary>How far along its surface a node a little over the limit looks for paint to go with, and for a rise that keeps it solid, metres.</summary>
		internal const double Join = JoinSteps * Cell;
		/// <summary>
		/// How far away, along each axis, a prim can lie and still change what is painted at a point or how the solid next to the paint ends, metres: the vote and the way to paint, 5 m, and the
		/// low edge, which begins up to 2 m from the last painted column.
		/// </summary>
		internal const double Decision = Reach + Join + LipSteps * Cell;
		/// <summary>How far along its surface, each way, a node looks for the place where the surface goes into the ground and for the height at which it is no longer near it, metres. With the low edge no farther than
		/// the vote and the way to paint.</summary>
		internal const double Through = ThroughSteps * Cell;
		/// <summary>The largest difference, metres, between where a surface's slope leads and the next column's surface, for the two to be one.</summary>
		internal const double Joint = 0.1;
		/// <summary>The least upward part of a face's normal that is a surface to stand on; anything steeper is a side.</summary>
		private const double Upward = 0.02;

		private const int Units = 1024, CellUnits = (int)(Cell * Units), LimitUnits = (int)(Limit * Units), JointUnits = (int)(Joint * Units);
		private const int HalfWindow = 6, JoinSteps = 8, LipSteps = 8, ThroughSteps = 2 * HalfWindow + JoinSteps, BinShift = 7;
		/// <summary>The farthest a node may lie under and over the ground, in units: twice and four times the limit.</summary>
		private const int Deepest = -2 * LimitUnits, Highest = 4 * LimitUnits;
		/// <summary>Allowed over a height that is compared, in units: neighbours' frames give the same surface up to a unit apart.</summary>
		private const int Slack = 2;
		/// <summary>How far under the ground a painted surface still shows, metres: the bake's own slack (a face laid exactly on flat ground is drawn).</summary>
		internal const double BelowGround = 0.01;

		/// <summary>A column's painted height, when it has none: no surface near the ground was found there, or one that is not painted.</summary>
		private const int Nothing = int.MinValue, Solid = int.MinValue + 1;

		private readonly double _low;
		private readonly int _side;
		private readonly DrawnGround _ground;
		private readonly int[] _top, _shownTop, _lip, _foot, _through, _lap, _lapEnd;
		private readonly bool[] _hidden;
		/// <summary>For each column the ways (<see cref="WayOf"/>) that the sides of something standing against paint in it face, and 16 times the ways of every side that starts at the ground.</summary>
		private readonly byte[] _standing;
		/// <summary>For each column that paint is carried on into, under what stands there: the way it comes from (0 to 3, <see cref="Ways"/>) and 4 times the columns to go back; 0 for none.</summary>
		private readonly byte[] _carried;
		private int _highest = int.MinValue;
		private Func<int, SourceTriangle> _source;
		private int _sources;

		private GroundPaint(double low, int side, DrawnGround ground) {
			_low = low; _side = side; _ground = ground;
			_top = New(); _shownTop = New(); _lip = New(); _foot = New(); _through = New(); _lap = New(); _lapEnd = New();
			_hidden = new bool[side * side]; _standing = new byte[side * side]; _carried = new byte[side * side];
			int[] New() { var a = new int[side * side]; Array.Fill(a, Nothing); return a; }
		}

		/// <summary>The memory a region's map takes with what the bake remembers of its columns, bytes.</summary>
		internal long Bytes => (long)_side * _side * BytesPerColumn;
		internal int Columns => _side;
		/// <summary>The columns painted (tests, measurement).</summary>
		internal int Painted { get; private set; }
		/// <summary>The nodes the decision was made from (measurement).</summary>
		internal int Nodes { get; private set; }

		// ---- may a region be painted at all ----------------------------------------------------------------------------------------------

		/// <summary>
		/// Whether any of <paramref name="inputs"/> can reach low enough to be painted, from its row alone: false is certain, so such a region keeps the key and the bytes it
		/// had before ADR 0097. A prim reaches no farther than <see cref="StructureBake.ReachFactor"/> says, a posed mesh as its pose says. A prim that is its shape alone, always drawn as
		/// the same mesh, is asked face by face, so a tower or a wall that stands on the ground is known to have nothing on it; a sculpt or a mesh would have to be read first.
		/// </summary>
		internal static bool May(IEnumerable<Prim> inputs, Func<double, double, double> terrainAt, double water, int neighbours, Neighbourhood hood, double margin) {
			Tops tops = null;
			foreach (var prim in inputs) {
				if (!OBBRenderer.TryPlace(prim, out var pos, out var rot)) continue;
				double minX, minY, maxX, maxY, low;
				if (prim.Pose is Geometry.AnimeshPose pose) (minX, minY, maxX, maxY, low) = (pose.Min.X, pose.Min.Y, pose.Max.X, pose.Max.Y, pose.Min.Z);
				else {
					double reach = StructureBake.ReachFactor * prim.Scale.Length();
					(minX, minY, maxX, maxY, low) = (pos.X - reach, pos.Y - reach, pos.X + reach, pos.Y + reach, pos.Z - reach);
				}
				tops ??= new Tops(new DrawnGround(terrainAt, water, neighbours, hood), margin);
				if (tops.Near(minX, minY, maxX, maxY, low, 2 * Limit) && !IsPlainAndHigh(prim, pos, rot, tops)) return true;
			}
			return false;
		}

		private static readonly Geometry.ParametricMesher Shapes = new();

		private static bool IsPlainAndHigh(Prim prim, LibreMetaverse.Vector3 pos, LibreMetaverse.Quaternion rot, Tops tops) {
			if (prim.Pose != null || !Geometry.ExtraParams.TryRead(prim.ExtraParams, out Geometry.SculptReference? asset) || asset != null) return false;
			// A round prim may be drawn with more sides at a cell size (ADR 0093).
			if (Geometry.ParametricMesher.NeedsFinest(prim.Shape, prim.Scale, Cell) || Shapes.GetMesh(prim.Shape, CancellationToken.None) is not { } mesh) return false;
			LibreMetaverse.Vector3 At(int vertex) {
				var p = mesh.Vertices[vertex].Position;
				return new LibreMetaverse.Vector3(p.X * prim.Scale.X, p.Y * prim.Scale.Y, p.Z * prim.Scale.Z) * rot + pos;
			}
			foreach (var (a, b, c, _) in mesh.Triangles) {
				LibreMetaverse.Vector3 p = At(a), q = At(b), r = At(c);
				double up = ((double)q.X - p.X) * ((double)r.Y - p.Y) - ((double)q.Y - p.Y) * ((double)r.X - p.X);
				if (up > 0 && tops.Near(Math.Min(p.X, Math.Min(q.X, r.X)), Math.Min(p.Y, Math.Min(q.Y, r.Y)), Math.Max(p.X, Math.Max(q.X, r.X)), Math.Max(p.Y, Math.Max(q.Y, r.Y)),
					Math.Min(p.Z, Math.Min(q.Z, r.Z)), 2 * Limit)) return false;
			}
			return true;
		}

		/// <summary>The highest ground in tiles of 16 m, for passing over what is too high up. The drawn mesh stays within its error of the terrain.</summary>
		private sealed class Tops {
			private const int Tile = 16;
			private readonly double _low;
			private readonly int _side;
			private readonly double[] _tops;

			internal Tops(DrawnGround ground, double margin) {
				_low = -margin;
				_side = (int)Math.Ceiling((256 + 2 * margin) / Tile);
				_tops = new double[_side * _side];
				for (int ty = 0; ty < _side; ++ty)
					for (int tx = 0; tx < _side; ++tx) {
						double top = double.NegativeInfinity;
						for (int y = 0; y <= Tile; ++y)
							for (int x = 0; x <= Tile; ++x) {
								double px = _low + tx * Tile + x, py = _low + ty * Tile + y;
								if (ground.Has(px, py)) top = Math.Max(top, ground.Height(px, py));
							}
						_tops[ty * _side + tx] = top + TileMesh.BaseMaxError;
					}
			}

			/// <summary>Whether something whose lowest point is <paramref name="low"/> may lie less than <paramref name="over"/> metres over the ground in a rectangle.</summary>
			internal bool Near(double minX, double minY, double maxX, double maxY, double low, double over) {
				if (!double.IsFinite(minX + minY + maxX + maxY + low)) return false;
				double end = _low + _side * Tile;
				if (maxX < _low || maxY < _low || minX > end || minY > end) return false;
				int At(double c) => (int)Math.Clamp(Math.Floor((c - _low) / Tile), 0, _side - 1);
				for (int ty = At(minY); ty <= At(maxY); ++ty)
					for (int tx = At(minX); tx <= At(maxX); ++tx)
						if (low <= _tops[ty * _side + tx] + over + BelowGround) return true;
				return false;
			}
		}

		// ---- the decision ----------------------------------------------------------------------------------------------------------------

		private struct Node {
			internal int Next, Column, Bin, Count, Afloat, Top, Opaque;
			internal long Z, Over;
			internal int X, Y, SlopeX, SlopeY;
			internal const int Bytes = 64;
		}

		/// <summary>What the decision holds for a node at most: the node and what is worked out for it, or its array while that doubles.</summary>
		internal const int BytesPerNode = 119;
		/// <summary>What a column takes: its first node, the heights, the marks and the ways.</summary>
		private const int BytesPerColumn = 33;
		/// <summary>The columns of a budgeted bake at 0.25 m to 2 m, which reads up to 15 m past the region's square, bytes.</summary>
		internal const long MostColumnBytes = 1144L * 1144 * BytesPerColumn;

		/// <summary>
		/// What of <paramref name="sources"/> is painted, or null when nothing is. The sources are only read.
		/// </summary>
		/// <param name="mostNodes">The stop line on nodes (<see cref="StructureLimits.PaintNodes"/>): one more throws <see cref="StructureLimitException"/>.</param>
		/// <param name="margin">How far past the region's square the bake reads (<see cref="StructureLimits.ReadMarginFor"/>).</param>
		/// <param name="world">The region's south-west corner in grid metres: the lattice is the grid's.</param>
		/// <param name="holding">Called with the bytes this holds before it takes more; it may throw. Null for none.</param>
		internal static GroundPaint Of(List<SourceTriangle> sources, DrawnGround ground, double margin, (double East, double North) world, CancellationToken cancellationToken,
				Action<long> holding = null, int mostNodes = int.MaxValue) {
			var tops = new Tops(ground, margin);
			int side = (int)Math.Round((256 + 2 * margin) / Cell);
			int[] first = null;
			Node[] nodes = null;
			int count = 0;
			foreach (var t in sources) {
				cancellationToken.ThrowIfCancellationRequested();
				if (!t.Normal(out double nx, out double ny, out double nz, out _) || !(nz > Upward)) continue;
				double minX = Math.Min(t.Ax, Math.Min(t.Bx, t.Cx)), maxX = Math.Max(t.Ax, Math.Max(t.Bx, t.Cx)), minY = Math.Min(t.Ay, Math.Min(t.By, t.Cy)), maxY = Math.Max(t.Ay, Math.Max(t.By, t.Cy));
				if (!tops.Near(minX, minY, maxX, maxY, Math.Min(t.Az, Math.Min(t.Bz, t.Cz)), (double)Highest / Units)) continue;
				if (first == null) {
					holding?.Invoke((long)side * side * BytesPerColumn);
					first = new int[side * side];
					Array.Fill(first, -1);
					nodes = new Node[4096];
				}
				int slopeX = (int)Math.Round(Math.Clamp(-nx / nz, -8, 8) * Units), slopeY = (int)Math.Round(Math.Clamp(-ny / nz, -8, 8) * Units);
				var mip = SurfaceLattice.Level(t, Cell / 2);
				SurfaceLattice.Sample(t, Cell / 2, (x, y, z, w0, w1, w2) => {
					long px = Round(x + margin), py = Round(y + margin);
					if (px < 0 || py < 0 || px >= (long)side * CellUnits || py >= (long)side * CellUnits || !ground.Has(x, y)) return;
					// Beyond the farthest the drawn mesh may lie from the terrain nothing needs asking of the mesh.
					double rough = z - ground.Height(x, y);
					if (rough > (double)Highest / Units + TileMesh.BaseMaxError + 0.01 || rough < (double)Deepest / Units - 0.01) return;
					double drawn = ground.Drawn(x, y, out double terrain, out double water);
					int height = (int)Round(z), over = height - (int)Round(drawn);
					if (over < Deepest || over > Highest) return;
					int column = (int)(py / CellUnits) * side + (int)(px / CellUnits), bin = height >> BinShift, at = first[column];
					while (at >= 0 && nodes[at].Bin != bin) at = nodes[at].Next;
					if (at < 0) {
						if (count >= mostNodes) throw new StructureLimitException($"more than {mostNodes} pieces of surface near the ground");
						if (count == nodes.Length) {
							holding?.Invoke((long)side * side * BytesPerColumn + 3L * nodes.Length * Node.Bytes);
							Array.Resize(ref nodes, nodes.Length * 2);
						}
						at = count++;
						nodes[at] = new Node { Next = first[column], Column = column, Bin = bin, Top = int.MinValue };
						first[column] = at;
					}
					ref var node = ref nodes[at];
					++node.Count;
					if (SurfaceLattice.Colour(t, mip, w0, w1, w2, out _)) ++node.Opaque;
					node.Z += height; node.Over += over;
					node.X += (int)(px % CellUnits); node.Y += (int)(py % CellUnits);
					node.SlopeX += slopeX; node.SlopeY += slopeY;
					// The surface's highest point in the column: its samples lie up to an eighth of a metre from the column's corners.
					node.Top = Math.Max(node.Top, height + Math.Min((Math.Abs(slopeX) + Math.Abs(slopeY)) / 16, CellUnits / 2));
					// Ground under the water with a surface over it that stands out of the water: a quay, not a bed.
					if (terrain < water - 0.001 && z > water + 0.001) ++node.Afloat;
				}, cancellationToken, world.East, world.North);
			}
			if (count == 0) return null;
			holding?.Invoke((long)side * side * BytesPerColumn + (long)nodes.Length * Node.Bytes + (long)count * 55);
			var paint = Decide(nodes, first, count, new GroundPaint(-margin, side, ground) { Nodes = count }, cancellationToken);
			paint?.FindStanding(sources, tops, world, cancellationToken);
			return paint;
		}

		/// <summary>The least a side rises over the paint beside it to be that of something standing there, units.</summary>
		private const int Rise = 32;
		/// <summary>The way a side faces: one bit for each of east, west, north and south, whichever it faces most; none for an upright normal.</summary>
		private static byte WayOf(double nx, double ny) => (byte)(nx == 0 && ny == 0 ? 0 : Math.Abs(nx) >= Math.Abs(ny) ? nx > 0 ? 1 : 2 : ny > 0 ? 4 : 8);

		/// <summary>
		/// Finds the sides that start no higher than the paint in their column or beside it and go on above it: those of a kerb, a wall or the next step, against which paving ends. They are not the paint's own,
		/// so nothing of them is left out and the solid begins where they stand, not where the first point above the paint lies. A side is followed along lines half a column apart, on each of which a
		/// triangle spans an exact range of heights.
		/// </summary>
		private void FindStanding(List<SourceTriangle> sources, Tops tops, (double East, double North) world, CancellationToken cancellationToken) {
			const double step = Cell / 2;
			Span<(double X, double Y, double Z)> corner = stackalloc (double, double, double)[3];
			foreach (var t in sources) {
				cancellationToken.ThrowIfCancellationRequested();
				if (!t.Normal(out double nx, out double ny, out double nz, out _) || nz > Upward || !(nz > -0.7)) continue;
				if (!tops.Near(Math.Min(t.Ax, Math.Min(t.Bx, t.Cx)), Math.Min(t.Ay, Math.Min(t.By, t.Cy)), Math.Max(t.Ax, Math.Max(t.Bx, t.Cx)), Math.Max(t.Ay, Math.Max(t.By, t.Cy)),
					Math.Min(t.Az, Math.Min(t.Bz, t.Cz)), (double)Highest / Units)) continue;
				byte way = WayOf(nx, ny);
				bool alongY = way is 1 or 2; // the lines are across the axis the side runs along
				double shift = alongY ? world.North : world.East;
				// In the grid's frame, as the samples are, so that neighbours follow the same lines.
				corner[0] = (t.Ax + world.East, t.Ay + world.North, t.Az); corner[1] = (t.Bx + world.East, t.By + world.North, t.Bz); corner[2] = (t.Cx + world.East, t.Cy + world.North, t.Cz);
				double Along(in (double X, double Y, double Z) p) => alongY ? p.Y : p.X;
				double from = Math.Min(Along(corner[0]), Math.Min(Along(corner[1]), Along(corner[2]))), to = Math.Max(Along(corner[0]), Math.Max(Along(corner[1]), Along(corner[2])));
				double low = _low + shift, high = low + _side * Cell;
				for (long line = (long)Math.Ceiling(Math.Max(from, low) / step - 0.5); (line + 0.5) * step <= Math.Min(to, high); ++line) {
					double at = (line + 0.5) * step;
					(double X, double Y, double Z) lowest = (0, 0, double.PositiveInfinity), highest = (0, 0, double.NegativeInfinity);
					for (int k = 0; k < 3; ++k) {
						var p = corner[k]; var q = corner[(k + 1) % 3];
						double a = Along(p), b = Along(q);
						if (Math.Min(a, b) > at || Math.Max(a, b) < at || a == b) continue;
						double s = (at - a) / (b - a);
						var r = (X: p.X + (q.X - p.X) * s, Y: p.Y + (q.Y - p.Y) * s, Z: p.Z + (q.Z - p.Z) * s);
						if (r.Z < lowest.Z) lowest = r;
						if (r.Z > highest.Z) highest = r;
					}
					if (!(lowest.Z <= highest.Z)) continue;
					int column = ColumnOf(lowest.X - world.East, lowest.Y - world.North);
					if (column < 0 || !_ground.Has(lowest.X - world.East, lowest.Y - world.North)) continue;
					double ground = _ground.Height(lowest.X - world.East, lowest.Y - world.North);
					int top = Beside(column), over = top > Solid ? top : (int)Round(ground);
					// What rises no higher than the paint is the paint's own side.
					if (highest.Z * Units < over + Rise) continue;
					if (lowest.Z <= ground + Limit) _standing[column] |= (byte)(way << 4);
					// The two triangles of a side share its diagonal: where that passes the paint's height, one of them reaches from under it to over it only with the same allowance.
					if (top <= Solid || lowest.Z * Units > top + Rise) continue;
					_standing[column] |= way;
					// A leaning side passes the paint's height in another column than its foot.
					double rise = ((double)top / Units - lowest.Z) / (highest.Z - lowest.Z);
					column = ColumnOf(lowest.X + (highest.X - lowest.X) * rise - world.East, lowest.Y + (highest.Y - lowest.Y) * rise - world.North);
					if (column >= 0) _standing[column] |= way;
				}
			}
		}

		/// <summary>How far under the ground a surface must go to be one that goes into it, and how far it may turn back on its way there or up, units.</summary>
		private const int Under = 32, Turn = 64;
		/// <summary>What a surface that leaves the ground gains on it, units, over every stretch of so many columns between the ground and twice the limit: 1 in 32, over 2 m.</summary>
		private const int Gain = 64, GainSteps = 8;
		/// <summary>The columns of a painted surface that the solid it turns into goes on under.</summary>
		private const int LapSteps = 2;
		/// <summary>The step count of a node that goes through the ground.</summary>
		private const int Crosses = int.MaxValue - 1;

		/// <summary>Whether the surface of node <paramref name="i"/> comes up out of the ground on one side of it and rises past twice the limit on the other, along either axis, and leaves the ground all the way
		/// between: one that lies along it for a stretch is a cover on it, whatever its rim does and wherever the ground falls away from under it.</summary>
		private static bool GoesThrough(int i, int[] over, int[][] links) {
			// The nodes to the first one past twice the limit, or under the ground; none when the surface turns back or ends before.
			int Rises(int[] link, Span<int> way) {
				int high = over[i];
				for (int k = 0, j = i; j >= 0 && k <= ThroughSteps; ++k, j = link[j]) {
					way[k] = over[j];
					if (over[j] > 2 * LimitUnits) return k + 1;
					if (over[j] < high - Turn) return 0;
					high = Math.Max(high, over[j]);
				}
				return 0;
			}
			int Sinks(int[] link, Span<int> way) {
				int low = over[i];
				for (int k = 0, j = i; j >= 0 && k <= ThroughSteps; ++k, j = link[j]) {
					way[k] = over[j];
					if (over[j] < -Under) return k + 1;
					if (over[j] > low + Turn) return 0;
					low = Math.Min(low, over[j]);
				}
				return 0;
			}
			Span<int> up = stackalloc int[ThroughSteps + 1], down = stackalloc int[ThroughSteps + 1], whole = stackalloc int[2 * ThroughSteps + 1];
			for (int way = 0; way < 4; ++way) {
				int rise = Rises(links[way], up), sink = rise == 0 ? 0 : Sinks(links[way ^ 1], down);
				if (sink == 0) continue;
				int length = 0;
				for (int k = sink - 1; k > 0; --k) whole[length++] = down[k];
				for (int k = 0; k < rise; ++k) whole[length++] = up[k];
				bool leaves = true;
				for (int k = 0; k + GainSteps < length && leaves; ++k) leaves = whole[k + GainSteps] - whole[k] >= Gain;
				if (leaves) return true;
			}
			return false;
		}

		/// <summary>Whether the ground drops from under a painted surface towards a way, so far that the surface, going on as it leads, is past what is looked at (<see cref="Highest"/>) and has no node there: at the edge
		/// of a pit that a roof of turf spans.</summary>
		private bool FallsAway(in Node node, int way) {
			var (dx, dy) = Ways[way];
			double x = _low + (node.Column % _side + dx + 0.5) * Cell, y = _low + (node.Column / _side + dy + 0.5) * Cell;
			if (!_ground.Has(x, y)) return false;
			// The ground must drop, not the surface rise: a blade of grass is no roof.
			double here = _ground.Height(x - dx * Cell, y - dy * Cell);
			if (here - _ground.Height(x, y) <= 2 * Limit) return false;
			long leads = node.Z + ((long)node.SlopeX * dx + (long)node.SlopeY * dy) * CellUnits / Units;
			return leads - Round(_ground.Height(x, y)) > 2 * LimitUnits;
		}

		private static long Round(double metres) => (long)Math.Round(metres * Units);

		private static GroundPaint Decide(Node[] nodes, int[] first, int count, GroundPaint paint, CancellationToken cancellationToken) {
			int side = paint._side;
			var over = new int[count];
			var counted = new int[count];
			for (int i = 0; i < count; ++i) {
				ref var n = ref nodes[i];
				int c = n.Count;
				over[i] = (int)Mean(n.Over, c);
				// What stands out of the water over a bed counts as well off the ground: a quay stays, the strip where a path meets the shore goes with its path.
				counted[i] = n.Afloat * 2 > c ? 2 * LimitUnits : Math.Clamp(over[i], 0, 2 * LimitUnits);
				n.Z = Mean(n.Z, c); n.X = (int)Mean(n.X, c); n.Y = (int)Mean(n.Y, c); n.SlopeX = (int)Mean(n.SlopeX, c); n.SlopeY = (int)Mean(n.SlopeY, c);
			}
			// The node a surface goes on to in the next column on each side: east, west, north, south.
			var links = new int[4][];
			for (int way = 0; way < 4; ++way) {
				cancellationToken.ThrowIfCancellationRequested();
				int dx = way == 0 ? 1 : way == 1 ? -1 : 0, dy = way == 2 ? 1 : way == 3 ? -1 : 0;
				var link = links[way] = new int[count];
				RenderParallelism.For(0, Chunks(count), cancellationToken, chunk => {
					for (int i = chunk * Chunk; i < Math.Min(count, (chunk + 1) * Chunk); ++i) {
						ref readonly var a = ref nodes[i];
						link[i] = -1;
						int cx = a.Column % side + dx, cy = a.Column / side + dy;
						if (cx < 0 || cy < 0 || cx >= side || cy >= side) continue;
						long best = JointUnits;
						for (int j = first[cy * side + cx]; j >= 0; j = nodes[j].Next) {
							ref readonly var b = ref nodes[j];
							long east = dx * CellUnits + b.X - a.X, north = dy * CellUnits + b.Y - a.Y;
							long leads = ((a.SlopeX + b.SlopeX) * east + (a.SlopeY + b.SlopeY) * north) / (2 * Units);
							long miss = Math.Abs(b.Z - a.Z - leads);
							if (miss < best || miss == best && (link[i] < 0 || b.Bin < nodes[link[i]].Bin)) { best = miss; link[i] = j; }
						}
					}
				});
			}
			// The vote: twice a mean along both axes of what each node counts, in sixteenths of a unit.
			var sum = new long[count]; var next = new long[count];
			var members = new int[count]; var nextMembers = new int[count];
			for (int i = 0; i < count; ++i) { sum[i] = counted[i] * 16L; members[i] = 1; }
			for (int round = 0; round < 2; ++round) {
				for (int axis = 0; axis < 2; ++axis) {
					int[] ahead = links[2 * axis], behind = links[2 * axis + 1];
					RenderParallelism.For(0, Chunks(count), cancellationToken, chunk => {
						for (int i = chunk * Chunk; i < Math.Min(count, (chunk + 1) * Chunk); ++i) {
							long s = sum[i];
							int m = members[i];
							for (int k = 0, j = ahead[i]; k < HalfWindow && j >= 0; ++k, j = ahead[j]) { s += sum[j]; m += members[j]; }
							for (int k = 0, j = behind[i]; k < HalfWindow && j >= 0; ++k, j = behind[j]) { s += sum[j]; m += members[j]; }
							next[i] = s; nextMembers[i] = m;
						}
					});
					(sum, next) = (next, sum); (members, nextMembers) = (nextMembers, members);
				}
				for (int i = 0; i < count; ++i) { sum[i] = Mean(sum[i], members[i]); members[i] = 1; }
			}
			// Steps from a painted node along the surface: 0 painted, then the columns the paint goes on under the solid, and the solid's low edge.
			var steps = members;
			const byte ground = 0, near = 1, high = 2;
			var kind = new byte[count];
			var open = new List<int>();
			bool any = false;
			for (int i = 0; i < count; ++i) {
				kind[i] = counted[i] <= LimitUnits / 4 || over[i] <= 2 * LimitUnits + Slack && sum[i] <= (LimitUnits + Slack) * 16L ? ground
					: over[i] <= 2 * LimitUnits + Slack && sum[i] <= (LimitUnits * 3 / 2 + Slack) * 16L ? near : high;
				any |= kind[i] == ground;
				if (kind[i] == near) open.Add(i);
			}
			if (!any) return null;
			// The nodes between: which reach paint, and which something higher, over other nodes between. A node's way to either is as many steps as the round it is found in.
			var reached = new byte[count];
			for (int i = 0; i < count; ++i) reached[i] = (byte)(kind[i] == ground ? 1 : kind[i] == high ? 2 : 0);
			for (int step = 0; step < JoinSteps && open.Count > 0; ++step) {
				cancellationToken.ThrowIfCancellationRequested();
				var found = new byte[open.Count];
				for (int n = 0; n < open.Count; ++n)
					foreach (var link in links) if (link[open[n]] is >= 0 and var j) found[n] |= reached[j];
				for (int n = 0; n < open.Count; ++n) reached[open[n]] |= found[n];
			}
			for (int i = 0; i < count; ++i) steps[i] = kind[i] == ground || kind[i] == near && reached[i] == 1 ? 0 : int.MaxValue;
			RenderParallelism.For(0, Chunks(count), cancellationToken, chunk => {
				for (int i = chunk * Chunk; i < Math.Min(count, (chunk + 1) * Chunk); ++i)
					if (nodes[i].Opaque * 2 > nodes[i].Count && GoesThrough(i, over, links)) steps[i] = Crosses;
			});
			for (int step = 1; step <= LipSteps; ++step) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int i = 0; i < count; ++i) {
					if (steps[i] != int.MaxValue) continue;
					foreach (var link in links) {
						int j = link[i];
						// Past the first two steps only while the surface stays low.
						if (j >= 0 && steps[j] == step - 1 && (step <= 2 || over[i] <= LimitUnits * 3 / 2)) { steps[i] = step; break; }
					}
				}
			}
			// The painted nodes next to solid ones of their surface, and those next to them.
			var laps = new byte[count];
			for (int lap = 1; lap <= LapSteps; ++lap)
				for (int i = 0; i < count; ++i) {
					if (steps[i] != 0 || laps[i] != 0 || nodes[i].Opaque * 2 <= nodes[i].Count) continue;
					for (int way = 0; way < 4 && laps[i] == 0; ++way)
						if (links[way][i] is >= 0 and var j ? lap == 1 ? steps[j] is 1 or Crosses : laps[j] == lap - 1 : lap == 1 && paint.FallsAway(nodes[i], way)) laps[i] = (byte)lap;
				}
			for (int i = 0; i < count; ++i) {
				ref readonly var n = ref nodes[i];
				int column = n.Column, top = n.Top + 10;
				if (laps[i] == 1) paint._lap[column] = Math.Max(paint._lap[column], top);
				else if (laps[i] > 1) paint._lapEnd[column] = Math.Max(paint._lapEnd[column], top);
				if (steps[i] == 0) { if (paint._top[column] <= Solid) ++paint.Painted; paint._top[column] = Math.Max(paint._top[column], top); paint._highest = Math.Max(paint._highest, top); }
				else if (paint._top[column] == Nothing) paint._top[column] = Solid;
				if (steps[i] == Crosses) {
					paint._through[column] = Math.Max(paint._through[column], top);
					if (over[i] <= 2 * LimitUnits) paint._shownTop[column] = Math.Max(paint._shownTop[column], top);
					// Where the paint begins beside it the solid reaches down to the ground, as where a path turns solid.
					foreach (var link in links) if (link[i] is >= 0 and var j && steps[j] == 0) { paint._foot[column] = Math.Max(paint._foot[column], top); break; }
				}
				if (steps[i] <= 2) paint._shownTop[column] = Math.Max(paint._shownTop[column], top);
				if (steps[i] == 1) paint._foot[column] = Math.Max(paint._foot[column], top);
				if (steps[i] is > 0 and <= LipSteps && over[i] <= LimitUnits * 3 / 2) paint._lip[column] = Math.Max(paint._lip[column], top);
			}
			return paint;
		}

		private const int Chunk = 8192;
		private static int Chunks(int count) => (count + Chunk - 1) / Chunk;
		/// <summary>The rounded mean, half up, whatever the sign.</summary>
		private static long Mean(long sum, long count) => (long)Math.Floor((2d * sum + count) / (2 * count));

		// ---- what the bake asks ----------------------------------------------------------------------------------------------------------

		private int ColumnOf(double x, double y) {
			long px = Round(x - _low), py = Round(y - _low);
			if (px < 0 || py < 0 || px >= (long)_side * CellUnits || py >= (long)_side * CellUnits) return -1;
			return (int)(py / CellUnits) * _side + (int)(px / CellUnits);
		}

		/// <summary>The highest painted height in the eight columns round a column.</summary>
		private int Beside(int column) {
			int cx = column % _side, cy = column / _side, top = Nothing;
			for (int y = Math.Max(0, cy - 1); y <= Math.Min(_side - 1, cy + 1); ++y)
				for (int x = Math.Max(0, cx - 1); x <= Math.Min(_side - 1, cx + 1); ++x) top = Math.Max(top, _top[y * _side + x]);
			return top;
		}

		/// <summary>
		/// Whether a point of a source face belongs to what is painted: an upward one in a column painted that high, or, of a side or an underside, one no higher than the
		/// paint in its column or beside it (a slab's side lies in the column after its last).
		/// </summary>
		/// <param name="way">The way a side faces (<see cref="WayOf"/>): one that something standing in the column has is not the paint's.</param>
		internal bool Covers(double x, double y, double z, bool upward, byte way = 0) {
			if (!(z * Units <= _highest + 1)) return false;
			int column = ColumnOf(x, y);
			if (column < 0 || !_ground.Has(x, y) || (_standing[column] & way) != 0) return false;
			int height = (int)Round(z), top = _top[column];
			// Paint's height is absolute, and at the edge of a pit the ground drops by metres within a column or two: what spans the pit is no higher than the paint beside it, and is not on the ground.
			if (height - (int)Round(_ground.Height(x, y)) > Highest) return false;
			if (top > Solid && height <= top) return true;
			// A surface too narrow for the columns' lattice goes with its neighbours.
			return (!upward || top == Nothing) && height <= Beside(column);
		}

		/// <summary>The terrain's height at a point; positive infinity over the void.</summary>
		internal double GroundAt(double x, double y) => _ground.Has(x, y) ? _ground.Height(x, y) : double.PositiveInfinity;

		/// <summary>As <see cref="Covers(double, double, double, bool)"/>, for a face by its normal's upward part.</summary>
		internal bool Covers(Vec3 point, Vec3 normal) => Covers(point.X, point.Y, point.Z, normal.Z > Upward, normal.Z > Upward ? (byte)0 : WayOf(normal.X, normal.Y));

		/// <summary>Whether a point lies on a surface's first columns past the paint, low enough that the solid there is made of the nearest layer, not of two (an upward point only).</summary>
		internal bool IsLip(double x, double y, double z) => ColumnOf(x, y) is >= 0 and var column && _lip[column] > Solid && Round(z) <= _lip[column];
		/// <summary>Whether a point lies on a surface that goes through the ground here (an upward point only): the solid is made of the nearest layer, above the ground and under it.</summary>
		internal bool IsThrough(double x, double y, double z) => ColumnOf(x, y) is >= 0 and var column && _through[column] > Solid && Round(z) <= _through[column];
		/// <summary>How far a painted surface lies from where it turns solid, columns, where the solid goes on under it (an upward point only); 0 where it does not.</summary>
		internal int LapAt(double x, double y, double z) {
			int column = ColumnOf(x, y);
			if (column < 0) return 0;
			long height = Round(z);
			return _lap[column] > Solid && height <= _lap[column] ? 1 : _lapEnd[column] > Solid && height <= _lapEnd[column] ? LapSteps : 0;
		}
		/// <summary>Whether a point lies on a surface that is painted beside this column and turns solid in it: that solid reaches down to the ground. What is higher in the column, as a
		/// bridge or a cloud over the path, is not that surface, and filling down from it would make a post up to it that casts a shadow.</summary>
		internal bool IsFoot(double x, double y, double z) => ColumnOf(x, y) is >= 0 and var column && _foot[column] > Solid && Round(z) <= _foot[column] + JointUnits;

		/// <summary>
		/// Leaves out the paint that nothing outside can see, such as the floor of a closed room or under a cupboard: every point above it is inside the solid, and so is
		/// that of the voxels round it (the solid's own edge moves by less than one as it is simplified). To be called once the grid is flooded; again after another bake.
		/// </summary>
		internal void Show(VoxelGrid grid, CancellationToken cancellationToken) {
			double v = grid.Voxel;
			RenderParallelism.For(0, _side, cancellationToken, cy => {
				for (int cx = 0; cx < _side; ++cx) {
					int column = cy * _side + cx;
					if (_shownTop[column] <= Solid) continue;
					double x = _low + (cx + 0.5) * Cell, y = _low + (cy + 0.5) * Cell, z = (double)_shownTop[column] / Units;
					bool open = false;
					for (int dy = -1; dy <= 1 && !open; ++dy)
						for (int dx = -1; dx <= 1 && !open; ++dx) {
							var (ax, ay, az) = grid.VoxelOf(x + dx * v, y + dy * v, z + 0.75 * v);
							var (_, _, bz) = grid.VoxelOf(x + dx * v, y + dy * v, z + 1.5 * v);
							open = grid.IsExterior(ax, ay, az) || grid.IsExterior(ax, ay, bz);
						}
					_hidden[column] = !open;
				}
			});
			CarryUnder(grid, cancellationToken);
		}

		/// <summary>The columns towards each way of <see cref="WayOf"/>'s bits.</summary>
		private static readonly (int X, int Y)[] Ways = [(1, 0), (-1, 0), (0, 1), (0, -1)];

		/// <summary>
		/// Carries paint on under what it ends at. The solid's side may lie up to a voxel farther in than the side it stands for, once it is simplified, and a texel shows an eighth of a metre round
		/// its point; bare ground would show between the two. From a standing side with paint before it the paint goes on inward as far as that, through columns that are solid at the ground, and
		/// not into the column of the side behind, so that nothing comes out behind a thin wall.
		/// </summary>
		private void CarryUnder(VoxelGrid grid, CancellationToken cancellationToken) {
			Array.Clear(_carried);
			int most = Math.Min(62, (int)Math.Ceiling(grid.Voxel / Cell) + 1);
			bool SolidAt(int cx, int cy) {
				if (cx < 0 || cy < 0 || cx >= _side || cy >= _side) return false;
				double x = _low + (cx + 0.5) * Cell, y = _low + (cy + 0.5) * Cell;
				if (!_ground.Has(x, y)) return false;
				// The first voxel over the ground.
				var (i, j, k) = grid.VoxelOf(x, y, _ground.Height(x, y) + grid.Voxel / 2);
				return grid.IsSolid(i, j, k);
			}
			for (int cy = 0; cy < _side; ++cy) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int cx = 0; cx < _side; ++cx) {
					int standing = _standing[cy * _side + cx] & 15;
					if (standing == 0) continue;
					for (int way = 0; way < 4; ++way) {
						if ((standing >> way & 1) == 0) continue;
						var (dx, dy) = Ways[way];
						bool Painted(int x, int y) => x >= 0 && y >= 0 && x < _side && y < _side && _shownTop[y * _side + x] > Solid && !_hidden[y * _side + x];
						if (!Painted(cx, cy) && !Painted(cx + dx, cy + dy)) continue;
						// As far as the last solid column of that way, and not into the one with the side that faces the other way, where what stands there ends. Only the first column may
						// hold both, when there is solid behind it too.
						int far = 16 << (way ^ 1), end = 0;
						for (int step = 0; step < most; ++step) {
							int x = cx - dx * step, y = cy - dy * step;
							if (x < 0 || y < 0 || x >= _side || y >= _side) break;
							bool ends = (_standing[y * _side + x] & far) != 0;
							if (ends && (step > 0 || !SolidAt(x - dx, y - dy))) break;
							if (SolidAt(x, y)) end = step + 1;
							if (ends) break;
						}
						for (int step = 0; step < end; ++step) {
							int x = cx - dx * step, y = cy - dy * step;
							ref byte carried = ref _carried[y * _side + x];
							if (carried == 0 || carried >> 2 > step + 1) carried = (byte)(step + 1 << 2 | way);
						}
					}
				}
			}
		}

		// ---- what the drape asks ---------------------------------------------------------------------------------------------------------

		/// <summary>Whether a texel at a point that no painted surface covers takes the colour of the paint that ends before it, under something that stands there: the way to it, east and north, and the
		/// most columns to go.</summary>
		internal bool IsCarried(double x, double y, out int east, out int north, out int columns) {
			int column = ColumnOf(x, y), carried = column < 0 ? 0 : _carried[column];
			(east, north) = Ways[carried & 3];
			columns = carried >> 2;
			return carried != 0;
		}

		/// <summary>The sources the paint is drawn from: the bake's, emitted again.</summary>
		internal void DrawFrom(Func<int, SourceTriangle> source, int count) { _source = source; _sources = count; }

		/// <summary>The highest a painted surface may lie at a point of the region's square, metres; negative infinity where nothing is painted or seen. A surface that turns solid is
		/// painted for two more columns, under the solid, so that nothing shows between the two.</summary>
		internal double TopAt(double x, double y) {
			int column = ColumnOf(x, y);
			if (column < 0 || _hidden[column]) return double.NegativeInfinity;
			int top = _shownTop[column];
			if (top <= Solid && _top[column] == Nothing) top = Beside(column);
			return top <= Solid ? double.NegativeInfinity : (double)top / Units;
		}

		/// <summary>Whether there is paint at a point that something hides (<see cref="Show"/>).</summary>
		internal bool IsHidden(double x, double y) => ColumnOf(x, y) is >= 0 and var column && _hidden[column];

		/// <summary>Hands every source triangle that may hold paint of the region's square to <paramref name="rasterizer"/>, in the bake's order.</summary>
		internal void AddTo(SurfaceRasterizer rasterizer, CancellationToken cancellationToken) {
			const int tile = 16;
			int tiles = (_side + tile - 1) / tile;
			var tops = new int[tiles * tiles];
			Array.Fill(tops, Nothing);
			for (int column = 0; column < _shownTop.Length; ++column) {
				if (_shownTop[column] <= Solid || _hidden[column]) continue;
				// A column beside a painted one may be drawn as it is, so a tile takes the columns next to it too.
				int cx = column % _side, cy = column / _side;
				for (int ty = Math.Max(0, cy - 1) / tile; ty <= Math.Min(_side - 1, cy + 1) / tile; ++ty)
					for (int tx = Math.Max(0, cx - 1) / tile; tx <= Math.Min(_side - 1, cx + 1) / tile; ++tx) tops[ty * tiles + tx] = Math.Max(tops[ty * tiles + tx], _shownTop[column]);
			}
			int At(double c) => (int)Math.Clamp(Math.Floor((c - _low) / (Cell * tile)), 0, tiles - 1);
			for (int i = 0; i < _sources; ++i) {
				if ((i & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
				var t = _source(i);
				if (!t.Normal(out _, out _, out double nz, out _) || !(nz > 0)) continue;
				double minX = Math.Min(t.Ax, Math.Min(t.Bx, t.Cx)), maxX = Math.Max(t.Ax, Math.Max(t.Bx, t.Cx)), minY = Math.Min(t.Ay, Math.Min(t.By, t.Cy)), maxY = Math.Max(t.Ay, Math.Max(t.By, t.Cy));
				if (maxX < 0 || maxY < 0 || minX > 256 || minY > 256) continue;
				double low = Math.Min(t.Az, Math.Min(t.Bz, t.Cz));
				bool near = false;
				for (int ty = At(minY); ty <= At(maxY) && !near; ++ty)
					for (int tx = At(minX); tx <= At(maxX) && !near; ++tx) near = tops[ty * tiles + tx] > Solid && low * Units <= tops[ty * tiles + tx];
				if (near) rasterizer.AddTriangle(new((float)t.Ax, (float)t.Ay, (float)t.Az), new((float)t.Bx, (float)t.By, (float)t.Bz), new((float)t.Cx, (float)t.Cy, (float)t.Cz),
					t.Ua, t.Ub, t.Uc, t.Sampler, t.Emissive, t.Smooth);
			}
		}
	}
}
