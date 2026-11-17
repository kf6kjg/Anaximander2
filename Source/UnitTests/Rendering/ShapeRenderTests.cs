using System;
using System.Linq;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class ShapeRenderTests {
    internal static Prim Prim(PrimShape shape, Vector3 position, Vector3 scale, Quaternion? rotation = null, Primitive.TextureEntry entry = null) {
        var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
        Fixtures.Set(prim, "Shape", shape); Fixtures.Set(prim, "GroupPosition", position);
        Fixtures.Set(prim, "Scale", scale); Fixtures.Set(prim, "Rotation", rotation ?? Quaternion.Identity);
        if (entry == null) {
            entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
            entry.DefaultTexture.RGBA = new Color4(1f, 0f, 0f, 1f);
        }
        Fixtures.Set(prim, "Texture", entry.GetBytes());
        return prim;
    }

    [Test]
    public async Task ParametricSilhouettesHaveCirclesHolesAndCutsRatherThanBoundingSquares() {
        await using var cache = new TextureCache((_, _) => throw new InvalidOperationException("Built-in blank requires no fetch."));
        var shapes = new[] { ShapeMeshTests.Cylinder, ShapeMeshTests.HollowBox, ShapeMeshTests.Torus, ShapeMeshTests.CutSphere };
        var prims = shapes.Select((s, i) => Prim(s, new Vector3(40+58*i,128,40), new Vector3(36,36,20),
            i == 2 ? new Quaternion(0, MathF.Sin(MathF.PI/4), 0, MathF.Cos(MathF.PI/4)) : null)).ToArray();
        using var bitmap = new DirectBitmap(512, 512);
        await new OBBRenderer(Fixtures.Config(".",512), cache).RenderAsync(Fixtures.Terrain(),Vector2.Zero,prims,bitmap);
        SKColor background = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
        Assert.That(bitmap.Bitmap.GetPixel(80,256), Is.EqualTo(SKColors.Red));
        Assert.That(bitmap.Bitmap.GetPixel(112,224), Is.EqualTo(background), "Cylinder corner is outside the circle.");
        Assert.That(bitmap.Bitmap.GetPixel(196,256), Is.EqualTo(background), "Hollow box center is open.");
        Assert.That(bitmap.Bitmap.GetPixel(228,256), Is.EqualTo(SKColors.Red));
        Assert.That(bitmap.Bitmap.GetPixel(312,256), Is.EqualTo(background), "Turned torus center is open.");
        Assert.That(bitmap.Bitmap.GetPixel(312,231), Is.EqualTo(SKColors.Red));
        Assert.That(Enumerable.Range(392,72).Any(x => Enumerable.Range(220,72).Any(y => bitmap.Bitmap.GetPixel(x,y) == SKColors.Red)), Is.True);
        Fixtures.Review("parametric-shapes-after.png", bitmap.Bitmap);
    }

    [Test]
    public async Task CapFaceOrdinalsAndInvertedBottomColorsMatchTheShape() {
        var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
        entry.DefaultTexture.RGBA = new Color4(1f,0f,0f,1f);
        entry.CreateFace(0).RGBA = new Color4(0f,0f,1f,1f);
        entry.CreateFace(2).RGBA = new Color4(0f,1f,0f,1f);
        var upright = Prim(ShapeMeshTests.Cylinder,new Vector3(80,128,40),new Vector3(32,32,8),entry:entry);
        var inverted = Prim(ShapeMeshTests.Cylinder,new Vector3(160,128,40),new Vector3(32,32,8),new Quaternion(1,0,0,0),entry);
        await using var cache = new TextureCache((_,_) => throw new InvalidOperationException());
        using var bitmap = new DirectBitmap(256,256);
        await new OBBRenderer(Fixtures.Config("."),cache).RenderAsync(Fixtures.Terrain(),Vector2.Zero,new[] {upright,inverted},bitmap);
        Assert.That(bitmap.Bitmap.GetPixel(80,128),Is.EqualTo(SKColors.Blue));
        Assert.That(bitmap.Bitmap.GetPixel(160,128),Is.EqualTo(SKColors.Lime));
        Fixtures.Review("parametric-cap-faces.png",bitmap.Bitmap);
    }

    [Test]
    public async Task MixedSquareHollowPreservesViewerSizedOpeningOnBothCaps() {
        var shape=ShapeMeshTests.Cylinder with { ProfileCurve=0x20,ProfileHollow=20000 };
        var up=Prim(shape,new Vector3(80,128,40),new Vector3(64,64,8));
        var down=Prim(shape,new Vector3(176,128,40),new Vector3(64,64,8),new Quaternion(1,0,0,0));
        await using var cache=new TextureCache((_,_)=>throw new InvalidOperationException());
        using var bitmap=new DirectBitmap(256,256);
        await new OBBRenderer(Fixtures.Config("."),cache).RenderAsync(Fixtures.Terrain(),Vector2.Zero,new[] {up,down},bitmap);
        foreach(int center in new[] {80,176}) {
            Assert.That(bitmap.Bitmap.GetPixel(center+15,128),Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()),
                "The square hollow's viewer radius is .707107 times hollowness, independent of circular subdivisions.");
            Assert.That(bitmap.Bitmap.GetPixel(center+25,128),Is.EqualTo(SKColors.Red));
        }
        Fixtures.Review("parametric-mixed-hollow-caps.png",bitmap.Bitmap);
    }

    [Test]
    public async Task GroundCoverMegaprimDrawsAndPlatformAboveAltitudeCutoffIsOmitted() {
        await using var cache = new TextureCache((_,_) => throw new InvalidOperationException());
        var ground=Prim(PrimShape.Box,new Vector3(128,128,23),new Vector3(240,240,4));
        var sky=Prim(PrimShape.Box,new Vector3(128,128,300),new Vector3(240,240,4));
        using var bitmap=new DirectBitmap(256,256);
        var renderer=new OBBRenderer(Fixtures.Config("."),cache);
        await renderer.RenderAsync(Fixtures.Terrain(),Vector2.Zero,new[] {ground},bitmap);
        Assert.That(bitmap.Bitmap.GetPixel(20,20),Is.EqualTo(SKColors.Red));
        Fixtures.Review("parametric-ground-cover.png",bitmap.Bitmap);
        await renderer.RenderAsync(Fixtures.Terrain(),Vector2.Zero,new[] {sky},bitmap);
        Assert.That(bitmap.Bitmap.GetPixel(128,128),Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
        Fixtures.Review("parametric-sky-platform.png",bitmap.Bitmap);
    }
}
