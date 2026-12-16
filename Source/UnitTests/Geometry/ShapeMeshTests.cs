using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Anaximander.Geometry;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Geometry {
    [TestFixture, NonParallelizable] // asserts on the process-wide shape cache and on GC.GetTotalMemory
    public class ShapeMeshTests {
        private readonly ParametricMesher _mesher = new();
        public static PrimShape Cylinder => PrimShape.Box with { ProfileCurve = 0 };
        public static PrimShape HollowBox => PrimShape.Box with { ProfileHollow = 30000 };
        public static PrimShape Torus => PrimShape.Box with { PathCurve = 32, ProfileCurve = 0, PathScaleY = 175 };
        public static PrimShape CutSphere => PrimShape.Box with { PathCurve = 32, ProfileCurve = 5, PathBegin = 10000, PathEnd = 10000, ProfileBegin = 5000 };

        [Test]
        public void ShapeFixturesHaveFiniteBoundedGeometryAndOutwardBoxFaces() {
            foreach (var shape in new[] { PrimShape.Box, Cylinder, HollowBox, Torus, CutSphere }) {
                var mesh = _mesher.GetMesh(shape, default);
                Assert.That(mesh, Is.Not.Null, shape.ToString());
                Assert.That(mesh.Vertices.Length, Is.InRange(3, ParametricMesher.MaximumVertices));
                Assert.That(mesh.Triangles.Length, Is.InRange(1, ParametricMesher.MaximumTriangles));
                foreach (var v in mesh.Vertices) {
                    Assert.That(float.IsFinite(v.Position.X) && float.IsFinite(v.Position.Y) && float.IsFinite(v.Position.Z), Is.True);
                    Assert.That(float.IsFinite(v.UV.X) && float.IsFinite(v.UV.Y), Is.True);
                    Assert.That(v.Normal.Length(), Is.EqualTo(1).Within(0.001));
                }
            }
            var box = _mesher.GetMesh(PrimShape.Box, default);
            Assert.That(box.Triangles.Select(t => t.Face).Distinct().Order(), Is.EqualTo(new[] { 0, 1, 2, 3, 4, 5 }));
            foreach (var t in box.Triangles) {
                var a = box.Vertices[t.A].Position; var b = box.Vertices[t.B].Position; var c = box.Vertices[t.C].Position;
                Assert.That(Vector3.Dot(Vector3.Cross(b-a, c-a), (a+b+c)/3), Is.GreaterThan(0));
            }
        }

        [Test]
        public void CylinderCapsKeepViewerFaceOrdinalsAndUvOrientationIncludingInvertedView() {
            foreach (var shape in new[] { PrimShape.Box, Cylinder }) {
                var mesh = _mesher.GetMesh(shape, default);
                int bottomFace = shape.ProfileCurve == 0 ? 2 : 5;
                var top = mesh.Triangles.Where(t => t.Face == 0).ToArray();
                var bottom = mesh.Triangles.Where(t => t.Face == bottomFace).ToArray();
                Assert.That(top.Length, Is.GreaterThan(0));
                Assert.That(bottom.Length, Is.EqualTo(top.Length), "The pinned faceted API omits the first cap; the adapter must retain it.");
                foreach (var t in top.Concat(bottom)) {
                    bool isTop = t.Face == 0;
                    foreach (int index in new[] { t.A, t.B, t.C }) {
                        var v = mesh.Vertices[index];
                        Assert.That(v.Position.Z, Is.EqualTo(isTop ? 0.5f : -0.5f).Within(0.00001));
                        Assert.That(v.Normal.Z, Is.EqualTo(isTop ? 1 : -1).Within(0.00001));
                        Assert.That(v.UV.X, Is.EqualTo(0.5f + v.Position.X).Within(0.00001));
                        Assert.That(v.UV.Y, Is.EqualTo(isTop ? 0.5f - v.Position.Y : 0.5f + v.Position.Y).Within(0.00001));
                    }
                }
                Assert.That(Covers(mesh, new Vector3(0.03f,0.04f,0), false), Is.True, "Rotating 180 degrees exposes the bottom cap.");
            }
        }

        [Test]
        public void HollowAndCircularFixturesPreserveOpeningsAndCuts() {
            var hollow = _mesher.GetMesh(HollowBox, default);
            Assert.That(Covers(hollow, Vector3.Zero), Is.False);
            Assert.That(Covers(hollow, new Vector3(0.42f, 0.04f, 0)), Is.True);
            var cylinder = _mesher.GetMesh(Cylinder, default);
            Assert.That(Covers(cylinder, new Vector3(0.46f, 0.46f, 0)), Is.False);
            // The torus path axis is X: project along X to see the hole.
            var torus = _mesher.GetMesh(Torus, default);
            var turned = new GeometryMesh(torus.Vertices.Select(v => v with {
                Position = new Vector3(-v.Position.Z, v.Position.Y, v.Position.X)
            }).ToImmutableArray(), torus.Triangles);
            Assert.That(Covers(turned, Vector3.Zero), Is.False);
            Assert.That(Covers(turned, new Vector3(0, 0.35f, 0)), Is.True);
            var cut = _mesher.GetMesh(Cylinder with { ProfileBegin = 12500, ProfileEnd = 12500 }, default);
            Assert.That(Covers(cut, new Vector3(0.3f, 0, 0)), Is.False);
            Assert.That(Covers(cut, new Vector3(-0.3f, 0, 0)), Is.True);
        }

        [Test]
        public void UnsupportedAndOutOfDomainInputsAreOmittedWithoutBoxFallback() {
            foreach (var shape in new[] {
                PrimShape.Box with { PCode=255 }, PrimShape.Box with { PathCurve=0 },
                PrimShape.Box with { PathCurve=48 }, PrimShape.Box with { ProfileCurve=3 },
                PrimShape.Box with { ProfileCurve=4 }, PrimShape.Box with { ProfileCurve=0x41 },
                PrimShape.Box with { ProfileBegin=40000, ProfileEnd=20000 },
                PrimShape.Box with { PathBegin=50000 }, PrimShape.Box with { ProfileHollow=50000 },
                PrimShape.Box with { PathScaleX=201 }, PrimShape.Box with { PathRevolutions=255 },
                PrimShape.Box with { PathTaperX=127 }, PrimShape.Box with { PathShearY=127 }
            }) Assert.That(_mesher.GetMesh(shape, default), Is.Null, shape.ToString());
            Assert.That(_mesher.GetMesh(null, default), Is.Null);
        }

        [Test]
        public void ShapeCacheIsBoundedAndCancellationAppliesToMissesAndHits() {
            var first = _mesher.GetMesh(PrimShape.Box, default);
            Assert.That(new ParametricMesher().GetMesh(PrimShape.Box, default), Is.SameAs(first));
            Assert.Throws<OperationCanceledException>(() => _mesher.GetMesh(PrimShape.Box, new CancellationToken(true)));
            Assert.Throws<OperationCanceledException>(() => _mesher.GetMesh(Cylinder with { PathShearX=3 }, new CancellationToken(true)));
            for (int i=0;i<ParametricMesher.MaximumCachedShapes+10;i++) {
                var mesh = _mesher.GetMesh(Cylinder with { PathBegin=(ushort)i }, default);
                Assert.That(mesh, Is.Not.Null);
            }
            Assert.That(_mesher.GetMesh(PrimShape.Box, default), Is.Not.SameAs(first));
        }

        [Test]
        public void PackedCutsSignedShearTaperAndTwistUseProtocolUnits() {
            var mesh = _mesher.GetMesh(PrimShape.Box with {
                PathBegin=10000, PathEnd=5000, PathShearX=255, PathScaleX=150, PathTwist=100
            }, default);
            Assert.That(mesh, Is.Not.Null);
            Assert.That(mesh.Vertices.Min(v=>v.Position.Z), Is.EqualTo(-0.3f).Within(0.00001));
            Assert.That(mesh.Vertices.Max(v=>v.Position.Z), Is.EqualTo(0.4f).Within(0.00001));
            var vertex = mesh.Vertices[mesh.Triangles.First(t=>t.Face==0).A].Position;
            float angle=0.9f*MathF.PI;
            Assert.That(vertex.X, Is.EqualTo(-0.275f*MathF.Cos(angle)+0.5f*MathF.Sin(angle)-0.009f).Within(0.00001));
            Assert.That(vertex.Y, Is.EqualTo(-0.275f*MathF.Sin(angle)-0.5f*MathF.Cos(angle)).Within(0.00001));
        }

        [Test]
        public void HollowAndCutFacesKeepCompactViewerOrdinalsAndBothCapWindings() {
            foreach (var shape in new[] { HollowBox, HollowBox with { ProfileBegin=12500,ProfileEnd=12500 },
                Cylinder with { ProfileHollow=20000,ProfileBegin=12500,ProfileEnd=12500 } }) {
                var mesh=_mesher.GetMesh(shape,default);
                Assert.That(mesh,Is.Not.Null);
                int outer = shape.ProfileCurve==1 ? (shape.ProfileBegin==0 ? 4 : 2) : 1;
                int bottom=outer+2;
                Assert.That(mesh.Triangles.Any(t=>t.Face==bottom), Is.True);
                foreach (var triangle in mesh.Triangles.Where(t=>t.Face==0 || t.Face==bottom)) {
                    var a=mesh.Vertices[triangle.A];
                    Assert.That(a.Normal.Z, Is.EqualTo(triangle.Face==0 ? 1 : -1).Within(0.00001));
                }
                if (shape.ProfileBegin!=0) {
                    Assert.That(mesh.Triangles.Any(t=>t.Face==bottom+1), Is.True);
                    Assert.That(mesh.Triangles.Any(t=>t.Face==bottom+2), Is.True);
                }
            }
        }

        [Test]
        public void SphereAndTorusSideWindingsPointOutward() {
            foreach (var shape in new[] { Torus, PrimShape.Box with { PathCurve=32,ProfileCurve=5 } }) {
                var mesh=_mesher.GetMesh(shape,default);
                Assert.That(mesh, Is.Not.Null);
                Assert.That(mesh.Triangles.Select(t=>t.Face).Distinct(), Is.EqualTo(new[] {0}), "A closed solid sphere/torus has one outer TE face.");
                foreach (var t in mesh.Triangles) {
                    var a=mesh.Vertices[t.A].Position; var b=mesh.Vertices[t.B].Position; var c=mesh.Vertices[t.C].Position;
                    var center=(a+b+c)/3;
                    var outward=center;
                    if(shape==Torus) {
                        float radius=MathF.Sqrt(center.Y*center.Y+center.Z*center.Z);
                        outward=new Vector3(center.X, center.Y-0.375f*center.Y/radius, center.Z-0.375f*center.Z/radius);
                    }
                    Assert.That(Vector3.Dot(Vector3.Cross(b-a,c-a),outward), Is.GreaterThan(0));
                }
            }
        }

        [Test]
        public void SupportedProfileHoleAndPathBoundaryCombinationsStayBounded() {
            foreach (byte profile in new byte[] {0,1,2,5}) foreach(byte hole in new byte[] {0,16,32,48})
            foreach(byte path in new byte[] {16,32}) foreach(ushort cut in new ushort[] {0,12500,24500}) {
                var shape=PrimShape.Box with { ProfileCurve=(byte)(profile|hole),PathCurve=path,
                    ProfileBegin=cut,ProfileEnd=cut,ProfileHollow=40000,PathBegin=10000,PathEnd=10000,
                    PathTwistBegin=-100,PathTwist=100,PathScaleY=175,PathRevolutions=200 };
                GeometryMesh mesh=null;
                Assert.DoesNotThrow(()=>mesh=_mesher.GetMesh(shape,default),shape.ToString());
                if(mesh!=null) {
                    Assert.That(mesh.Triangles.Length,Is.LessThanOrEqualTo(ParametricMesher.MaximumTriangles));
                    Assert.That(mesh.Vertices.Length,Is.LessThanOrEqualTo(ParametricMesher.MaximumVertices));
                }
            }
        }

        [Test]
        public void MixedHollowCapsLeaveViewerOpeningClearUprightAndInverted() {
            foreach(byte profile in new byte[] {0x20,0x11,0x22})
            foreach(ushort hollow in new ushort[] {10000,20000,30000})
            foreach(ushort cut in new ushort[] {0,12500}) {
                var shape=PrimShape.Box with {ProfileCurve=profile,ProfileHollow=hollow,ProfileBegin=cut,ProfileEnd=cut};
                var mesh=_mesher.GetMesh(shape,default);
                Assert.That(mesh,Is.Not.Null,shape.ToString());
                float innerExtent=(profile==0x20 ? 0.707107f : profile==0x11 ? 0.5f : 0.3535535f)*hollow*0.00002f;
                var point=new Vector3(-0.8f*innerExtent,0,0);
                Assert.That(Covers(mesh,point),Is.False,$"Upper cap fills hollow: {shape}");
                Assert.That(Covers(mesh,point,false),Is.False,$"Lower cap fills hollow: {shape}");
                Assert.That(Covers(mesh,new Vector3(0,-0.1f*innerExtent,0)),Is.False,shape.ToString());
                int innerFace=profile is 0x20 or 0x22 ? (profile==0x22 ? 4 : 2) : (cut==0 ? 5 : 3);
                var innerVertices=mesh.Triangles.Where(t=>t.Face==innerFace).SelectMany(t=>new[]{mesh.Vertices[t.A],mesh.Vertices[t.B],mesh.Vertices[t.C]}).ToArray();
                Assert.That(innerVertices.Length,Is.GreaterThan(0));
                if(cut==0) Assert.That(innerVertices.Max(v=>v.Position.X),Is.EqualTo(profile==0x11 ? innerExtent*0.9659258f : innerExtent).Within(0.00001));
                int bottomFace=innerFace+1;
                Assert.That(mesh.Triangles.Any(t=>t.Face==0),Is.True);
                Assert.That(mesh.Triangles.Any(t=>t.Face==bottomFace),Is.True);
                foreach(var t in mesh.Triangles.Where(t=>t.Face==0 || t.Face==bottomFace))
                    Assert.That(mesh.Vertices[t.A].Normal.Z,Is.EqualTo(t.Face==0 ? 1 : -1).Within(0.00001),shape.ToString());
            }
            var compensated=_mesher.GetMesh(PrimShape.Box with {ProfileCurve=0x20,ProfileHollow=20000},default);
            Assert.That(Covers(compensated,new Vector3(0.24f,0,0)),Is.False);
            Assert.That(Covers(compensated,new Vector3(0.24f,0,0),false),Is.False);
            var clamped=_mesher.GetMesh(PrimShape.Box with {ProfileCurve=0x20,ProfileHollow=45000},default);
            var limit=_mesher.GetMesh(PrimShape.Box with {ProfileCurve=0x20,ProfileHollow=35000},default);
            Assert.That(clamped.Vertices,Is.EqualTo(limit.Vertices),"Viewer clamps square holes in circular/triangular profiles to 0.7 before radius compensation.");
        }

        [Test]
        public void CircularSideUvUsesFractionalTurnsAtQuarterAndHalfTurn() {
            foreach(var shape in new[] {Cylinder, Cylinder with {ProfileBegin=12500,ProfileEnd=12500},
                Cylinder with {ProfileHollow=20000}, PrimShape.Box with {PathCurve=32,ProfileCurve=5} }) {
                var mesh=_mesher.GetMesh(shape,default);
                int outer=shape.PathCurve==16 ? 1 : 0;
                var vertices=mesh.Triangles.Where(t=>t.Face==outer).SelectMany(t=>new[]{mesh.Vertices[t.A],mesh.Vertices[t.B],mesh.Vertices[t.C]}).ToArray();
                Assert.That(vertices.Min(v=>v.UV.X),Is.GreaterThanOrEqualTo(-0.00001f));
                Assert.That(vertices.Max(v=>v.UV.X),Is.LessThanOrEqualTo(1.00001f));
                if(shape.PathCurve==16) {
                    var quarter=vertices.Where(v=>Math.Abs(v.Position.X)<0.00001f && v.Position.Y>0.49f).ToArray();
                    Assert.That(quarter.Length,Is.GreaterThan(0));
                    foreach(var v in quarter) Assert.That(v.UV.X,Is.EqualTo(0.25f).Within(0.00001));
                    var half=vertices.Where(v=>v.Position.X < -0.49f && Math.Abs(v.Position.Y)<0.00001f).ToArray();
                    Assert.That(half.Length,Is.GreaterThan(0));
                    foreach(var v in half) Assert.That(v.UV.X,Is.EqualTo(0.5f).Within(0.00001));
                    if(shape.ProfileHollow>0) {
                        var inner=mesh.Triangles.Where(t=>t.Face==2).SelectMany(t=>new[]{mesh.Vertices[t.A],mesh.Vertices[t.B],mesh.Vertices[t.C]})
                            .Where(v=>Math.Abs(v.Position.X)<0.00001f && v.Position.Y>0.19f).ToArray();
                        Assert.That(inner.Length,Is.GreaterThan(0));
                        foreach(var v in inner) Assert.That(v.UV.X,Is.EqualTo(0.1f).Within(0.00001));
                    }
                }
                else {
                    var equator=vertices.Where(v=>Math.Abs(v.Position.X)<0.00001f).ToArray();
                    Assert.That(equator.Length,Is.GreaterThan(0));
                    foreach(var v in equator) Assert.That(v.UV.X,Is.EqualTo(0.5f).Within(0.00001));
                }
            }
        }

        [Test]
        public void ThousandsOfDistinctProfileCutsDoNotRetainAnUnboundedAngleCache() {
            for(ushort i=500;i<5500;i++) _mesher.GetMesh(Cylinder with {ProfileBegin=i},default);
            long before=GC.GetTotalMemory(true);
            for(ushort i=5500;i<10500;i++) _mesher.GetMesh(Cylinder with {ProfileBegin=i},default);
            long after=GC.GetTotalMemory(true);
            TestContext.Out.WriteLine($"Retained managed byte delta after second 5,000 distinct profile cuts: {after-before}.");
            Assert.That(after-before,Is.LessThan(1024*1024),"Evicted profile angle metadata must be collectable as well as the mesh.");
        }

        [TestCase(0x20, 20000)]
        [TestCase(0x11, 30000)]
        [TestCase(0x22, 30000)]
        public void MixedHollowCapSignedAndAbsoluteAreasEqualIndependentPolygonDifference(int profile, int hollow) {
            var shape=PrimShape.Box with {ProfileCurve=(byte)profile,ProfileHollow=(ushort)hollow};
            var mesh=_mesher.GetMesh(shape,default);
            Assert.That(mesh,Is.Not.Null);
            double amount=hollow*0.00002;
            double outerArea=profile==0x20 ? 0.75 : profile==0x11 ? 1 : 3*Math.Sqrt(3)/16;
            double innerArea=profile==0x11 ? 0.75*amount*amount : 2*Math.Pow(0.707107*amount*(profile==0x22 ? 0.5 : 1),2);
            double expected=outerArea-innerArea, signed=0, absolute=0;
            foreach(var t in mesh.Triangles.Where(t=>t.Face==0)) {
                var a=mesh.Vertices[t.A].Position;var b=mesh.Vertices[t.B].Position;var c=mesh.Vertices[t.C].Position;
                double area=((double)(b.X-a.X)*(c.Y-a.Y)-(double)(b.Y-a.Y)*(c.X-a.X))/2;
                Assert.That(area,Is.GreaterThan(0),shape.ToString());
                signed+=area;absolute+=Math.Abs(area);
            }
            Assert.That(signed,Is.EqualTo(expected).Within(0.000001));
            Assert.That(absolute,Is.EqualTo(expected).Within(0.000001),"Overlapping triangles can cancel in signed area alone.");
        }

        // The oracle below is derived only from the pinned viewer
        // (f0d759899192a4e33269a879aae299b4f1a7c76b, indra/llmath/llvolume.cpp) and never calls
        // ParametricMesher internals or vendored Profile UVs:
        //  * LLVolumeFace::createCap: a cap vertex copies the viewer PROFILE point (px,py), not
        //    its transformed position. Top cap native UV=(px+.5,py+.5); bottom=(px+.5,.5-py).
        //    GeometryMesh uses image rows (V=1-native), so top=(.5+px,.5-py), bottom=(.5+px,.5+py).
        //  * LLPath::generate line path (:1590-1611): node at z=t-.5, identity rotation at zero
        //    twist, unit scale, so (px,py)=(X,Y).
        //  * LLPath::genNGon (:1324-1478): node t, ang=2*pi*t (one revolution), node position
        //    (0,r cos ang,r sin ang) with r=.5*(1-holeY), rotation twist*qang where twist is
        //    -pi about Z (zero twist) and qang is ang about X. A profile point therefore lands at
        //    node + Rx(ang)*(-px*holeX,-py*holeY,0) (the cap plane is spanned by X and
        //    (0,cos ang,sin ang); its tangent component must be zero).
        // Hole sizes are (200-packed)/100 (protocol unpack). Cap triangles are identified by the
        // viewer face order: top=0, outer sides, hollow, bottom.
        private static (double Px, double Py) ViewerProfilePoint(PrimShape s, Vector3 p, bool top) {
            double t = top ? 1 - s.PathEnd * 0.00002 : s.PathBegin * 0.00002;
            if (s.PathCurve == 16) {
                Assert.That(p.Z, Is.EqualTo(t - 0.5).Within(0.0001), "cap lies on the viewer line-path node");
                return (p.X, p.Y);
            }
            double holeX = (200 - s.PathScaleX) * 0.01, holeY = (200 - s.PathScaleY) * 0.01;
            double radius = 0.5 * (1 - holeY), ang = 2 * Math.PI * t, c = Math.Cos(ang), n = Math.Sin(ang);
            double dx = p.X, dy = p.Y - radius * c, dz = p.Z - radius * n;
            Assert.That(-dy * n + dz * c, Is.EqualTo(0).Within(0.0001), "cap lies in the viewer circular-path node plane");
            return (-dx / holeX, -(dy * c + dz * n) / holeY);
        }

        // Guards the oracle itself: recovered viewer profile points must be viewer profile points
        // (LLProfile::genNGon :564-700 and addHole), which also pins the sign of the inverse above.
        private static void AssertViewerProfilePoint(PrimShape s, double px, double py, string what) {
            int kind = s.ProfileCurve & 15; double hollow = s.ProfileHollow * 0.00002;
            double radius = Math.Sqrt(px * px + py * py);
            if (radius < 1e-4) return; // open-profile centre (0,0)
            if (kind == 2) { // uncut triangle: exactly the three genNGon(3) corners, or the scaled hollow ones
                double f = hollow > 0 && Math.Abs(radius - 0.5) > 0.01 ? hollow * 0.5 : 1;
                Assert.That(new[] { (0.5, 0.0), (-0.25, 0.4330127), (-0.25, -0.4330127) }.Any(q =>
                    Math.Abs(px - q.Item1 * f) < 0.001 && Math.Abs(py - q.Item2 * f) < 0.001), Is.True, what + " triangle corner");
                return;
            }
            if (kind == 1) { // square: corners (+-.5,+-.5), boundary |max|=.5 (cut or hollow shrink it)
                double extent = Math.Max(Math.Abs(px), Math.Abs(py));
                Assert.That(Math.Abs(extent - 0.5) < 0.001 || hollow > 0 && Math.Abs(extent - 0.5 * hollow) < 0.02, Is.True, what + " square boundary");
                return;
            }
            Assert.That(Math.Abs(radius - 0.5) < 0.02 || hollow > 0 && Math.Abs(radius - 0.5 * hollow) < 0.02, Is.True,
                what + $" circle radius {radius}");
            double begin = s.ProfileBegin * 0.00002, end = 1 - s.ProfileEnd * 0.00002;
            if (kind == 5) { begin = 0.5 + 0.5 * begin; end = 0.5 + 0.5 * end; } // genNGon(ang_scale .5, offset .5)
            double turn = Math.Atan2(py, px) / (2 * Math.PI); if (turn < 0) turn += 1;
            bool inside = turn >= begin - 0.02 && turn <= end + 0.02 || turn + 1 <= end + 0.02;
            Assert.That(inside, Is.True, what + $" lies at {turn} turns outside the profile cut [{begin},{end}]");
        }

        public static System.Collections.Generic.IEnumerable<TestCaseData> CapShapes() {
            var cutTorus = Torus with { PathBegin = 5000, PathEnd = 10000, ProfileBegin = 5000, ProfileEnd = 20000 };
            yield return new TestCaseData(cutTorus, 2).SetName("cut torus, cut circle profile");
            yield return new TestCaseData(cutTorus with { ProfileHollow = 30000 }, 3).SetName("cut torus, hollow cut circle profile");
            yield return new TestCaseData(Torus with { PathEnd = 20000, ProfileHollow = 30000 }, 3).SetName("tube: hollow torus cut by path only");
            yield return new TestCaseData(Torus with { PathBegin = 15000 }, 2).SetName("torus cut at the start only");
            yield return new TestCaseData(CutSphere with { ProfileEnd = 20000 }, 2).SetName("partial sphere, cut profile");
            yield return new TestCaseData(CutSphere with { ProfileHollow = 20000, ProfileBegin = 0 }, 3).SetName("partial sphere, hollow");
            yield return new TestCaseData(Torus with { ProfileCurve = 1, PathEnd = 20000 }, 5).SetName("square-profile cut torus");
            yield return new TestCaseData(Torus with { ProfileCurve = 2, PathEnd = 20000 }, 4).SetName("triangle-profile cut torus");
            yield return new TestCaseData(Torus with { ProfileCurve = 1, PathEnd = 20000, PathScaleX = 125 }, 5).SetName("square torus, unequal hole X");
            // Linear path, same oracle (regression for the lower-cap mirror).
            yield return new TestCaseData(Cylinder with { ProfileBegin = 5000, ProfileEnd = 20000, ProfileHollow = 30000, PathBegin = 5000, PathEnd = 8000 }, 3)
                .SetName("cut hollow cylinder");
            yield return new TestCaseData(HollowBox with { PathBegin = 10000, PathEnd = 5000 }, 6).SetName("path-cut hollow box");
        }

        [TestCaseSource(nameof(CapShapes))]
        public void CapUvsEqualViewerProfileCoordinatesForUpperAndLowerCaps(PrimShape shape, int bottomFace) {
            var mesh = _mesher.GetMesh(shape, default);
            Assert.That(mesh, Is.Not.Null);
            int[] counts = new int[2]; bool wide = false, tall = false;
            foreach (var triangle in mesh.Triangles.Where(t => t.Face == 0 || t.Face == bottomFace)) {
                bool top = triangle.Face == 0;
                foreach (int index in new[] { triangle.A, triangle.B, triangle.C }) {
                    var v = mesh.Vertices[index];
                    string what = (top ? "upper" : "lower") + $" cap vertex {v.Position}";
                    var (px, py) = ViewerProfilePoint(shape, v.Position, top);
                    AssertViewerProfilePoint(shape, px, py, what);
                    Assert.That(v.UV.X, Is.EqualTo(0.5 + px).Within(0.0002), what + " U");
                    Assert.That(v.UV.Y, Is.EqualTo(top ? 0.5 - py : 0.5 + py).Within(0.0002), what + " V");
                    wide |= Math.Abs(px) > 0.1; tall |= Math.Abs(py) > 0.1; counts[top ? 0 : 1]++;
                }
            }
            Assert.That(counts[0], Is.GreaterThan(0), "upper cap exists"); Assert.That(counts[1], Is.GreaterThan(0), "lower cap exists");
            Assert.That(wide && tall, Is.True, "U and V mirror errors are each detectable");
        }

        private static bool Covers(GeometryMesh mesh, Vector3 point, bool upwards=true) {
            foreach (var t in mesh.Triangles) {
                var a=mesh.Vertices[t.A].Position; var b=mesh.Vertices[t.B].Position; var c=mesh.Vertices[t.C].Position;
                float d=(b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
                if (upwards ? d<=0.0000001f : d>=-0.0000001f) continue;
                float u=((point.X-a.X)*(c.Y-a.Y)-(point.Y-a.Y)*(c.X-a.X))/d;
                float v=((b.X-a.X)*(point.Y-a.Y)-(b.Y-a.Y)*(point.X-a.X))/d;
                if (u>=-0.00001f && v>=-0.00001f && u+v<=1.00001f) return true;
            }
            return false;
        }
    }
}
