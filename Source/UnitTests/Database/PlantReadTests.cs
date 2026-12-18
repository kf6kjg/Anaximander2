using System;
using System.Linq;
using System.Threading.Tasks;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Database {
    /// <summary>
    /// The geometry query and Linden plants against real MySQL (ADR 0039): trees and grass (PCode 255, 95) are selected whatever their scale
    /// and texture entry, with their State, and every other filter (moving flags on the prim or its root, GroupPositionZ, region, and for everything else
    /// the scale and texture tests and a non-null PCode) is as before. PCode 111 (NewTree), which no viewer draws, is never selected (ADR 0081), however
    /// large and textured. Fixtures are synthetic rows; nothing here was read from a live Halcyon database.
    /// </summary>
    public partial class DatabaseTests {
        private async Task SetShape(Guid id, string assignments, params (string, object)[] parameters) =>
            await Execute(_local, "UPDATE primshapes SET " + assignments + " WHERE UUID=@id", parameters.Append(("id", id.ToString())).ToArray());

        [Test]
        public async Task PlantsAreSelectedWithoutTheScaleAndTextureTestsAndKeepTheirSpeciesAndNothingElseChanges() {
            Guid tree = Guid.NewGuid(), newTree = Guid.NewGuid(), grass = Guid.NewGuid(), noTexture = Guid.NewGuid(), zero = Guid.NewGuid(), noState = Guid.NewGuid(), badShape = Guid.NewGuid();
            await AddPrim(tree, tree, 1, 0.5, pcode: 255); await SetShape(tree, "State=20");
            await AddPrim(newTree, newTree, 1, 0.2, pcode: 111); await SetShape(newTree, "State=7, Texture=NULL");
            // A NewTree that would pass every test an ordinary prim must pass (textured, 4 m) is not selected either: no viewer creates an object for it.
            Guid bigNewTree = Guid.NewGuid();
            await AddPrim(bigNewTree, bigNewTree, 1, 4, pcode: 111); await SetShape(bigNewTree, "State=7");
            await AddPrim(grass, grass, 1, 0.1, pcode: 95); await SetShape(grass, "State=2");
            await AddPrim(noTexture, noTexture, 1, 4, pcode: 255, texture: Array.Empty<byte>()); await SetShape(noTexture, "State=3");
            await AddPrim(zero, zero, 1, 4, pcode: 255); await SetShape(zero, "ScaleX=0, ScaleY=0, State=1");
            await AddPrim(noState, noState, 1, 4, pcode: 255); await SetShape(noState, "State=NULL");
            await AddPrim(badShape, badShape, 1, 4, pcode: 255); await SetShape(badShape, "PathBegin=NULL, State=9");

            // Everything that is not a plant keeps the earlier tests exactly.
            Guid small = Guid.NewGuid(), emptyTexture = Guid.NewGuid(), nullPCode = Guid.NewGuid(), other = Guid.NewGuid(), prim = Guid.NewGuid();
            await AddPrim(small, small, 1, 1);                                          // scale 1 on every axis: not above 1
            await AddPrim(emptyTexture, emptyTexture, 1, 4, texture: Array.Empty<byte>());
            await AddPrim(nullPCode, nullPCode, 1, 4); await SetShape(nullPCode, "PCode=NULL");
            await AddPrim(other, other, 1, 4, pcode: 47); await AddPrim(prim, prim, 1, 2);

            // Moving, altitude and region apply to plants as to prims.
            Guid physical = Guid.NewGuid(), temporary = Guid.NewGuid(), onRez = Guid.NewGuid(), both = Guid.NewGuid(), high = Guid.NewGuid(), edge = Guid.NewGuid(), elsewhere = Guid.NewGuid();
            await AddPrim(physical, physical, 1, 4, 0x1, 255); await AddPrim(temporary, temporary, 1, 4, 0x40000000, 111); await AddPrim(onRez, onRez, 1, 4, 0x20000000, 95);
            await AddPrim(both, both, 1, 4, 0x60000001, 255);
            await AddPrim(high, high, 1, 4, 0, 255, 766); await AddPrim(edge, edge, 1, 4, 0, 255, 765.5);
            await AddPrim(elsewhere, elsewhere, 1, 4, 0, 255);
            await Execute(_local, "UPDATE prims SET RegionUUID=@other WHERE UUID=@id", ("other", _remoteId.ToString()), ("id", elsewhere.ToString()));
            // A tree on a physical root's linkset moves with it; one on a plain root does not.
            Guid root = Guid.NewGuid(), movingChild = Guid.NewGuid(), plainRoot = Guid.NewGuid(), plainChild = Guid.NewGuid();
            await AddPrim(root, root, 1, 0.5, 0x1); await AddPrim(movingChild, root, 2, 4, 0, 255, child: true);
            await AddPrim(plainRoot, plainRoot, 1, 0.5); await AddPrim(plainChild, plainRoot, 2, 0.5, 0, 255, child: true);

            var prims = await new RDBMap(_config).GetRegionByUUID(_localId).GetPrimsAsync();
            Assert.That(prims.Select(p => p.Id), Is.EquivalentTo(new[] { tree, grass, noTexture, zero, noState, badShape, other, prim, edge, plainChild }));

            var byId = prims.ToDictionary(p => p.Id);
            Assert.That(byId[tree], Has.Property("PCode").EqualTo(255).And.Property("State").EqualTo(20).And.Property("IsTree").True.And.Property("IsPlant").True);
            Assert.That(byId, Does.Not.ContainKey(newTree).And.Not.ContainKey(bigNewTree), "PCode 111 is never selected (ADR 0081)");
            Assert.That(byId[noTexture].Texture, Is.Empty, "a plant's empty texture entry reads as empty rather than failing the region read");
            Assert.That(byId[grass], Has.Property("PCode").EqualTo(95).And.Property("State").EqualTo(2).And.Property("IsGrass").True.And.Property("IsTree").False);
            Assert.That(byId[noTexture].Texture, Is.Empty);
            Assert.That(byId[zero].Scale.X, Is.EqualTo(0));
            Assert.That(byId[noState].State, Is.Null);
            Assert.That(byId[badShape].Shape, Is.Null, "an invalid packed shape is still not invented");
            Assert.That(byId[badShape], Has.Property("IsTree").True.And.Property("State").EqualTo(9));
            Assert.That(byId[other].PCode, Is.EqualTo(47));
            Assert.That(byId[other].IsPlant, Is.False);
            Assert.That(byId[prim], Has.Property("PCode").EqualTo(9).And.Property("IsPlant").False);
            Assert.That(byId[plainChild].RootRotation, Is.Not.Null, "a child tree is placed through its root's rotation like any child");
            Assert.That(byId[plainChild].ComputeWorldPosition().Value.Z, Is.EqualTo(34).Within(1e-4));
        }

        [Test]
        public async Task TheLightQueryAndItsPCodeNineRuleAreUnchangedByPlants() {
            Assert.That(Prim.LightQuery, Does.Contain("ps.PCode = 9"));
            Guid tree = Guid.NewGuid();
            await AddLamp(_local, _localId, tree, tree, 1, 4, WhiteLamp, pcode: 255);
            var lights = await new RDBMap(_config).GetRegionByUUID(_localId).GetLightPrimsAsync();
            Assert.That(lights.Lights, Is.Empty, "a tree is never a light source");
        }
    }
}
