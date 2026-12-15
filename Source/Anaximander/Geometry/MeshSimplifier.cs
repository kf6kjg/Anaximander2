using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace Anaximander.Geometry;

/// <summary>One cleaned face: quantized (16-bit sample) attributes with zero-width domain axes set to zero, original TE ordinal.</summary>
internal sealed class SimplifiedFace(int ordinal, double[] positionMin, double[] positionMax, double[] texMin, double[] texMax,
        int[] position, int[] texCoord, int[] normal, bool hasNormals, int[] triangles) {
    internal int Ordinal { get; } = ordinal;
    internal double[] PositionMin { get; } = positionMin;
    internal double[] PositionMax { get; } = positionMax;
    /// <summary>Null when the face has no UVs.</summary>
    internal double[] TexMin { get; } = texMin;
    internal double[] TexMax { get; } = texMax;
    internal int[] Position { get; } = position;
    internal int[] TexCoord { get; } = texCoord;
    internal int[] Normal { get; } = normal;
    internal bool HasNormals { get; } = hasNormals;
    internal int[] Triangles { get; } = triangles;
    internal int VertexCount => Position.Length / 3;
    internal int TriangleCount => Triangles.Length / 3;
}

/// <summary>The bounded, simplified high LOD: faces in ordinal order plus the work done, for the geometry builder and tests.</summary>
internal sealed class SimplifiedMesh(ImmutableArray<SimplifiedFace> faces, int inputTriangles, int cleanTriangles, int cleanVertices,
        int pops, long steps, int collapses, bool budgetExhausted, long listVisits = 0) {
    internal ImmutableArray<SimplifiedFace> Faces { get; } = faces;
    internal int Vertices { get; } = Count(faces, true);
    internal int Triangles { get; } = Count(faces, false);
    internal int InputTriangles { get; } = inputTriangles;
    /// <summary>Triangles/vertices after cleanup (degenerates, duplicates and unused/duplicate vertices removed), before collapse.</summary>
    internal int CleanTriangles { get; } = cleanTriangles;
    internal int CleanVertices { get; } = cleanVertices;
    internal int CandidatePops { get; } = pops;
    internal long PredicateSteps { get; } = steps;
    internal int Collapses { get; } = collapses;
    /// <summary>Incidence-list entries scanned by the collapse search; bounded in proportion to the input size.</summary>
    internal long IncidenceVisits { get; } = listVisits;
    /// <summary>True when an injected operation budget ran out; the exact geometry reached so far was within the caps.</summary>
    internal bool BudgetExhausted { get; } = budgetExhausted;
    private static int Count(ImmutableArray<SimplifiedFace> faces, bool vertices) {
        int total = 0;
        foreach (var face in faces) total += vertices ? face.VertexCount : face.TriangleCount;
        return total;
    }
}

/// <summary>
/// Exact, bounded simplification of the HIGH LOD only (contract "Proposed processing limits and simplification").
/// After cleanup (zero-area and duplicate triangles, duplicate/unused vertices merged within one face) the only
/// reduction is the collapse of an unlocked interior vertex of an exact planar patch onto a neighbouring vertex.
/// A patch has one plane, one affine native-UV field and constant normals, all proven in exact integer arithmetic on
/// the encoded samples against its seed triangle. Boundary, hole, seam, crease and non-manifold vertices are locked,
/// so holes and TE faces never change; curved or non-affine geometry stays exact. When the permitted collapses cannot
/// meet the hard caps the asset is omitted: there is no lower LOD, hull, box, triangle subset or vertex clustering.
/// The target triangle count follows the prim's projected footprint (see <see cref="DetailForFootprint"/>).
/// </summary>
internal static class MeshSimplifier {
    /// <summary>Target output triangles per quantized detail (part of the cache key); the last is the hard cap.</summary>
    internal static readonly int[] DetailTriangles = [64, 256, 1024, 8192];
    /// <summary>
    /// The 3D structure bake's own tier (ADR 0060), one past <see cref="DetailTriangles"/>: the same exact collapse toward the last target,
    /// but a mesh that cannot get under the output caps is still returned, exact, up to the parser's input bounds
    /// (<see cref="MeshLimits.MaxTotalTriangles"/>, <see cref="MeshLimits.MaxTotalVertices"/>). It never reaches the processed store or the 2D
    /// picture, which still omit such a mesh.
    /// </summary>
    internal static int BakeDetail => DetailTriangles.Length;
    /// <summary>
    /// Footprints (render pixels, larger horizontal extent) below which the next lower detail is used. Thresholds follow the sculpt
    /// rule (ADR 0029): small prims get few triangles so regions with thousands of them stay inside the 262,144-triangle raster budget.
    /// </summary>
    internal static readonly double[] DetailFootprintPixels = [32, 128, 512];

    /// <summary>Quantized detail index for a prim's projected footprint. Non-finite footprints get the cheapest detail.</summary>
    internal static int DetailForFootprint(double footprintPixels) {
        if (!(footprintPixels >= DetailFootprintPixels[0])) return 0;
        for (int i = 1; i < DetailFootprintPixels.Length; ++i)
            if (footprintPixels < DetailFootprintPixels[i]) return i;
        return DetailFootprintPixels.Length;
    }

    internal sealed class BudgetExhaustedException() : Exception("The simplifier operation budget is exhausted.");

    internal sealed class Budget(MeshLimits limits) {
        internal int Pops;
        internal long Steps;
        internal int Collapses;
        /// <summary>Incidence-list entries scanned (also charged as predicate steps), for tests and diagnostics.</summary>
        internal long ListVisits;
        internal void Spend(long steps) => Steps += steps;
        internal void Scan(long entries) { ListVisits += entries; Steps += entries; }
        internal void ThrowIfExceeded() {
            if (Pops > limits.MaxCandidatePops || Steps > limits.MaxPredicateSteps) throw new BudgetExhaustedException();
        }
    }

    /// <summary>
    /// Returns the simplified mesh, or null with <paramref name="status"/> when the mesh cannot be bounded
    /// (<see cref="MeshStatus.LimitExceeded"/>) or has no drawable geometry (<see cref="MeshStatus.Invalid"/>).
    /// </summary>
    internal static SimplifiedMesh Simplify(ParsedMesh mesh, int detail, MeshLimits limits, CancellationToken cancellationToken, out MeshStatus status) {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        if ((uint)detail > (uint)BakeDetail) throw new ArgumentOutOfRangeException(nameof(detail));
        var work = new MeshWork(cancellationToken, limits.Checkpoint);
        bool bake = detail == BakeDetail;
        int target = Math.Min(DetailTriangles[Math.Min(detail, DetailTriangles.Length - 1)], limits.MaxOutputTriangles);
        // The hard caps: one simplified mesh, or for the bake tier the parser's own input bounds.
        int triangleCap = bake ? limits.MaxTotalTriangles : limits.MaxOutputTriangles;
        int vertexCap = bake ? limits.MaxTotalVertices : limits.MaxOutputVertices;

        var faces = new List<SimplifiedFace>();
        foreach (var slot in mesh.Slots) {
            if (slot == null) continue;
            var clean = Clean(slot, work);
            if (clean != null) faces.Add(clean);
        }
        int inputTriangles = mesh.TotalTriangles;
        int cleanTriangles = Total(faces, false), cleanVertices = Total(faces, true);
        if (faces.Count == 0) { status = MeshStatus.Invalid; return null; }

        var budget = new Budget(limits);
        var simplifiers = new FaceSimplifier[faces.Count];
        bool exhausted = false;
        try {
            if (cleanTriangles > target || cleanVertices > vertexCap) {
                // Pass 1: each face gets its proportional share of the target.
                for (int i = 0; i < faces.Count; ++i) {
                    var face = faces[i];
                    int triangleShare = Math.Max((int)((long)face.TriangleCount * target / cleanTriangles), Math.Min(face.TriangleCount, 16));
                    int vertexShare = cleanVertices > vertexCap ? (int)((long)face.VertexCount * vertexCap / cleanVertices) : int.MaxValue;
                    if (face.TriangleCount <= triangleShare && face.VertexCount <= vertexShare) continue;
                    simplifiers[i] = new FaceSimplifier(face, budget, work, limits);
                    simplifiers[i].Run(triangleShare, vertexShare);
                }
                // Pass 2: faces that stopped at their share (not because nothing more is permitted) absorb the remaining excess, largest first.
                int excessTriangles = Math.Max(0, LiveTotal(faces, simplifiers, false) - target);
                int excessVertices = Math.Max(0, LiveTotal(faces, simplifiers, true) - vertexCap);
                var order = new List<int>();
                for (int i = 0; i < faces.Count; ++i) order.Add(i);
                order.Sort((a, b) => {
                    int byTriangles = LiveCount(faces, simplifiers, b, false).CompareTo(LiveCount(faces, simplifiers, a, false));
                    return byTriangles != 0 ? byTriangles : a.CompareTo(b);
                });
                foreach (int i in order) {
                    if (excessTriangles == 0 && excessVertices == 0) break;
                    simplifiers[i] ??= new FaceSimplifier(faces[i], budget, work, limits);
                    var s = simplifiers[i];
                    if (s.Stuck) continue;
                    int beforeTriangles = s.LiveTriangles, beforeVertices = s.LiveVertices;
                    s.Run(Math.Max(0, beforeTriangles - excessTriangles), excessVertices > 0 ? Math.Max(0, beforeVertices - excessVertices) : int.MaxValue);
                    excessTriangles = Math.Max(0, excessTriangles - (beforeTriangles - s.LiveTriangles));
                    excessVertices = Math.Max(0, excessVertices - (beforeVertices - s.LiveVertices));
                }
            }
        }
        catch (BudgetExhaustedException) { exhausted = true; }

        var result = ImmutableArray.CreateBuilder<SimplifiedFace>(faces.Count);
        int vertices = 0, triangles = 0;
        for (int i = 0; i < faces.Count; ++i) {
            var face = simplifiers[i]?.Compact() ?? faces[i];
            if (face.TriangleCount == 0) continue;
            result.Add(face);
            vertices += face.VertexCount; triangles += face.TriangleCount;
        }
        // The hard caps are the contract: a mesh that exact collapses cannot bring inside them is omitted. The target alone is advisory.
        if (triangles == 0) { status = MeshStatus.Invalid; return null; }
        if (triangles > triangleCap || vertices > vertexCap) { status = MeshStatus.LimitExceeded; return null; }
        status = MeshStatus.Ok;
        return new SimplifiedMesh(result.ToImmutable(), inputTriangles, cleanTriangles, cleanVertices, budget.Pops, budget.Steps, budget.Collapses, exhausted, budget.ListVisits);
    }

    private static int Total(List<SimplifiedFace> faces, bool vertices) {
        int total = 0;
        foreach (var face in faces) total += vertices ? face.VertexCount : face.TriangleCount;
        return total;
    }

    private static int LiveCount(List<SimplifiedFace> faces, FaceSimplifier[] simplifiers, int i, bool vertices) =>
        simplifiers[i] != null ? (vertices ? simplifiers[i].LiveVertices : simplifiers[i].LiveTriangles) : (vertices ? faces[i].VertexCount : faces[i].TriangleCount);

    private static int LiveTotal(List<SimplifiedFace> faces, FaceSimplifier[] simplifiers, bool vertices) {
        int total = 0;
        for (int i = 0; i < faces.Count; ++i) total += LiveCount(faces, simplifiers, i, vertices);
        return total;
    }

    // ---- Cleanup ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Removes zero-area triangles (exact, on the encoded samples), exact duplicate triangles of equal orientation and
    /// attributes, merges identical (position, normal, UV) vertices within the face and drops unused vertices. Source
    /// triangle order and first-use vertex order make it deterministic. Returns null when nothing drawable remains.
    /// </summary>
    internal static SimplifiedFace Clean(MeshFaceData face, MeshWork work) {
        bool[] flatPosition = new bool[3], flatTexture = new bool[2];
        for (int a = 0; a < 3; ++a) flatPosition[a] = face.PositionMin[a] == face.PositionMax[a];
        bool hasTexture = face.TexCoord != null, hasNormals = face.Normal != null;
        if (hasTexture) for (int a = 0; a < 2; ++a) flatTexture[a] = face.TexMin[a] == face.TexMax[a];

        long Pos(int vertex, int axis) => flatPosition[axis] ? 0 : face.Position[vertex * 3 + axis];
        var ids = new Dictionary<(ulong, ulong), int>();
        var positions = new List<int>(); var textures = new List<int>(); var normals = new List<int>();
        var triangles = new List<int>();
        var seen = new HashSet<(int, int, int)>();
        int count = face.Indices.Length / 3;
        for (int t = 0; t < count; ++t) {
            if ((t & 1023) == 0) work.Check(MeshStage.Cleanup, t);
            int a = face.Indices[t * 3], b = face.Indices[t * 3 + 1], c = face.Indices[t * 3 + 2];
            long e1x = Pos(b, 0) - Pos(a, 0), e1y = Pos(b, 1) - Pos(a, 1), e1z = Pos(b, 2) - Pos(a, 2);
            long e2x = Pos(c, 0) - Pos(a, 0), e2y = Pos(c, 1) - Pos(a, 1), e2z = Pos(c, 2) - Pos(a, 2);
            if (e1y * e2z - e1z * e2y == 0 && e1z * e2x - e1x * e2z == 0 && e1x * e2y - e1y * e2x == 0) continue; // zero area
            int va = Id(a), vb = Id(b), vc = Id(c);
            // Canonical rotation so the same oriented triangle is found whichever vertex it starts at.
            (int, int, int) key = va <= vb && va <= vc ? (va, vb, vc) : vb <= vc ? (vb, vc, va) : (vc, va, vb);
            if (!seen.Add(key)) continue;
            triangles.Add(va); triangles.Add(vb); triangles.Add(vc);
        }
        if (triangles.Count == 0) return null;
        return new SimplifiedFace(face.Ordinal, face.PositionMin, face.PositionMax, hasTexture ? face.TexMin : null, hasTexture ? face.TexMax : null,
            positions.ToArray(), textures.ToArray(), normals.ToArray(), hasNormals, triangles.ToArray());

        int Id(int vertex) {
            int p0 = (int)Pos(vertex, 0), p1 = (int)Pos(vertex, 1), p2 = (int)Pos(vertex, 2);
            int u0 = hasTexture && !flatTexture[0] ? face.TexCoord[vertex * 2] : 0, u1 = hasTexture && !flatTexture[1] ? face.TexCoord[vertex * 2 + 1] : 0;
            int n0 = hasNormals ? face.Normal[vertex * 3] : 0, n1 = hasNormals ? face.Normal[vertex * 3 + 1] : 0, n2 = hasNormals ? face.Normal[vertex * 3 + 2] : 0;
            var key = ((ulong)(uint)p0 | (ulong)(uint)p1 << 16 | (ulong)(uint)p2 << 32 | (ulong)(uint)u0 << 48,
                (ulong)(uint)n0 | (ulong)(uint)n1 << 16 | (ulong)(uint)n2 << 32 | (ulong)(uint)u1 << 48);
            if (ids.TryGetValue(key, out int id)) return id;
            id = ids.Count;
            ids.Add(key, id);
            positions.Add(p0); positions.Add(p1); positions.Add(p2);
            textures.Add(u0); textures.Add(u1);
            normals.Add(n0); normals.Add(n1); normals.Add(n2);
            return id;
        }
    }

    // ---- Per-face collapse ------------------------------------------------------------------------------------

    /// <summary>Indexed min-heap of undirected edges, one entry per live edge: ordered by squared edge length, then canonical endpoint ids.</summary>
    private sealed class EdgeHeap(int capacity) {
        private readonly long[] _key = new long[Math.Max(capacity, 1)];
        private readonly long[] _priority = new long[Math.Max(capacity, 1)];
        private readonly Dictionary<long, int> _index = new(EdgeKeyComparer.Instance);
        private int _count;
        internal int Count => _count;
        internal bool Contains(long key) => _index.ContainsKey(key);

        private bool Less(int a, int b) => _priority[a] < _priority[b] || (_priority[a] == _priority[b] && _key[a] < _key[b]);

        private void Swap(int a, int b) {
            (_key[a], _key[b]) = (_key[b], _key[a]);
            (_priority[a], _priority[b]) = (_priority[b], _priority[a]);
            _index[_key[a]] = a; _index[_key[b]] = b;
        }

        private void Up(int i) {
            while (i > 0) {
                int parent = (i - 1) / 2;
                if (!Less(i, parent)) break;
                Swap(i, parent); i = parent;
            }
        }

        private void Down(int i) {
            while (true) {
                int left = 2 * i + 1, right = left + 1, smallest = i;
                if (left < _count && Less(left, smallest)) smallest = left;
                if (right < _count && Less(right, smallest)) smallest = right;
                if (smallest == i) return;
                Swap(i, smallest); i = smallest;
            }
        }

        internal void Push(long key, long priority) {
            if (_count == _key.Length) throw new InvalidOperationException("The edge heap exceeded its capacity.");
            _key[_count] = key; _priority[_count] = priority; _index.Add(key, _count);
            Up(_count++);
        }

        internal long Pop() {
            long key = _key[0];
            RemoveAt(0);
            return key;
        }

        internal void Remove(long key) {
            if (_index.TryGetValue(key, out int i)) RemoveAt(i);
        }

        private void RemoveAt(int i) {
            long key = _key[i];
            int last = --_count;
            if (i != last) {
                _key[i] = _key[last]; _priority[i] = _priority[last]; _index[_key[i]] = i;
                _index.Remove(key);
                Up(i); Down(i);
            }
            else _index.Remove(key);
        }
    }

    /// <summary>Edge keys pack two ids into one long; the default long hash (xor of the halves) collides massively on grids, so mix them.</summary>
    private sealed class EdgeKeyComparer : IEqualityComparer<long> {
        internal static readonly EdgeKeyComparer Instance = new();
        public bool Equals(long x, long y) => x == y;
        public int GetHashCode(long key) => (int)(((ulong)key * 0x9E3779B97F4A7C15UL) >> 32);
    }

    private static long EdgeKey(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    /// <summary>Everything proven about one patch's seed triangle, in exact Int64 arithmetic on encoded samples.</summary>
    private readonly struct Seed {
        internal readonly long P0X, P0Y, P0Z, NX, NY, NZ, Det, E1I, E1J, E2I, E2J;
        internal readonly int I, J, K, Sign;
        internal readonly long U00, U01, U02, U10, U11, U12; // [component][vertex]
        internal readonly int N0, N1, N2;
        internal readonly bool Usable;

        internal Seed(FaceSimplifier f, int t) {
            int[] tri = f.Triangles; int a = tri[3 * t], b = tri[3 * t + 1], c = tri[3 * t + 2];
            var p = f.Face.Position;
            P0X = p[a * 3]; P0Y = p[a * 3 + 1]; P0Z = p[a * 3 + 2];
            long e1x = p[b * 3] - P0X, e1y = p[b * 3 + 1] - P0Y, e1z = p[b * 3 + 2] - P0Z;
            long e2x = p[c * 3] - P0X, e2y = p[c * 3 + 1] - P0Y, e2z = p[c * 3 + 2] - P0Z;
            NX = e1y * e2z - e1z * e2y; NY = e1z * e2x - e1x * e2z; NZ = e1x * e2y - e1y * e2x;
            long ax = Math.Abs(NX), ay = Math.Abs(NY), az = Math.Abs(NZ);
            K = ax >= ay && ax >= az ? 0 : ay >= az ? 1 : 2;
            I = (K + 1) % 3; J = (K + 2) % 3;
            Det = K == 0 ? NX : K == 1 ? NY : NZ;
            Sign = Det > 0 ? 1 : -1;
            E1I = I == 0 ? e1x : I == 1 ? e1y : e1z; E1J = J == 0 ? e1x : J == 1 ? e1y : e1z;
            E2I = I == 0 ? e2x : I == 1 ? e2y : e2z; E2J = J == 0 ? e2x : J == 1 ? e2y : e2z;
            var uv = f.Face.TexCoord;
            U00 = uv[a * 2]; U01 = uv[b * 2]; U02 = uv[c * 2];
            U10 = uv[a * 2 + 1]; U11 = uv[b * 2 + 1]; U12 = uv[c * 2 + 1];
            var n = f.Face.Normal;
            N0 = f.Face.HasNormals ? n[a * 3] : 0; N1 = f.Face.HasNormals ? n[a * 3 + 1] : 0; N2 = f.Face.HasNormals ? n[a * 3 + 2] : 0;
            Usable = !f.Face.HasNormals
                || (n[b * 3] == N0 && n[b * 3 + 1] == N1 && n[b * 3 + 2] == N2 && n[c * 3] == N0 && n[c * 3 + 1] == N1 && n[c * 3 + 2] == N2);
        }
    }

    /// <summary>Collapses unlocked interior vertices of one face's exact planar patches. See <see cref="MeshSimplifier"/>.</summary>
    internal sealed class FaceSimplifier {
        internal readonly SimplifiedFace Face;
        internal readonly int[] Triangles;
        private readonly Budget _budget;
        private readonly MeshWork _work;
        private readonly MeshLimits _limits;
        private readonly int _vertexCount;
        private readonly bool[] _dead, _alive, _removable;
        private readonly int[] _patch;
        private readonly List<(int I, int J, int Sign)> _patchAxes = new();
        // Incidence lists may hold dead triangles (tombstones) so that a removal from a huge hub costs O(1); the live
        // valence is tracked separately and lists are purged before they are ever scanned (amortized by the removals).
        private readonly List<int>[] _incident;
        private readonly int[] _valence;
        private readonly EdgeHeap _heap;
        private readonly int[] _lookupStamp, _lookupValue, _markStamp, _seenStamp;
        private int _stamp;

        internal int LiveTriangles { get; private set; }
        internal int LiveVertices { get; private set; }
        /// <summary>True once no permitted collapse remains.</summary>
        internal bool Stuck { get; private set; }

        internal FaceSimplifier(SimplifiedFace face, Budget budget, MeshWork work, MeshLimits limits) {
            Face = face; _budget = budget; _work = work; _limits = limits;
            int n = _vertexCount = face.VertexCount, m = face.TriangleCount;
            Triangles = (int[])face.Triangles.Clone();
            _dead = new bool[m]; _patch = new int[m]; Array.Fill(_patch, -1);
            _alive = new bool[n]; Array.Fill(_alive, true);
            _removable = new bool[n];
            _lookupStamp = new int[n]; _lookupValue = new int[n]; _markStamp = new int[n]; _seenStamp = new int[n];
            LiveTriangles = m; LiveVertices = n;
            _incident = new List<int>[n];
            _valence = new int[n];
            for (int v = 0; v < n; ++v) _incident[v] = new List<int>(6);
            for (int t = 0; t < m; ++t) {
                if ((t & 1023) == 0) work.Check(MeshStage.Simplify, t);
                for (int k = 0; k < 3; ++k) { _incident[Triangles[3 * t + k]].Add(t); ++_valence[Triangles[3 * t + k]]; }
            }
            _budget.Spend(3L * m);
            _budget.ThrowIfExceeded();

            // Directed edges: a boundary or non-manifold edge is not matched by exactly one opposite directed edge.
            var directed = new Dictionary<long, int>(checked(m * 3), EdgeKeyComparer.Instance);
            for (int t = 0; t < m; ++t)
                for (int k = 0; k < 3; ++k) {
                    long key = Directed(Triangles[3 * t + k], Triangles[3 * t + (k + 1) % 3]);
                    if (!directed.TryAdd(key, t)) directed[key] = -1;
                }
            var locked = new bool[n];
            for (int t = 0; t < m; ++t) {
                if ((t & 1023) == 0) work.Check(MeshStage.Simplify, t);
                for (int k = 0; k < 3; ++k) {
                    int a = Triangles[3 * t + k], b = Triangles[3 * t + (k + 1) % 3];
                    if (!Good(directed, a, b)) locked[a] = locked[b] = true;
                }
            }
            _budget.Spend(6L * m);
            _budget.ThrowIfExceeded();
            BuildPatches(directed);
            _budget.ThrowIfExceeded();

            for (int v = 0; v < n; ++v) {
                var incident = _incident[v];
                if (locked[v] || incident.Count < 3) continue;
                int patch = _patch[incident[0]];
                bool single = true;
                foreach (int t in incident) single &= _patch[t] == patch;
                _removable[v] = single;
            }
            _heap = new EdgeHeap(checked(m * 3));
            for (int t = 0; t < m; ++t) {
                if ((t & 1023) == 0) work.Check(MeshStage.Simplify, t);
                for (int k = 0; k < 3; ++k) {
                    int a = Triangles[3 * t + k], b = Triangles[3 * t + (k + 1) % 3];
                    if (a < b && Good(directed, a, b) && (_removable[a] || _removable[b])) Push(a, b);
                }
            }
        }

        private static long Directed(int a, int b) => ((long)a << 32) | (uint)b;

        private static bool Good(Dictionary<long, int> directed, int a, int b) =>
            directed.TryGetValue(Directed(a, b), out int forward) && forward >= 0 && directed.TryGetValue(Directed(b, a), out int backward) && backward >= 0;

        private long Length2(int a, int b) {
            var p = Face.Position;
            long dx = p[a * 3] - p[b * 3], dy = p[a * 3 + 1] - p[b * 3 + 1], dz = p[a * 3 + 2] - p[b * 3 + 2];
            return dx * dx + dy * dy + dz * dz;
        }

        private void Push(int a, int b) {
            long key = EdgeKey(a, b);
            if (_heap.Contains(key)) return;
            _heap.Push(key, Length2(a, b));
            _budget.Spend(1);
        }

        // ---- Patches ----

        /// <summary>
        /// Connected planar patches, grown over manifold shared edges. Every member is proven against the SAME seed
        /// triangle (plane, orientation, affine native-UV field, constant normals), never against a neighbour chain.
        /// </summary>
        private void BuildPatches(Dictionary<long, int> directed) {
            int m = Triangles.Length / 3;
            var queue = new Queue<int>();
            int visited = 0;
            for (int seed = 0; seed < m; ++seed) {
                if (_patch[seed] >= 0) continue;
                if ((seed & 255) == 0) { _work.Check(MeshStage.Simplify, seed); _budget.ThrowIfExceeded(); }
                var info = new Seed(this, seed);
                int id = _patchAxes.Count;
                _patchAxes.Add((info.I, info.J, info.Sign));
                _patch[seed] = id;
                if (!info.Usable) continue; // varying encoded normals on one triangle: a patch of one
                queue.Enqueue(seed);
                while (queue.Count > 0) {
                    int t = queue.Dequeue();
                    if ((++visited & 255) == 0) { _work.Check(MeshStage.Simplify, visited); _budget.ThrowIfExceeded(); }
                    for (int k = 0; k < 3; ++k) {
                        int a = Triangles[3 * t + k], b = Triangles[3 * t + (k + 1) % 3];
                        if (!Good(directed, a, b)) continue;
                        int neighbour = directed[Directed(b, a)];
                        _budget.Spend(12);
                        if (_patch[neighbour] < 0 && Member(neighbour, in info)) { _patch[neighbour] = id; queue.Enqueue(neighbour); }
                    }
                }
            }
        }

        private bool Member(int t, in Seed s) {
            var p = Face.Position; var uv = Face.TexCoord; var n = Face.Normal;
            int a = Triangles[3 * t], b = Triangles[3 * t + 1], c = Triangles[3 * t + 2];
            long ax = p[a * 3 + s.I], ay = p[a * 3 + s.J];
            long det = ((long)p[b * 3 + s.I] - ax) * ((long)p[c * 3 + s.J] - ay) - ((long)p[b * 3 + s.J] - ay) * ((long)p[c * 3 + s.I] - ax);
            if (det == 0 || (det > 0) != (s.Sign > 0)) return false;
            for (int k = 0; k < 3; ++k) {
                int v = k == 0 ? a : k == 1 ? b : c;
                long dx = p[v * 3] - s.P0X, dy = p[v * 3 + 1] - s.P0Y, dz = p[v * 3 + 2] - s.P0Z;
                if (s.NX * dx + s.NY * dy + s.NZ * dz != 0) return false; // coplanar with the seed
                long di = (s.I == 0 ? dx : s.I == 1 ? dy : dz), dj = (s.J == 0 ? dx : s.J == 1 ? dy : dz);
                long lambda1 = di * s.E2J - dj * s.E2I, lambda2 = s.E1I * dj - s.E1J * di; // barycentric numerators over s.Det
                if (!OnAffine(uv[v * 2], s.U00, s.U01, s.U02, lambda1, lambda2, s.Det)
                    || !OnAffine(uv[v * 2 + 1], s.U10, s.U11, s.U12, lambda1, lambda2, s.Det)) return false;
                if (Face.HasNormals && (n[v * 3] != s.N0 || n[v * 3 + 1] != s.N1 || n[v * 3 + 2] != s.N2)) return false;
            }
            return true;
        }

        private static bool OnAffine(long value, long w0, long w1, long w2, long lambda1, long lambda2, long det) =>
            value * det == w0 * det + (w1 - w0) * lambda1 + (w2 - w0) * lambda2;

        // ---- Collapse ----

        internal void Run(int triangleTarget, int vertexTarget) {
            while (LiveTriangles > triangleTarget || LiveVertices > vertexTarget) {
                if (_heap.Count == 0) { Stuck = true; return; }
                _budget.ThrowIfExceeded();
                long key = _heap.Pop();
                ++_budget.Pops;
                _work.Check(MeshStage.Simplify, _budget.Pops);
                int a = (int)(key >> 32), b = (int)(key & 0xffffffff);
                if (!_alive[a] || !_alive[b]) continue;
                // The lower original id survives first; the other direction is tried if the first is not permitted.
                if (_removable[b] && TryCollapse(b, a)) continue;
                if (_removable[a]) TryCollapse(a, b);
            }
        }

        private long Orientation(int patch, int p, int q, int r) {
            var (i, j, sign) = _patchAxes[patch];
            var pos = Face.Position;
            long pi = pos[p * 3 + i], pj = pos[p * 3 + j];
            long det = ((long)pos[q * 3 + i] - pi) * ((long)pos[r * 3 + j] - pj) - ((long)pos[q * 3 + j] - pj) * ((long)pos[r * 3 + i] - pi);
            return sign > 0 ? det : -det;
        }

        /// <summary>Removes <paramref name="v"/> by moving its fan onto the existing vertex <paramref name="u"/>; all-or-nothing.</summary>
        private bool TryCollapse(int v, int u) {
            int d = _valence[v];
            if (d < 3 || d > _limits.MaxLocalFan) return false;
            if (_valence[u] + d - 4 > _limits.MaxLocalFan) return false; // keep local neighbourhoods small and exact
            var iv = Live(v); var iu = Live(u);
            _budget.Spend(d + iu.Count + 8);
            int patch = _patch[iv[0]];
            var pos = Face.Position;

            // The fan around v as an ordered ring: triangle s is (v, ring[s], ring[s+1]).
            Span<int> firstOfTriangle = stackalloc int[d], secondOfTriangle = stackalloc int[d];
            int stamp = ++_stamp;
            for (int i = 0; i < d; ++i) {
                int baseIndex = 3 * iv[i];
                int rotation = Triangles[baseIndex] == v ? 0 : Triangles[baseIndex + 1] == v ? 1 : 2;
                firstOfTriangle[i] = Triangles[baseIndex + (rotation + 1) % 3];
                secondOfTriangle[i] = Triangles[baseIndex + (rotation + 2) % 3];
                if (_lookupStamp[firstOfTriangle[i]] == stamp) return false; // pinched neighbourhood
                _lookupStamp[firstOfTriangle[i]] = stamp; _lookupValue[firstOfTriangle[i]] = i;
            }
            Span<int> ring = stackalloc int[d], ringTriangle = stackalloc int[d];
            ulong visited = 0; int current = 0;
            for (int s = 0; s < d; ++s) {
                if ((visited & (1UL << current)) != 0) return false;
                visited |= 1UL << current;
                ring[s] = firstOfTriangle[current]; ringTriangle[s] = iv[current];
                int next = secondOfTriangle[current];
                if (_lookupStamp[next] != stamp) return false;
                current = _lookupValue[next];
            }
            if (current != 0) return false; // not a single closed fan

            int uIndex = -1;
            for (int s = 0; s < d; ++s) if (ring[s] == u) { uIndex = s; break; }
            if (uIndex < 0) return false;
            int w1 = ring[(uIndex + 1) % d], w2 = ring[(uIndex + d - 1) % d];
            int t1 = ringTriangle[uIndex], t2 = ringTriangle[(uIndex + d - 1) % d]; // (v,u,w1) and (v,w2,u)

            // The ring must wind exactly once around v with every old triangle positive: a simple star-shaped polygon.
            int winding = 0;
            var (pi, pj, sign) = _patchAxes[patch];
            for (int s = 0; s < d; ++s) {
                int a = ring[s], b = ring[(s + 1) % d];
                if (Orientation(patch, v, a, b) <= 0) return false;
                long ay = (long)sign * ((long)pos[a * 3 + pj] - pos[v * 3 + pj]), by = (long)sign * ((long)pos[b * 3 + pj] - pos[v * 3 + pj]);
                if (ay <= 0 && by > 0) ++winding;
            }
            _budget.Spend(2L * d);
            if (winding != 1) return false;

            // Edge link condition: the only common neighbours of u and v are the two opposite vertices.
            int mark = ++_stamp;
            for (int s = 0; s < d; ++s) _markStamp[ring[s]] = mark;
            int common = 0;
            foreach (int t in iu)
                for (int k = 0; k < 3; ++k) {
                    int x = Triangles[3 * t + k];
                    if (x == u || x == v || _markStamp[x] != mark || _seenStamp[x] == mark) continue;
                    _seenStamp[x] = mark; ++common;
                }
            _budget.Spend(3L * iu.Count);
            if (common != 2) return false;

            // Every new fan triangle (u, a, b) must keep the patch orientation strictly positive.
            for (int s = 0; s < d; ++s) {
                int a = ring[s], b = ring[(s + 1) % d];
                if (a == u || b == u) continue;
                if (Orientation(patch, u, a, b) <= 0) return false;
            }
            _budget.Spend(d);

            // Commit: no further checks can fail.
            _dead[t1] = true; _dead[t2] = true;
            iu.Remove(t1); iu.Remove(t2); // u has at most a few dozen live entries here
            _valence[u] -= 2; --_valence[w1]; --_valence[w2]; // w1/w2 keep a tombstone: removal from a hub is O(1)
            foreach (int t in iv) {
                if (t == t1 || t == t2) continue;
                for (int k = 0; k < 3; ++k) if (Triangles[3 * t + k] == v) Triangles[3 * t + k] = u;
                iu.Add(t); ++_valence[u];
            }
            iv.Clear(); _valence[v] = 0;
            _alive[v] = false;
            LiveTriangles -= 2; --LiveVertices; ++_budget.Collapses;
            for (int s = 0; s < d; ++s) _heap.Remove(EdgeKey(v, ring[s]));
            // Edges around every vertex whose fan changed may have become permitted (a rejected edge is not queued).
            for (int s = 0; s < d; ++s) {
                int x = ring[s];
                // A vertex above the fan cap can be neither collapsed (fan too large) nor survive a collapse (valence limit),
                // so no edge at it can have become permitted: skipping it is exact and keeps hubs from costing O(valence).
                if (_valence[x] > _limits.MaxLocalFan + 1) continue;
                var around = Live(x);
                _budget.Scan(around.Count);
                foreach (int t in around)
                    for (int k = 0; k < 3; ++k) {
                        int y = Triangles[3 * t + k];
                        if (y != x && (_removable[x] || _removable[y])) Push(x, y);
                    }
            }
            return true;
        }

        /// <summary>The incidence list of <paramref name="v"/> without tombstones (purged in place, charged to the budget).</summary>
        private List<int> Live(int v) {
            var list = _incident[v];
            if (list.Count != _valence[v]) {
                _budget.Scan(list.Count);
                list.RemoveAll(t => _dead[t]);
            }
            return list;
        }

        /// <summary>The surviving triangles in source order with vertices renumbered in first-use order.</summary>
        internal SimplifiedFace Compact() {
            var map = new int[_vertexCount];
            Array.Fill(map, -1);
            var positions = new List<int>(); var textures = new List<int>(); var normals = new List<int>();
            var triangles = new List<int>(LiveTriangles * 3);
            for (int t = 0; t < _dead.Length; ++t) {
                if (_dead[t]) continue;
                for (int k = 0; k < 3; ++k) {
                    int v = Triangles[3 * t + k];
                    if (map[v] < 0) {
                        map[v] = positions.Count / 3;
                        positions.Add(Face.Position[v * 3]); positions.Add(Face.Position[v * 3 + 1]); positions.Add(Face.Position[v * 3 + 2]);
                        textures.Add(Face.TexCoord[v * 2]); textures.Add(Face.TexCoord[v * 2 + 1]);
                        normals.Add(Face.Normal[v * 3]); normals.Add(Face.Normal[v * 3 + 1]); normals.Add(Face.Normal[v * 3 + 2]);
                    }
                    triangles.Add(map[v]);
                }
            }
            return new SimplifiedFace(Face.Ordinal, Face.PositionMin, Face.PositionMax, Face.TexMin, Face.TexMax,
                positions.ToArray(), textures.ToArray(), normals.ToArray(), Face.HasNormals, triangles.ToArray());
        }
    }
}
