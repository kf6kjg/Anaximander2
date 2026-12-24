using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using DataReader;
using LibreMetaverse;
using Anaximander.Geometry.PrimMesher;
using Profile = Anaximander.Geometry.PrimMesher.Profile;
using Path = Anaximander.Geometry.PrimMesher.Path;

namespace Anaximander.Geometry {
    /// <summary>Bounded coarse extrusion using the pinned BSD PrimMesher profile/path generators.</summary>
    public sealed class ParametricMesher {
        public const int MaximumVertices = 24576;
        public const int MaximumTriangles = MaximumVertices / 3;
        public const int MaximumCachedShapes = 256;
        private const int MaximumNodes = 128;
        private const int MaximumProfileVertices = 64;
        private const int CircularSteps = 12;
        /// <summary>
        /// The sides of a circle, and the steps of a circular path round, of the finest mesh (ADR 0093): the viewer's own at its highest detail, its smoothest
        /// drawing of a prim (Firestorm f73fec741f, <c>llvolume.h</c> <c>MIN_DETAIL_FACES</c> 6 times <c>llvolumemgr.cpp</c> <c>mDetailScales</c> 4;
        /// <c>llvolume.cpp</c> <c>LLProfile::generate</c>, <c>LLPath::generate</c>).
        /// </summary>
        internal const int FinestSteps = 24;
        /// <summary>The bounds of the finest mesh: 4 revolutions of 48 steps (a fully twisted path) of a hollow circle.</summary>
        internal const int FinestMaximumTriangles = 24576;
        private const int FinestMaximumNodes = 200;
        private static readonly object CacheLock = new();
        private static readonly Dictionary<(PrimShape Shape, bool Finest), LinkedListNode<((PrimShape Shape, bool Finest) Key, GeometryMesh Mesh)>> Cache = new();
        private static readonly LinkedList<((PrimShape Shape, bool Finest) Key, GeometryMesh Mesh)> Lru = new();

        public GeometryMesh GetMesh(PrimShape shape, CancellationToken cancellationToken) => GetMesh(shape, false, cancellationToken);

        /// <summary>
        /// Whether the ordinary mesh of a round or curved shape at <paramref name="scale"/> can lie more than half of <paramref name="cell"/> metres inside
        /// the curve it stands for, so that a cell size asks for the finest one (ADR 0093). Half a cell is what the bake's simplification may move a surface.
        /// A chord of a circle of radius r over the angle a lies r (1 - cos a/2) inside it. A circular path adds its own, at the radius of half the prim's
        /// largest side and with the twist between two steps added to the angle. A straight path is no curve; its twist already has more steps than the
        /// viewer's.
        /// </summary>
        internal static bool NeedsFinest(PrimShape shape, Vector3 scale, double cell) {
            if (shape == null || !Supported(shape)) return false;
            bool circular = shape.PathCurve == 32;
            bool round = (shape.ProfileCurve & 15) is 0 or 5 || shape.ProfileHollow > 0 && (shape.ProfileCurve & 240) == 16;
            if (!circular && !round) return false;
            static double Sag(double diameter, double angle) => diameter / 2 * (1 - Math.Cos(Math.Min(angle, Math.PI) / 2));
            const double step = 2 * Math.PI / CircularSteps;
            if (!circular) return Sag(Math.Max(scale.X, scale.Y), step) > cell / 2;
            double across = Math.Max(scale.Y, scale.Z), profile = Math.Max((200 - shape.PathScaleX) * 0.01 * scale.X, (200 - shape.PathScaleY) * 0.01 * across);
            return Sag(Math.Max(scale.X, across), step * (1 + TwistTurns(shape) / Revolutions(shape))) + (round ? Sag(profile, step) : 0) > cell / 2;
        }

        private static double Revolutions(PrimShape s) => 1 + s.PathRevolutions * 0.015;
        /// <summary>The whole turns a circular path's twist makes from its begin to its end, 0 to 2 (the viewer's twist difference).</summary>
        private static double TwistTurns(PrimShape s) => Math.Abs(s.PathTwist - s.PathTwistBegin) * 0.01;

        /// <param name="finest">The viewer's finest mesh of the shape (<see cref="FinestSteps"/>), not the coarse one of ADR 0026.</param>
        internal GeometryMesh GetMesh(PrimShape shape, bool finest, CancellationToken cancellationToken) {
            cancellationToken.ThrowIfCancellationRequested();
            if (shape == null || !Supported(shape)) return null;
            // Serialize bounded synchronous generation as well as cache access. A process
            // therefore cannot fan out an unbounded number of duplicate shape generators.
            lock (CacheLock) {
                cancellationToken.ThrowIfCancellationRequested();
                var key = (shape, finest);
                if (Cache.TryGetValue(key, out var hit)) {
                    Lru.Remove(hit); Lru.AddFirst(hit);
                    return hit.Value.Mesh;
                }
                GeometryMesh mesh = Generate(shape, finest, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (mesh == null) return null;
                // The largest finest meshes are made again each time, so the cache holds no more than it could without them.
                if (mesh.Triangles.Length > MaximumTriangles) return mesh;
                var node = Lru.AddFirst((key, mesh));
                Cache.Add(key, node);
                if (Cache.Count > MaximumCachedShapes) {
                    Cache.Remove(Lru.Last.Value.Key); Lru.RemoveLast();
                }
                return mesh;
            }
        }

        private static bool Supported(PrimShape s) {
            int profile = s.ProfileCurve & 15, hole = s.ProfileCurve & 240;
            if (s.PCode != 9 || s.PathCurve is not (16 or 32)) return false;
            if (profile is not (0 or 1 or 2 or 5) || hole is not (0 or 16 or 32 or 48)) return false;
            if (profile == 5 && s.PathCurve != 32) return false;
            // Reject values outside viewer construction domains before library clamping,
            // and keep a positive cut span so no synchronous path loop can stall.
            if (s.PathBegin + s.PathEnd > 49000 || s.ProfileBegin + s.ProfileEnd > 49000 || s.ProfileHollow > 47500) return false;
            if (s.PathScaleX > 200 || s.PathScaleY > 200 || s.PathRevolutions > 200) return false;
            if (Math.Abs((int)s.PathTaperX) > 100 || Math.Abs((int)s.PathTaperY) > 100 ||
                Math.Abs((int)s.PathTwist) > 100 || Math.Abs((int)s.PathTwistBegin) > 100 ||
                Math.Abs((int)s.PathSkew) > 95 || Math.Abs((int)s.PathRadiusOffset) > 100) return false;
            if (Math.Abs((int)unchecked((sbyte)s.PathShearX)) > 50 || Math.Abs((int)unchecked((sbyte)s.PathShearY)) > 50) return false;
            return true;
        }

        private static GeometryMesh Generate(PrimShape s, bool finest, CancellationToken token) {
            int kind = s.ProfileCurve & 15, circle = finest ? FinestSteps : CircularSteps;
            // The viewer's steps of a circular path round, more where it twists: floor(6 x 4 + 3.5 x (4 - 0.5) x twist), LLPath::generate.
            int round = finest ? (int)Math.Floor(FinestSteps + 12.25 * TwistTurns(s)) : CircularSteps;
            int sides = kind switch { 0 or 5 => circle, 1 => 4, 2 => 3, _ => throw new InvalidOperationException() };
            int hollowSides = (s.ProfileCurve & 240) switch { 0 => sides, 16 => circle, 32 => 4, 48 => 3, _ => throw new InvalidOperationException() };
            bool circular = s.PathCurve == 32, sphere = kind == 5;
            float begin = s.ProfileBegin * 0.00002f, end = 1 - s.ProfileEnd * 0.00002f;
            if (sphere) { begin = 0.5f + 0.5f * begin; end = 0.5f + 0.5f * end; }
            float hollow = s.ProfileHollow * 0.00002f;
            // Viewer genNGon uses radius .707107 for squares and .5 for circles
            // and triangles. Holes are scaled against their own contour radius;
            // triangular outer profiles additionally halve the requested hollow.
            if (hollowSides == 4 && sides != 4) hollow = Math.Min(hollow, 0.7f);
            float outerRadius = sides == 4 ? 0.707107f : 0.5f;
            float innerRadius = hollowSides == 4 ? 0.707107f : 0.5f;
            hollow *= innerRadius / outerRadius * (sides == 3 ? 0.5f : 1);
            var profile = new Profile(sides, begin, end, hollow, hollowSides, true, true, byMiddle: finest);
            if (!string.IsNullOrEmpty(profile.errorMessage) || profile.coords.Count is < 3 or > MaximumProfileVertices ||
                profile.us.Count != profile.coords.Count || profile.faceUVs.Count != profile.coords.Count || profile.faces.Count > 128) return null;
            float rotation = circular ? sides switch { 3 => MathF.PI, 4 => MathF.PI / 4, _ => MathF.PI } : sides == 4 ? 1.25f * MathF.PI : 0;
            if (rotation != 0) { profile.AddRot(new Quat(new Coord(0, 0, 1), rotation)); profile.MakeFaceUVs(); }
            if (!ValidCaps(profile)) return null;
            token.ThrowIfCancellationRequested();
            float twistFactor = circular ? MathF.Tau : MathF.PI;
            var path = new Path {
                pathCutBegin = s.PathBegin * 0.00002f, pathCutEnd = 1 - s.PathEnd * 0.00002f,
                holeSizeX = (200 - s.PathScaleX) * 0.01f, holeSizeY = (200 - s.PathScaleY) * 0.01f,
                topShearX = unchecked((sbyte)s.PathShearX) * 0.01f, topShearY = unchecked((sbyte)s.PathShearY) * 0.01f,
                taperX = circular ? s.PathTaperX * 0.01f : (s.PathScaleX - 100) * 0.01f,
                taperY = circular ? s.PathTaperY * 0.01f : (s.PathScaleY - 100) * 0.01f,
                twistBegin = s.PathTwistBegin * 0.01f * twistFactor, twistEnd = s.PathTwist * 0.01f * twistFactor,
                skew = s.PathSkew * 0.01f, radius = s.PathRadiusOffset * 0.01f,
                revolutions = 1 + s.PathRevolutions * 0.015f, stepsPerRevolution = round
            };
            // Path consumes radians. PrimMesh's facade passes degree integers to it;
            // using Path directly also permits a small explicit, bounded subdivision.
            int steps = Math.Max(1, (int)MathF.Ceiling(Math.Abs(path.twistEnd - path.twistBegin) * 4));
            path.Create(circular ? PathType.Circular : PathType.Linear, steps);
            token.ThrowIfCancellationRequested();
            if (path.pathNodes.Count < 2 || path.pathNodes.Count > (finest ? FinestMaximumNodes : MaximumNodes)) return null;
            // Viewer path openness controls TE numbering. Revolutions and a constant
            // twist alone do not add cap slots; zero-radius spheres also ignore radius offset.
            bool caps = !circular || s.PathBegin != 0 || s.PathEnd != 0 || s.PathTaperX != 0 || s.PathTaperY != 0 ||
                s.PathSkew != 0 || s.PathTwist != s.PathTwistBegin || Math.Abs(0.5f*(1-path.holeSizeY)*path.radius) > 0.001f;
            var vertices = ImmutableArray.CreateBuilder<MeshVertex>();
            var triangles = ImmutableArray.CreateBuilder<MeshTriangle>();
            var corners = new List<(int Surface, int Vertex, int Layer)>(); // of each vertex, for its smooth normal; surface -1 for a flat cap
            var layers = new Vector3[path.pathNodes.Count][];
            for (int layer = 0; layer < layers.Length; layer++) {
                token.ThrowIfCancellationRequested();
                var node = path.pathNodes[layer];
                layers[layer] = new Vector3[profile.coords.Count];
                for (int i = 0; i < profile.coords.Count; i++) {
                    var p = profile.coords[i]; p.X *= node.xScale; p.Y *= node.yScale; p *= node.rotation;
                    layers[layer][i] = new Vector3(p.X + node.position.X, p.Y + node.position.Y, p.Z + node.position.Z);
                }
            }
            bool hasHollow = hollow > 0;
            // A full solid half-circle becomes a closed sphere profile in the
            // viewer. Its remapped .5..1 profile range does not add cut faces.
            bool cut = s.ProfileBegin != 0 || s.ProfileEnd != 0 || sphere && hasHollow;
            int outerFaces = sides < 5 ? (int)MathF.Ceiling(end*sides-0.00001f) - (int)MathF.Floor(begin*sides+0.00001f) : 1;
            int outerFirst = caps ? 1 : 0;
            int hollowFace = outerFirst + outerFaces;
            int bottomFace = hollowFace + (hasHollow ? 1 : 0);
            int cutFirst = bottomFace + (caps ? 1 : 0);
            if (caps) {
                foreach (var face in profile.faces) {
                    token.ThrowIfCancellationRequested();
                    if (!AddCap(0, face.v1, face.v3, face.v2, bottomFace, false, true, circular) ||
                        !AddCap(layers.Length-1, face.v1, face.v2, face.v3, 0, !circular)) return null;
                }
            }
            int first = !hasHollow && sides > 4 && !cut ? 1 : 0;
            var walls = new WallNormals(layers, closedPath: !caps, closedProfile: !cut, poles: circular && sphere);
            // What a step round the profile is smoothed with (ADR 0099): all of a round outside (0) or of a round hole (1), and nothing else for a flat side, a flat side of a hole, a
            // cut, or the chord that closes a ball's half circle.
            int SurfaceOf(int i, int next, bool cutEdge) => cutEdge || !hasHollow && sides > 4 && next == first ? 2 + i
                : hasHollow && i >= profile.numOuterVerts ? (hollowSides > 4 ? 1 : 2 + i) : sides > 4 ? 0 : 2 + i;
            for (int layer = 1; layer < layers.Length; layer++) {
                token.ThrowIfCancellationRequested();
                for (int i = first; i < profile.coords.Count; i++) {
                    int next = i == profile.coords.Count-1 ? first : i+1;
                    // Full hollow profiles contain two separate closed boundary loops.
                    // Their seam must never be stitched into a wall across the hole.
                    if (hasHollow && !cut && (i == profile.numOuterVerts-1 || next == first)) continue;
                    bool cutEdge = cut && (hasHollow ? i == profile.coords.Count-1 || i == profile.numOuterVerts-1 : i == 0 || next == 0);
                    int outerIndex = i - (!hasHollow && (cut || sides>4) ? 1 : 0);
                    int face = cutEdge ? cutFirst + (hasHollow ? (next == first ? 0 : 1) : (i == 0 ? 0 : 1)) :
                        hasHollow && i >= profile.numOuterVerts ? hollowFace :
                        outerFirst + (sides < 5 ? outerIndex : 0);
                    float u1 = profile.us[i], u2 = profile.us[next];
                    if (cutEdge) { u1=0; u2=1; }
                    else if (sides < 5 && i < profile.numOuterVerts) {
                        u1 *= sides; u2 *= sides; float whole = MathF.Floor(u1); u1-=whole; u2-=whole;
                    }
                    if (sphere && !cutEdge) { u1 = u1*2-1; u2 = u2*2-1; if (i >= profile.numOuterVerts) { u1-=hollow;u2-=hollow; } }
                    // Viewer path TexT is bottom-origin; GeometryMesh uses image rows.
                    float v1 = 1-path.pathNodes[layer].percentOfPath, v0 = 1-path.pathNodes[layer-1].percentOfPath;
                    int surface = SurfaceOf(i, next, cutEdge);
                    walls.AddStep(surface, i, next, layer);
                    if (!Add(layers[layer][i], layers[layer-1][i], layers[layer][next], new Vector2(u1,v1), new Vector2(u1,v0), new Vector2(u2,v1), face, (surface, i, layer), (surface, i, layer-1), (surface, next, layer)) ||
                        !Add(layers[layer][next], layers[layer-1][i], layers[layer-1][next], new Vector2(u2,v1), new Vector2(u1,v0), new Vector2(u2,v0), face, (surface, next, layer), (surface, i, layer-1), (surface, next, layer-1))) return null;
                }
            }
            if (triangles.Count == 0) return null;
            walls.Finish();
            var shading = ImmutableArray.CreateBuilder<Vector3>(vertices.Count);
            for (int i = 0; i < corners.Count; ++i) {
                var (surface, vertex, layer) = corners[i];
                var smooth = surface < 0 ? Vector3.Zero : SmoothNormals.Unit(walls.At(surface, vertex, layer));
                shading.Add(smooth == Vector3.Zero ? vertices[i].Normal : smooth);
            }
            return new GeometryMesh(vertices.ToImmutable(), triangles.ToImmutable()) { Shading = shading.MoveToImmutable() };

            bool AddCap(int layer, int a, int b, int c, int face, bool flip, bool lowerCap = false, bool circularPath = false) {
                if ((uint)a >= profile.coords.Count || (uint)b >= profile.coords.Count || (uint)c >= profile.coords.Count) return false;
                Vector2 Uv(int i) {
                    var uv = profile.faceUVs[i];
                    if (flip) uv.Flip();
                    // Profile UVs plus the cap flip already match image-row V.
                    // Viewer createCap uses native top T=profileY+.5. Its lower
                    // cap is native (x+.5, .5-y), image rows (.5+x, .5+y), so only
                    // the vendored profile U (.5-x) needs mirroring there. Circular
                    // paths build their profile rotated by pi (viewer genNGon base
                    // twist), so their profile coordinates are negated and the lower
                    // cap needs the V mirror instead.
                    if (lowerCap) return circularPath ? new Vector2(uv.U, 1 - uv.V) : new Vector2(1 - uv.U, uv.V);
                    return new Vector2(uv.U, uv.V);
                }
                return Add(layers[layer][a], layers[layer][b], layers[layer][c], Uv(a), Uv(b), Uv(c), face, (-1, 0, 0), (-1, 0, 0), (-1, 0, 0));
            }
            bool Add(Vector3 a, Vector3 b, Vector3 c, Vector2 ua, Vector2 ub, Vector2 uc, int face,
                    (int, int, int) cornerA, (int, int, int) cornerB, (int, int, int) cornerC) {
                if (!Finite(a) || !Finite(b) || !Finite(c) || !Finite(ua) || !Finite(ub) || !Finite(uc) || face is < 0 or > 31) return false;
                Vector3 normal = Vector3.Cross(b-a,c-a);
                float length = normal.Length();
                if (!float.IsFinite(length)) return false;
                float edgeScale = Math.Max(Vector3.Dot(b-a,b-a),Math.Max(Vector3.Dot(c-a,c-a),Vector3.Dot(c-b,c-b)));
                // Trig/quaternion roundoff leaves tiny slivers at coincident poles
                // and seams. Omit triangles whose aspect ratio is below float
                // coordinate precision instead of assigning them visible TE faces.
                if (length <= Math.Max(0.00000001f,0.000001f*edgeScale)) return true;
                if (triangles.Count >= (finest ? FinestMaximumTriangles : MaximumTriangles)) return false; // three vertices each: MaximumVertices with it
                normal /= length;
                int offset = vertices.Count;
                vertices.Add(new MeshVertex(a,normal,ua)); vertices.Add(new MeshVertex(b,normal,ub)); vertices.Add(new MeshVertex(c,normal,uc));
                corners.Add(cornerA); corners.Add(cornerB); corners.Add(cornerC);
                triangles.Add(new MeshTriangle(offset,offset+1,offset+2,face));
                return true;
            }
        }
        /// <summary>
        /// The smooth normals of a prim's walls (ADR 0099), by the viewer's rule (Firestorm f73fec741f, <c>llvolume.cpp</c>: <c>createVolumeFaces</c> and <c>LLVolumeFace::createSide</c>).
        /// It has no smoothing angle: every face of a prim is a grid of its own, profile by path, and a vertex takes the sum of the area vectors of the steps round it in that
        /// grid. So a face is smooth in both directions, along a twisted or curved path too, and an edge between two faces is hard. The flat sides of a hole, one face, do not share their
        /// vertices either. The grid closes on itself along a closed path and round an uncut profile; and where a half circle's end stays in one place along the path (a ball's poles),
        /// the normal there is the axis. All of it is in the unscaled prim, before the prim's own scale turns the normals.
        /// <para>Not followed: the viewer counts one corner of each step more than the others, which leans its normals up to 5 degrees one way, and smooths one corner of a flat hole.</para>
        /// </summary>
        private sealed class WallNormals(Vector3[][] layers, bool closedPath, bool closedProfile, bool poles) {
            private readonly Dictionary<(int Surface, int Vertex), Vector3[]> _sums = new();
            private readonly Dictionary<int, (int First, int Last)> _ends = new();

            /// <summary>One step along the profile and the path. The steps of a surface come in the order of its profile.</summary>
            internal void AddStep(int surface, int from, int to, int layer) {
                Vector3 a = layers[layer][from], b = layers[layer-1][from], c = layers[layer][to], d = layers[layer-1][to];
                var area = Vector3.Cross(b-a, c-a) + Vector3.Cross(b-c, d-c);
                Vector3[] left = Sums(surface, from), right = Sums(surface, to);
                left[layer] += area; left[layer-1] += area; right[layer] += area; right[layer-1] += area;
                _ends[surface] = _ends.TryGetValue(surface, out var ends) ? (ends.First, layer == 1 ? to : ends.Last) : (from, to);
            }

            private Vector3[] Sums(int surface, int vertex) {
                if (!_sums.TryGetValue((surface, vertex), out var sums)) _sums.Add((surface, vertex), sums = new Vector3[layers.Length]);
                return sums;
            }

            internal void Finish() {
                if (closedPath) foreach (var sums in _sums.Values) sums[0] = sums[^1] = sums[0] + sums[^1];
                foreach (var (surface, (first, last)) in _ends) {
                    Vector3[] low = _sums[(surface, first)], high = _sums[(surface, last)];
                    bool lowStays = Stays(first);
                    // Round surfaces only: a flat side's two ends are not one place.
                    if (closedProfile && surface < 2 && !lowStays) for (int i = 0; i < layers.Length; ++i) low[i] = high[i] = low[i] + high[i];
                    if (!poles) continue;
                    if (lowStays) Array.Fill(low, Vector3.UnitX);
                    if (Stays(last)) Array.Fill(high, -Vector3.UnitX);
                }
            }

            private bool Stays(int vertex) => Array.TrueForAll(layers, layer => (layer[vertex] - layers[0][vertex]).LengthSquared() < 0.000001f);

            internal Vector3 At(int surface, int vertex, int layer) => _sums[(surface, vertex)][layer];
        }

        private static bool Finite(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z) && Math.Abs(p.X)<=4 && Math.Abs(p.Y)<=4 && Math.Abs(p.Z)<=4;
        private static bool Finite(Vector2 p) => float.IsFinite(p.X) && float.IsFinite(p.Y);

        private static bool ValidCaps(Profile profile) {
            // The profile polygon follows the outside CCW and the hollow CW,
            // with radial joins at the endpoints. Its shoelace area independently
            // bounds the cap triangulation. Signed area alone hides overlaps.
            double expected=0, signed=0, absolute=0;
            for (int i=0;i<profile.coords.Count;i++) {
                var a=profile.coords[i];var b=profile.coords[(i+1)%profile.coords.Count];
                expected+=(double)a.X*b.Y-(double)a.Y*b.X;
            }
            if (!double.IsFinite(expected) || expected<=0) return false;
            foreach (var f in profile.faces) {
                if ((uint)f.v1>=profile.coords.Count || (uint)f.v2>=profile.coords.Count || (uint)f.v3>=profile.coords.Count) return false;
                var a=profile.coords[f.v1];var b=profile.coords[f.v2];var c=profile.coords[f.v3];
                double area=((double)b.X-a.X)*((double)c.Y-a.Y)-((double)b.Y-a.Y)*((double)c.X-a.X);
                if (!double.IsFinite(area) || area<0) return false;
                signed+=area;absolute+=Math.Abs(area);
            }
            double tolerance=expected*0.000001+0.0000000001;
            return Math.Abs(signed-expected)<=tolerance && Math.Abs(absolute-expected)<=tolerance;
        }
    }
}
