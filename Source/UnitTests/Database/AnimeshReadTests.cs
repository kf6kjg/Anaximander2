using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DataReader;
using NUnit.Framework;
using UnitTests.Geometry;

namespace UnitTests.Database {
    public partial class DatabaseTests {
        private Task SetShape(Guid id, byte[] extraParams, double? scale = null) =>
            Execute(_local, "UPDATE primshapes SET ExtraParams=@extra" + (scale == null ? "" : ",ScaleX=@scale,ScaleY=@scale,ScaleZ=@scale") + " WHERE UUID=@id",
                ("extra", extraParams), ("scale", scale ?? 0), ("id", id.ToString()));
        private Task AddItem(Guid prim, string asset, int assetType = 20) => Execute(_local,
            "INSERT INTO primitems(itemID,primID,assetID,assetType,invType,name) VALUES(@item,@prim,@asset,@type,19,'synthetic')",
            ("item", Guid.NewGuid().ToString()), ("prim", prim.ToString()), ("asset", asset), ("type", assetType));

        [Test]
        public async Task AnAnimatedLinksetIsReadWithItsRootsMarkItsSmallMeshesAndItsAnimations() {
            // ADR 0092: the mark is the root's; small mesh prims of such a linkset come too; its inventories are asked for distinct animation assets.
            Guid root = Guid.NewGuid(), child = Guid.NewGuid(), small = Guid.NewGuid(), pebble = Guid.NewGuid(), mesh = Guid.NewGuid();
            Guid several = Guid.NewGuid(), none = Guid.NewGuid(), plain = Guid.NewGuid(), plainSmall = Guid.NewGuid();
            await Execute(_local, "DROP TABLE IF EXISTS primitems");
            await AddPrim(root, root, 1, 0.5); await AddPrim(child, root, 2, 4, child: true); await AddPrim(small, root, 3, 0.5, child: true); await AddPrim(pebble, root, 4, 0.5, child: true);
            await SetShape(root, AnimeshFixtures.ExtraParams(mesh, 0, 1)); await SetShape(small, AnimeshFixtures.ExtraParams(mesh));
            foreach (var id in new[] { several, none }) { await AddPrim(id, id, 1, 2); await SetShape(id, AnimeshFixtures.ExtraParams(mesh, 0, 1)); }
            await AddPrim(plain, plain, 1, 2); await SetShape(plain, AnimeshFixtures.ExtraParams(mesh));
            await AddPrim(plainSmall, plain, 2, 0.5, child: true); await SetShape(plainSmall, AnimeshFixtures.ExtraParams(mesh));
            var region = new RDBMap(_config).GetRegionByUUID(_localId);

            // Without the table: every linkset unreadable, and the read of the region is none the worse.
            var prims = (await region.GetPrimsAsync()).ToDictionary(p => p.Id);
            Assert.That(prims.Keys, Is.EquivalentTo(new[] { root, child, small, several, none, plain }));
            Assert.That((prims[root].Animation.Status, prims[root].Animation.Failure.Contains("1146")), Is.EqualTo((LinksetAnimationStatus.Unreadable, true)));

            await Execute(_local, File.ReadAllText(Fixture("primitems.sql")));
            try {
                string one = Guid.NewGuid().ToString(), two = Guid.NewGuid().ToString();
                await AddItem(child, one); await AddItem(child, one); await AddItem(pebble, one); // the same asset in two prims, one of which is not drawn
                await AddItem(child, two, assetType: 10); await AddItem(child, Guid.Empty.ToString()); await AddItem(child, "");
                await AddItem(several, one); await AddItem(several, two); await AddItem(plain, two);
                prims = (await region.GetPrimsAsync()).ToDictionary(p => p.Id);
                Assert.That(new[] { root, child, small }.Select(id => prims[id].Animation), Has.All.EqualTo(new LinksetAnimation(LinksetAnimationStatus.One, Guid.Parse(one))));
                Assert.That(prims[several].Animation.Status, Is.EqualTo(LinksetAnimationStatus.Several));
                Assert.That(prims[none].Animation, Is.EqualTo(LinksetAnimation.None));
                Assert.That((prims[plain].Animation, prims[plain].RootExtraParams, prims[plain].InAnimatedLinkset), Is.EqualTo(((LinksetAnimation)null, (byte[])null, false)), "an ordinary linkset is not asked about");
                Assert.That(new[] { root, child, small }.Select(id => prims[id].InAnimatedLinkset), Has.All.True);
                Assert.That(prims.Values.Where(p => p.OnlyWhenPosed).Select(p => p.Id), Is.EquivalentTo(new[] { root, small }));
                Assert.That(new[] { root, child, small }.Select(id => prims[id].LinksetId), Has.All.EqualTo(root));
                // An id that is none, and a grant that is refused.
                await Execute(_local, "UPDATE primitems SET assetID='not a uuid' WHERE primID=@id", ("id", child.ToString()));
                await Execute(_local, "DELETE FROM primitems WHERE primID=@id", ("id", pebble.ToString()));
                Assert.That((await region.GetPrimsAsync()).Single(p => p.Id == root).Animation, Is.EqualTo(new LinksetAnimation(LinksetAnimationStatus.One)));
                await Execute(_local, "DROP USER IF EXISTS 'mapreader'@'%'; CREATE USER 'mapreader'@'%' IDENTIFIED BY 'anax-fixture-only'; "
                    + "GRANT SELECT ON region_data.prims TO 'mapreader'@'%'; GRANT SELECT ON region_data.primshapes TO 'mapreader'@'%';");
                var refused = await LinksetAnimation.LoadAsync(new MySqlConnector.MySqlConnectionStringBuilder(_local) { UserID = "mapreader" }.ConnectionString, _localId, [root], default, 5);
                Assert.That((refused[root].Status, refused[root].Failure.Contains("1142")), Is.EqualTo((LinksetAnimationStatus.Unreadable, true)));
            }
            finally { await Execute(_local, "DROP TABLE IF EXISTS primitems"); }
        }
    }
}
