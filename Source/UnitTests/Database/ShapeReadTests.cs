using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Database {
    public partial class DatabaseTests {
        [Test]
        public async Task ShapeReadsPreservePackedValuesAndOpaqueBlobs() {
            Guid id = Guid.NewGuid();
            byte[] texture = File.ReadAllBytes(Fixture("texture-entry-v1.bin"));
            byte[] extra = { 1, 0x30, 0, 17, 0, 0, 0, 0xff, 0x80, 3, 2, 1 };
            byte[] materials = { 0x0a, 0x05, 0xff, 0x00, 0x80 };
            await AddPrim(id, id, 1, 4, texture: texture);
            await Execute(_local, @"UPDATE primshapes SET PathCurve=32, PathBegin=123,PathEnd=234,
                PathScaleX=150,PathScaleY=175,PathShearX=255,PathShearY=128,PathSkew=-17,
                PathRadiusOffset=-45,PathRevolutions=201,PathTaperX=-100,PathTaperY=100,
                PathTwist=-120,PathTwistBegin=127,ProfileCurve=33,ProfileBegin=345,
                ProfileEnd=456,ProfileHollow=25000,ExtraParams=@extra,Materials=@materials WHERE UUID=@id",
                ("id", id.ToString()), ("extra", extra), ("materials", materials));
            var prim = (await new RDBMap(_config).GetRegionByUUID(_localId).GetPrimsAsync()).Single();
            Assert.That(prim.Shape, Is.EqualTo(new PrimShape {
                PCode=9,PathCurve=32,PathBegin=123,PathEnd=234,PathScaleX=150,PathScaleY=175,
                PathShearX=255,PathShearY=128,PathSkew=-17,PathRadiusOffset=-45,PathRevolutions=201,
                PathTaperX=-100,PathTaperY=100,PathTwist=-120,PathTwistBegin=127,
                ProfileCurve=33,ProfileBegin=345,ProfileEnd=456,ProfileHollow=25000
            }));
            Assert.That(prim.Texture, Is.EqualTo(texture));
            Assert.That(prim.ExtraParams, Is.EqualTo(extra));
            Assert.That(prim.Materials, Is.EqualTo(materials));
            Assert.That(prim.ComputeWorldPosition().Value.Z, Is.EqualTo(30));
        }

        [TestCase("PathBegin", "NULL")]
        [TestCase("PathBegin", "-1")]
        [TestCase("ProfileEnd", "65536")]
        [TestCase("PathShearX", "-1")]
        [TestCase("PathScaleX", "256")]
        [TestCase("PathTwist", "128")]
        [TestCase("PathTaperY", "-129")]
        public async Task InvalidPackedShapeOmitsGeometryWithoutInventingBox(string column, string value) {
            Guid id = Guid.NewGuid();
            await AddPrim(id, id, 1, 4);
            await Execute(_local, "UPDATE primshapes SET " + column + "=" + value + " WHERE UUID=@id", ("id", id.ToString()));
            var prim = (await new RDBMap(_config).GetRegionByUUID(_localId).GetPrimsAsync()).Single();
            Assert.That(prim.Shape, Is.Null);
            Assert.That(prim.Texture, Is.EqualTo(File.ReadAllBytes(Fixture("texture-entry-v1.bin"))));
        }

        [Test]
        public async Task CanonicalShapeAndMissingBlobsReadWithoutChangingDatabaseFailureSemantics() {
            Guid id = Guid.NewGuid();
            await AddPrim(id, id, 1, 4);
            var region = new RDBMap(_config).GetRegionByUUID(_localId);
            var prim = (await region.GetPrimsAsync()).Single();
            Assert.That(prim.Shape, Is.EqualTo(PrimShape.Box));
            Assert.That(prim.ExtraParams, Is.Null);
            Assert.That(prim.Materials, Is.Null);
            await Execute(_local, "ALTER TABLE primshapes RENAME COLUMN PathBegin TO unavailable_path_begin");
            try { await Assert.ThrowsAsync<DatabaseException>(async () => await region.GetPrimsAsync()); }
            finally { await Execute(_local, "ALTER TABLE primshapes RENAME COLUMN unavailable_path_begin TO PathBegin"); }
        }
    }
}
