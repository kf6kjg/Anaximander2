using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D.Plants;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// PCode 111 (NewTree) is no object in any viewer (ADR 0081): <c>LLViewerObject::createObject</c> creates nothing for it. A 111 row that reaches the
/// renderer (the geometry query no longer selects one) draws nothing in 2D, has no plant instance and casts nothing in 3D, and is not part of any
/// reuse key; a region whose rows held one bakes again, as its plant rows change.
/// </summary>
[TestFixture, Category("Rendering")]
public class NewTreeTests {
    private static readonly Terrain Ground = Fixtures.Terrain((x, y) => 30, water: 0);

    private static Prim NewTree(float x, float y, int species = 0) =>
        PlantInstanceTests.Own(PlantFixtures.Tree(x, y, 30, species, new Vector3(30, 30, 30), pcode: Prim.NewTreePCode));

    [Test]
    public async Task ANewTreeDrawsNothingInTwoDimensions() {
        var textures = PlantFixtures.Textures.For(0);
        var used = new OBBRenderer[1];
        foreach (var frame in new[] { null, EnvironmentFrame.Default }) {
            using var bare = await PlantFixtures.RenderAsync(textures, Ground, Array.Empty<Prim>(), 256, frame);
            using var withNewTree = await PlantFixtures.RenderAsync(textures, Ground, new[] { NewTree(128, 128) }, 256, frame, used);
            Assert.That(EnvironmentScene.Hash(withNewTree), Is.EqualTo(EnvironmentScene.Hash(bare)), "a PCode 111 row leaves the tile as it was");
            Assert.That(used[0].LastPlants.Drawn, Is.Zero);
            // The same row as a Tree (255) is drawn: the 111 row is dropped for its PCode alone.
            var tree = PlantInstanceTests.Own(PlantFixtures.Tree(128, 128, 30, 0, new Vector3(30, 30, 30)));
            using var withTree = await PlantFixtures.RenderAsync(textures, Ground, new[] { tree }, 256, frame);
            Assert.That(EnvironmentScene.Hash(withTree), Is.Not.EqualTo(EnvironmentScene.Hash(bare)));
        }
    }

    [Test]
    public async Task ANewTreeHasNoPlantInstanceCastsNothingAndIsNotInTheKey() {
        var textures = PlantFixtures.Textures.For(0);
        await using var cache = new TextureCache(textures.Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        var plants = await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, Ground, new[] { NewTree(128, 128) },
            EnvironmentField.Uniform(EnvironmentFrame.Default), 256, CancellationToken.None);
        Assert.That(plants.Content.InstanceCount, Is.Zero);
        Assert.That(plants.Casters, Is.Empty);
        Assert.That(RegionPlants.Inputs(new[] { NewTree(128, 128) }, 1000), Is.Empty);
        Assert.That(StructureBake.Inputs(new[] { NewTree(128, 128) }, 1000), Is.Empty, "not a structure input either");

        // The key: a 111 row adds nothing, so a region of 111 trees only has the plant-free key, and one with a tree keeps the key of the tree alone.
        // Both differ from the key that held the row as a plant (as the 111 row was keyed before ADR 0081, here a 255 in its place): such regions bake again.
        var baker = new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), drapeSize: 64);
        var field = EnvironmentField.Uniform(EnvironmentFrame.Default);
        string Key(params Prim[] prims) => baker.DrapeKey(PlantInstanceTests.GroveRegion, 3, 4, Ground, prims, new Vector2(3, 4), field, []);
        var tree = PlantInstanceTests.Own(PlantFixtures.Tree(60, 60, 30, 0, new Vector3(6, 6, 9)));
        var asTree = PlantInstanceTests.Own(PlantFixtures.Tree(128, 128, 30, 0, new Vector3(30, 30, 30)));
        Assert.That(Key(NewTree(128, 128)), Is.EqualTo(Key()));
        Assert.That(Key(tree, NewTree(128, 128)), Is.EqualTo(Key(tree)));
        Assert.That(Key(asTree), Is.Not.EqualTo(Key()));
        Assert.That(Key(tree, asTree), Is.Not.EqualTo(Key(tree)));
    }
}
