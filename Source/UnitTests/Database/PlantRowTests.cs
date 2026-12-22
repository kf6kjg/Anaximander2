using System;
using System.Data;
using System.IO;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Database;

/// <summary>Container-free: the geometry query text and how one of its rows becomes a plant prim (ADR 0039).</summary>
[TestFixture]
public class PlantRowTests {
    private static readonly string[] ShapeColumns = { "PathCurve", "PathBegin", "PathEnd", "PathScaleX", "PathScaleY", "PathShearX", "PathShearY", "PathSkew",
        "PathRadiusOffset", "PathRevolutions", "PathTaperX", "PathTaperY", "PathTwist", "PathTwistBegin", "ProfileCurve", "ProfileBegin", "ProfileEnd", "ProfileHollow" };

    /// <summary>One geometry-query row as a data record, with the columns the query selects.</summary>
    private static IDataRecord Row(object pcode, object state, object texture, int link = 1, object pathBegin = null) {
        var table = new DataTable();
        foreach (string name in new[] { "UUID", "SceneGroupID", "Name" }) table.Columns.Add(name, typeof(string));
        foreach (string name in new[] { "ObjectFlags", "State", "LinkNumber", "PCode" }) table.Columns.Add(name, typeof(object));
        foreach (string name in new[] { "PositionX", "PositionY", "PositionZ", "GroupPositionX", "GroupPositionY", "GroupPositionZ", "RotationX", "RotationY", "RotationZ", "RotationW",
            "ScaleX", "ScaleY", "ScaleZ", "RootX", "RootY", "RootZ", "RootW" }) table.Columns.Add(name, typeof(double));
        table.Columns.Add("Texture", typeof(object)); table.Columns.Add("ExtraParams", typeof(object)); table.Columns.Add("Materials", typeof(object));
        table.Columns.Add("RootExtraParams", typeof(object));
        foreach (string name in ShapeColumns) table.Columns.Add(name, typeof(object));
        var row = table.NewRow();
        string id = Guid.NewGuid().ToString();
        row["UUID"] = id; row["SceneGroupID"] = id; row["Name"] = "synthetic";
        row["ObjectFlags"] = 0; row["State"] = state ?? DBNull.Value; row["LinkNumber"] = link; row["PCode"] = pcode ?? DBNull.Value;
        foreach (DataColumn column in table.Columns) if (column.DataType == typeof(double)) row[column] = 0d;
        foreach (string name in new[] { "GroupPositionX", "GroupPositionY", "GroupPositionZ" }) row[name] = 10d;
        foreach (string name in new[] { "RotationW", "RootW" }) row[name] = 1d;
        foreach (string name in new[] { "ScaleX", "ScaleY", "ScaleZ" }) row[name] = 4d;
        row["Texture"] = texture ?? DBNull.Value; row["ExtraParams"] = DBNull.Value; row["Materials"] = DBNull.Value;
        row["RootExtraParams"] = DBNull.Value;
        foreach (string name in ShapeColumns) row[name] = 0;
        row["PathBegin"] = pathBegin ?? 0;
        table.Rows.Add(row);
        var reader = table.CreateDataReader();
        Assert.That(reader.Read());
        return reader;
    }

    [Test]
    public void TheGeometryQueryExemptsOnlyPlantsFromTheScaleAndTextureTestsAndKeepsEveryOtherFilter() {
        string query = Prim.Query;
        Assert.That(query, Does.Not.Contain("NOT IN (255,111,95)"));
        Assert.That(query, Does.Contain("ps.PCode IN (255,95) OR (LENGTH(ps.Texture) > 0 AND GREATEST(ps.ScaleX,ps.ScaleY,ps.ScaleZ) > 1.0)"));
        // A smaller prim comes only as a mesh of a linkset whose root may be marked animated (ADR 0092), and is drawn only if it is posed.
        Assert.That(query, Does.Contain("GREATEST(ps.ScaleX,ps.ScaleY,ps.ScaleZ) <= 1.0 AND ps.PCode = 9"));
        // PCode 111 (NewTree) is no object in any viewer (ADR 0081): never selected, not even as an ordinary textured prim.
        Assert.That(query, Does.Contain("ps.PCode IS NOT NULL AND ps.PCode <> 111"));
        Assert.That(query, Does.Contain("pr.GroupPositionZ < 766"));
        Assert.That(query, Does.Contain("(pr.ObjectFlags & " + Prim.MovingPrimFlags + ") = 0"));
        Assert.That(query, Does.Contain("(COALESCE(root.ObjectFlags,0) & " + Prim.MovingPrimFlags + ") = 0"));
        Assert.That(query, Does.Contain("pr.RegionUUID=@region_id"));
        Assert.That(query, Does.Contain("ORDER BY pr.GroupPositionZ,pr.PositionZ,pr.UUID"));
        Assert.That(query, Does.Contain("ps.State"));
        Assert.That(Prim.LightQuery, Does.Contain("ps.PCode = 9"), "the light query is for PCode 9 only");
        Assert.That((Prim.TreePCode, Prim.NewTreePCode, Prim.GrassPCode), Is.EqualTo((255, 111, 95)));
    }

    [TestCase(255, 5, true, false)]
    [TestCase(111, 0, false, false)]
    [TestCase(95, 2, false, true)]
    [TestCase(9, 0, false, false)]
    public void ARowCarriesItsPCodeAndSpeciesState(int pcode, int state, bool tree, bool grass) {
        var prim = Prim.FromRecord(Row(pcode, state, new byte[] { 1, 2, 3 }), Guid.NewGuid());
        Assert.That(prim, Has.Property("PCode").EqualTo(pcode).And.Property("State").EqualTo(state));
        Assert.That((prim.IsTree, prim.IsGrass, prim.IsPlant), Is.EqualTo((tree, grass, tree || grass)));
        Assert.That((prim.OnlyWhenPosed, prim.InAnimatedLinkset, prim.LinksetId), Is.EqualTo((false, false, prim.Id)));
        Assert.That(prim.IsNeverDrawn, Is.EqualTo(pcode == 111), "only PCode 111 is no object in any viewer (ADR 0081)");
    }

    [Test]
    public void APlantsTextureEntryMayBeEmptyOrNullButAnOrdinaryPrimsMayNot() {
        Assert.That(Prim.FromRecord(Row(255, 3, DBNull.Value), Guid.NewGuid()).Texture, Is.Empty);
        Assert.That(Prim.FromRecord(Row(95, 3, null), Guid.NewGuid()).Texture, Is.Empty);
        Assert.Throws<InvalidDataException>(() => Prim.FromRecord(Row(9, 0, Array.Empty<byte>()), Guid.NewGuid()));
        Assert.Throws<InvalidDataException>(() => Prim.FromRecord(Row(9, 0, null), Guid.NewGuid()));
        Assert.That(Prim.FromRecord(Row(255, 3, new byte[] { 9 }), Guid.NewGuid()).Texture, Is.EqualTo(new byte[] { 9 }), "a texture that is there is kept");
    }

    [Test]
    public void ATreeWhoseShapeDoesNotParseIsStillATreeAndNeverGetsAnInventedShape() {
        var prim = Prim.FromRecord(Row(255, 12, DBNull.Value, pathBegin: DBNull.Value), Guid.NewGuid());
        Assert.That(prim.Shape, Is.Null);
        Assert.That((prim.IsTree, prim.State), Is.EqualTo((true, (int?)12)));
        var noState = Prim.FromRecord(Row(255, null, DBNull.Value), Guid.NewGuid());
        Assert.That(noState.State, Is.Null);
        Assert.That(Prim.FromRecord(Row(null, 0, new byte[] { 1 }), Guid.NewGuid()).IsPlant, Is.False, "a NULL PCode is no plant");
    }
}
