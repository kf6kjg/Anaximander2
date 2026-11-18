using System;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class AdjacentTerrainTests {
    [Test]
    public async Task UnequalAdjacentTerrainCharacterizesRetainedLocalCenterAltitudePolicy() {
        await using var cache=new TextureCache((_,_)=>throw new InvalidOperationException("Verified blank needs no asset read."));
        var low=Fixtures.Terrain((_,_)=>20); Fixtures.Set(low,"TerrainHeightMin",20d);
        var high=Fixtures.Terrain((_,_)=>100); Fixtures.Set(high,"TerrainHeightMin",100d);
        // Same world object crossing the east edge of the low region, translated
        // by one region for its neighbor. Existing center-based altitude policy
        // suppresses it in its owner but not as an adjacent-region contribution.
        var owned=ShapeRenderTests.Prim(PrimShape.Box,new Vector3(250,128,300),new Vector3(64,64,8));
        var adjacent=ShapeRenderTests.Prim(PrimShape.Box,new Vector3(-6,128,300),new Vector3(64,64,8));
        using var west=new DirectBitmap(256,256); using var east=new DirectBitmap(256,256);
        var renderer=new OBBRenderer(Fixtures.Config("."),cache);
        await renderer.RenderAsync(low,Vector2.Zero,new[] {owned},west);
        await renderer.RenderAsync(high,new Vector2(1,0),new[] {adjacent},east);
        Assert.That(west.Bitmap.GetPixel(250,128),Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
        Assert.That(east.Bitmap.GetPixel(8,128),Is.EqualTo(SKColors.Red));
        Fixtures.Review("parametric-adjacent-low-altitude.png",west.Bitmap);
        Fixtures.Review("parametric-adjacent-high-altitude.png",east.Bitmap);
    }
}
