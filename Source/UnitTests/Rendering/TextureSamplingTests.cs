using System;
using System.Linq;
using System.IO;
using System.Threading;
using DataReader;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Geometry;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class TextureSamplingTests {
    [TestCase(1, 1, 0, 0, 0, .25, .125)]
    [TestCase(1, 1, .125, .25, 0, .375, -.125)]
    [TestCase(2, 3, 0, 0, 0, 0, -.625)]
    [TestCase(-1, -1, 0, 0, 0, .75, .875)]
    [TestCase(-1, 1, 0, 0, 0, .75, .125)]
    [TestCase(1, -1, 0, 0, 0, .25, .875)]
    [TestCase(1, 1, 0, 0, 1, .875, .25)]
    [TestCase(1, 1, 0, 0, -1, .125, .75)]
    [TestCase(2, -.5, .1, .2, 1, 1.35, .425)]
    public void ImageRowTransformMatchesPinnedViewerBottomOriginMath(double ru, double rv, double ou,
            double ov, int quarterTurns, double expectedU, double expectedV) {
        // The viewer starts at native UV(.25,.875), rotates about(.5,.5),
        // applies signed repeats, then adds native offsets. Convert T to row V
        // only after that operation; these independent explicit values detect
        // copying the viewer matrix onto an already-flipped row coordinate.
        var face = Face(); face.RepeatU = (float)ru; face.RepeatV = (float)rv;
        face.OffsetU = (float)ou; face.OffsetV = (float)ov; face.Rotation = (float)(quarterTurns*Math.PI/2);
        var result = new FaceTextureSampler(Texture.DEFAULT, face).Transform(
            new MeshVertex(Vector3.Zero, Vector3.UnitZ, new Vector2(.25f,.125f)), Vector3.One);
        Assert.That(result.U, Is.EqualTo(expectedU).Within(.0000001));
        Assert.That(result.V, Is.EqualTo(expectedV).Within(.0000001));
    }

    [TestCase(0, 0, 1, 1.5, -.5)]
    [TestCase(0, 0, -1, 1.5, 1.5)]
    [TestCase(1, 0, 0, 1.5, -5.5)]
    [TestCase(-1, 0, 0, -.5, -5.5)]
    [TestCase(0, 1, 0, -.5, -5.5)]
    [TestCase(0, -1, 0, 1.5, -5.5)]
    public void PlanarProjectionUsesLocalNormalAndNonUniformPrimScale(int nx, int ny, int nz, double u, double v) {
        var face = Face(); face.TexMapType = MappingType.Planar;
        var result = new FaceTextureSampler(Texture.DEFAULT, face).Transform(new MeshVertex(
            new Vector3(.125f,.25f,.5f), new Vector3(nx,ny,nz), Vector2.Zero), new Vector3(4,2,6));
        Assert.That(result.U, Is.EqualTo(u)); Assert.That(result.V, Is.EqualTo(v));
    }

    [Test]
    public void MipSelectionBoundsBothAnisotropicAndRotatedFootprints() {
        var texture = Texture.FromAsset(TextureDecodeTests.Asset("textures/hidden-picture.jp2"));
        var sampler = new FaceTextureSampler(texture, Face());
        Assert.That(sampler.SelectLevel(1d/16,0,0,1d/16).Width, Is.EqualTo(16));
        Assert.That(sampler.SelectLevel(1d/4,0,0,1d/64).Width, Is.EqualTo(4));
        Assert.That(sampler.SelectLevel(1d/16,1d/16,0,0).Width, Is.EqualTo(8));
        Assert.That(sampler.SelectLevel(1e38,0,0,1e38).Width, Is.EqualTo(1));
        var mip = sampler.SelectLevel(1d/16,0,0,1d/16);
        for (int y=0;y<16;++y) for(int x=0;x<16;++x)
            Assert.That(sampler.Sample(mip,(x+.5)/16,(y+.5)/16), Is.EqualTo(new SKColor(128,128,128)));
    }

    [Test]
    public void RepeatWrappingAndTintUseStraightChannelsAndSampledAlpha() {
        var texture = Texture.FromRgba(2,1,new byte[] { 200,100,40,255, 250,1,240,0 });
        var face = Face(); face.RGBA = new Color4(.5f,1f,.25f,.5f);
        var sampler = new FaceTextureSampler(texture,face); var level = texture.Levels[^1];
        Assert.That(sampler.Sample(level,.125,.5), Is.EqualTo(new SKColor(99,100,9,127)));
        Assert.That(sampler.Sample(level,-.125,.5).Alpha, Is.Zero);
        Assert.That(sampler.Sample(level,1.125,.5), Is.EqualTo(sampler.Sample(level,.125,.5)));
    }

    [Test]
    public void MixedTexelAlphaHasIdenticalCoverageInBothRasterPasses() {
        // Original columns opaque red, partial blue, clear; area reduction keeps
        // exact two-column bands on a four-texel test strip.
        var texture = Texture.FromRgba(4,1,new byte[] { 240,0,0,255, 240,0,0,255, 0,0,200,128, 200,240,0,0 });
        var sampler = new FaceTextureSampler(texture,Face());
        var raster = new SurfaceRasterizer(256,256);
        var a = new Vector3(96,96,30); var b = new Vector3(160,96,30);
        var c = new Vector3(160,160,30); var d = new Vector3(96,160,30);
        raster.AddTriangle(a,b,c,new TextureCoordinate(0,1),new TextureCoordinate(1,1),new TextureCoordinate(1,0),sampler);
        raster.AddTriangle(c,d,a,new TextureCoordinate(1,0),new TextureCoordinate(0,0),new TextureCoordinate(0,1),sampler);
        using var image = new DirectBitmap(256,256); image.Bitmap.Erase(SKColors.White);
        raster.Draw(Fixtures.Terrain(),image,default);
        Assert.That(image.Bitmap.GetPixel(100,128), Is.EqualTo(new SKColor(240,0,0)));
        Assert.That(image.Bitmap.GetPixel(136,128), Is.EqualTo(new SKColor(127,127,227)));
        Assert.That(image.Bitmap.GetPixel(152,128), Is.EqualTo(SKColors.White));
        // Alpha across the shared diagonal is applied exactly once.
        Assert.That(image.Bitmap.GetPixel(136,119), Is.EqualTo(new SKColor(127,127,227)));
        Fixtures.Review("texture-mixed-alpha.png",image.Bitmap);
    }

    [TestCase(1f,1f,0f,0f,0f,MappingType.Default,"normal")]
    [TestCase(3f,2f,0f,0f,0f,MappingType.Default,"repeat")]
    [TestCase(-1f,-1f,0f,0f,0f,MappingType.Default,"negative")]
    [TestCase(1f,1f,.25f,.25f,0f,MappingType.Default,"offset")]
    [TestCase(1f,1f,0f,0f,1.57079632679f,MappingType.Default,"rotate")]
    [TestCase(1f,1f,0f,0f,-1.57079632679f,MappingType.Default,"rotate-negative")]
    [TestCase(1f,-1f,0f,0f,0f,MappingType.Default,"negative-v")]
    [TestCase(.025f,.025f,0f,0f,0f,MappingType.Planar,"planar")]
    public async Task AsymmetricTextureRendersThroughEffectiveTeTransform(float ru,float rv,float ou,float ov,float rotation,MappingType mapping,string name) {
        using var folder = new TextureDetailTests.TemporaryFolder();
        var asset = TextureDecodeTests.Asset("textures/asymmetric-repeat.jp2");
        await using var cache = new TextureCache((id,_) => Task.FromResult(id==asset.Id ? asset : null));
        var prim = TextureDetailTests.Prim(asset.Id,new Vector3(64,64,2),face => {
            face.RepeatU=ru; face.RepeatV=rv; face.OffsetU=ou; face.OffsetV=ov; face.Rotation=rotation; face.TexMapType=mapping;
        });
        using var image = new DirectBitmap(256,256);
        await new OBBRenderer(Fixtures.Config(folder.Path),cache).RenderAsync(Fixtures.Terrain(),Vector2.Zero,new[]{prim},image);
        var texture = Texture.FromAsset(asset);
        var face = new Primitive.TextureEntry(prim.Texture,0,prim.Texture.Length).DefaultTexture;
        // Native viewer top-cap UV at world(100.5,150.5) is(4.5/64,54.5/64).
        // Native planar projection substitutes(.5+2*x,.5+2*y) in scaled local units.
        double nativeU = mapping==MappingType.Planar ? .5+2*(100.5-128) : 4.5/64;
        double nativeV = mapping==MappingType.Planar ? .5+2*(150.5-128) : 54.5/64;
        double centeredU=nativeU-.5,centeredV=nativeV-.5;
        double u=(centeredU*Math.Cos(face.Rotation)+centeredV*Math.Sin(face.Rotation))*face.RepeatU+face.OffsetU+.5;
        double v=1-((-centeredU*Math.Sin(face.Rotation)+centeredV*Math.Cos(face.Rotation))*face.RepeatV+face.OffsetV+.5);
        // Derivatives use <=16texels/64px at these repeats, so native16x16 is selected.
        var level=texture.Levels[^1];
        int x=(int)Math.Floor((u-Math.Floor(u))*level.Width), y=(int)Math.Floor((v-Math.Floor(v))*level.Height);
        int offset=(y*level.Width+x)*4;
        var expected=new SKColor(level.Pixels[offset],level.Pixels[offset+1],level.Pixels[offset+2],level.Pixels[offset+3]);
        Assert.That(image.Bitmap.GetPixel(100,105),Is.EqualTo(expected));
        Fixtures.Review("texture-asymmetric-"+name+".png",image.Bitmap);
    }

    [Test]
    public void VisibilityProofChecksEveryRetainedLevelAfterTintMultiplication() {
        var rgba = new byte[32*32*4]; rgba[3] = 255;
        var texture = Texture.FromRgba(32,32,rgba);
        Assert.That(texture.AverageColor.A, Is.Zero, "The rounded mean hides one visible source texel.");
        Assert.That(new FaceTextureSampler(texture,Face()).IsInvisible, Is.False);
        var face = Face(); face.RGBA = new Color4(1f,1f,1f,.005f);
        Assert.That(new FaceTextureSampler(texture,face).IsInvisible, Is.True,
            "Even the maximum alpha becomes1, below the fragment visibility threshold.");
        face.RGBA = new Color4(1f,1f,1f,.01f);
        Assert.That(new FaceTextureSampler(texture,face).IsInvisible, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MoreThanWorkLimitMissingOrClearFullRegionFacesPermitValidTilePublication(bool clearTexture) {
        using var folder = new TextureDetailTests.TemporaryFolder();
        var asset = TextureDecodeTests.Asset("textures/alpha-zero-rgb.jp2");
        int reads = 0;
        await using var cache = new TextureCache((id,_) => {
            Interlocked.Increment(ref reads);
            return Task.FromResult(clearTexture && id==asset.Id ? asset : null);
        });
        var ignored = TextureDetailTests.Prim(asset.Id,new Vector3(256,256,2));
        var visible = TextureDetailTests.Prim(Guid.Parse(Texture.BLANK_TEXTURE_ID),new Vector3(8,8,2),
            face => face.RGBA = new Color4(1f,0f,0f,1f));
        Fixtures.Set(visible,"GroupPosition",new Vector3(128,128,40));
        using var image = new DirectBitmap(256,256);
        var config = Fixtures.Config(folder.Path);
        // 2050 two-triangle full-region tops would charge 268697600 pixel
        // tests, exceeding the268435456 budget before reaching the valid prim.
        await new OBBRenderer(config,cache).RenderAsync(Fixtures.Terrain(),Vector2.Zero,
            Enumerable.Repeat(ignored,2050).Append(visible),image);
        Assert.That(image.Bitmap.GetPixel(128,128), Is.EqualTo(SKColors.Red));
        Assert.That(image.Bitmap.GetPixel(10,10), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
        var writer = new TileImageWriter(config); var region = Guid.NewGuid();
        writer.WriteTile(1,2,1,region,image.Bitmap);
        using var published = SKBitmap.Decode(Path.Combine(folder.Path,"map-1-1-2-objects.png"));
        Assert.That(published.GetPixel(128,128), Is.EqualTo(SKColors.Red));
        Assert.That(File.Exists(Path.Combine(folder.Path,Constants.ReverseLookupPath,region.ToString())), Is.True);
        Assert.That(reads, Is.EqualTo(clearTexture ? 1 : 2050),
            "Successful clear summaries share memory; misses retain their retry contract.");
    }

    [TestCase(2,2)]
    [TestCase(4,2)]
    [TestCase(2,4)]
    public void FiniteNegativeSeamsStayOnLastTexelOfEachAxis(int width,int height) {
        var texture = DistinctTexture(width,height);
        var sampler = new FaceTextureSampler(texture,Face()); var mip = texture.Levels[^1];
        SKColor Texel(int x,int y) => new((byte)(10+x),(byte)(20+y),30);
        foreach (double below in new[] { -double.Epsilon, -Math.ScaleB(1d,-54) }) {
            Assert.That(sampler.Sample(mip,below,0), Is.EqualTo(Texel(width-1,0)));
            Assert.That(sampler.Sample(mip,0,below), Is.EqualTo(Texel(0,height-1)));
            Assert.That(sampler.Sample(mip,below,below), Is.EqualTo(Texel(width-1,height-1)));
        }
        Assert.That(sampler.Sample(mip,0,0), Is.EqualTo(Texel(0,0)));
        Assert.That(sampler.Sample(mip,1,1), Is.EqualTo(Texel(0,0)));
        Assert.That(sampler.Sample(mip,double.Epsilon,double.Epsilon), Is.EqualTo(Texel(0,0)));
        Assert.That(sampler.Sample(mip,Math.BitDecrement(1d),Math.BitDecrement(1d)), Is.EqualTo(Texel(width-1,height-1)));
        Assert.That(sampler.Sample(mip,Math.BitDecrement(-1d),Math.BitDecrement(-1d)), Is.EqualTo(Texel(width-1,height-1)));
        Assert.That(sampler.Sample(mip,double.NaN,0), Is.EqualTo(default(SKColor)));
        Assert.That(sampler.Sample(mip,0,double.PositiveInfinity), Is.EqualTo(default(SKColor)));
    }

    [Test]
    public void RasterizerConstantTinyNegativeUvsCannotEscapeMipBounds() {
        var texture = DistinctTexture(4,2); var sampler = new FaceTextureSampler(texture,Face());
        var raster = new SurfaceRasterizer(256,256);
        var uv = new TextureCoordinate(-double.Epsilon,-Math.ScaleB(1d,-54));
        raster.AddTriangle(new Vector3(96,96,30),new Vector3(160,96,30),new Vector3(160,160,30),uv,uv,uv,sampler);
        raster.AddTriangle(new Vector3(160,160,30),new Vector3(96,160,30),new Vector3(96,96,30),uv,uv,uv,sampler);
        using var image = new DirectBitmap(256,256); image.Bitmap.Erase(SKColors.White);
        raster.Draw(Fixtures.Terrain(),image,default);
        Assert.That(image.Bitmap.GetPixel(128,128), Is.EqualTo(new SKColor(13,21,30)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvertedLowerCapPreservesViewerTransparentLeftAndOpaqueRight(bool cylinder) {
        using var folder = new TextureDetailTests.TemporaryFolder();
        var asset = TextureDecodeTests.Asset("textures/alpha-mask.jp2");
        await using var cache = new TextureCache((id,_) => Task.FromResult(id==asset.Id ? asset : null));
        var prim = TextureDetailTests.Prim(asset.Id,new Vector3(64,64,2));
        Fixtures.Set(prim,"Shape",PrimShape.Box with { ProfileCurve = (byte)(cylinder ? 0 : 1) });
        Fixtures.Set(prim,"Rotation",new Quaternion(1,0,0,0));
        using var image = new DirectBitmap(256,256);
        await new OBBRenderer(Fixtures.Config(folder.Path),cache).RenderAsync(Fixtures.Terrain(),Vector2.Zero,new[]{prim},image);
        // Pinned viewer lower-cap native U=.5+profileX. The X-axis inversion
        // leaves world X unchanged, so left maps to sourcecolumn0(alpha0),
        // right to sourcecolumn3(alpha255). This oracle does not call Transform.
        Assert.That(image.Bitmap.GetPixel(100,128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
        Assert.That(image.Bitmap.GetPixel(155,128), Is.EqualTo(new SKColor(200,100,40)));
        Fixtures.Review("texture-inverted-alpha-"+(cylinder ? "cylinder" : "box")+".png",image.Bitmap);

        // The alpha mask varies only with U, so it cannot see a V error. Repeat the same
        // inverted lower cap with the four-quadrant texture and sample off the centerline.
        // Viewer lower cap (createCap): native (px+.5,.5-py), image rows (.5+px,.5+py); for the
        // line path (px,py)=(local X,local Y). The 180 degree turn about X maps
        // world (x,y) to local ((x-128)/64,-(y-128)/64).
        var quadrants = TextureDecodeTests.Asset("textures/asymmetric-repeat.jp2");
        await using var quadrantCache = new TextureCache((id,_) => Task.FromResult(id==quadrants.Id ? quadrants : null));
        var quadrantPrim = TextureDetailTests.Prim(quadrants.Id,new Vector3(64,64,2));
        Fixtures.Set(quadrantPrim,"Shape",PrimShape.Box with { ProfileCurve = (byte)(cylinder ? 0 : 1) });
        Fixtures.Set(quadrantPrim,"Rotation",new Quaternion(1,0,0,0));
        using var quadrantImage = new DirectBitmap(256,256);
        await new OBBRenderer(Fixtures.Config(folder.Path),quadrantCache).RenderAsync(Fixtures.Terrain(),Vector2.Zero,new[]{quadrantPrim},quadrantImage);
        var level = Texture.FromAsset(quadrants).Levels[^1];
        (double U,double V) LowerCap(int col,int row) => (.5+(col+.5-128)/64, .5-(255-row+.5-128)/64);
        var expected = new System.Collections.Generic.List<SKColor>();
        foreach (var (lx,ly) in new[] { (-.25,-.25),(.25,-.25),(-.25,.25),(.25,.25),(-.125,.3125),(.375,-.1875) }) {
            var (col,row) = CenteredTexelPixel(LowerCap,(int)Math.Floor(128+64*lx),255-(int)Math.Floor(128-64*ly),16);
            var (u,v) = LowerCap(col,row);
            var texel = Texel(level,u,v); expected.Add(texel);
            Assert.That(quadrantImage.Bitmap.GetPixel(col,row), Is.EqualTo(texel), $"pixel ({col},{row}) u={u} v={v}");
        }
        Assert.That(expected.Distinct().Count(), Is.GreaterThanOrEqualTo(4), "U and V errors must each change the expected colors");
        Fixtures.Review("texture-inverted-quadrants-"+(cylinder ? "cylinder" : "box")+".png",quadrantImage.Bitmap);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CutCircularPrimCapsSampleViewerProfileUvsOffTheCenterlineInBothOrientations(bool aboutY) {
        // Half torus (path cut at 180 degrees, PathScaleY 150). Turned 180 degrees about X or Y it
        // lies below its z=30 begin/end caps, which then face the camera. Pinned viewer
        // (llvolume.cpp genNGon, createCap): begin cap (ang 0) vertex = (-px*holeX, r-py*holeY, 0),
        // end cap (ang pi) = (-px*holeX, -r+py*holeY, 0) with r=.25, holeX=1, holeY=.5 and UV
        // lower=(.5+px,.5+py), upper=(.5+px,.5-py) in image rows. Inverting those gives the
        // expected UV from the pixel alone; this oracle never calls the mesher or the sampler.
        using var folder = new TextureDetailTests.TemporaryFolder();
        var asset = TextureDecodeTests.Asset("textures/asymmetric-repeat.jp2");
        await using var cache = new TextureCache((id,_) => Task.FromResult(id==asset.Id ? asset : null));
        var prim = TextureDetailTests.Prim(asset.Id,new Vector3(64,64,2));
        Fixtures.Set(prim,"Shape",PrimShape.Box with { PathCurve = 32, ProfileCurve = 0, PathScaleY = 150, PathEnd = 25000 });
        Fixtures.Set(prim,"Rotation",aboutY ? new Quaternion(0,1,0,0) : new Quaternion(1,0,0,0));
        using var image = new DirectBitmap(256,256);
        await new OBBRenderer(Fixtures.Config(folder.Path),cache).RenderAsync(Fixtures.Terrain(),Vector2.Zero,new[]{prim},image);
        double signX = aboutY ? -1 : 1, signY = aboutY ? 1 : -1;
        (double Lx,double Ly) Local(int col,int row) => (signX*(col+.5-128)/64, signY*(255-row+.5-128)/64);
        (double U,double V) Cap(int col,int row) {
            var (lx,ly) = Local(col,row);
            double px = -lx;
            return ly > 0 ? (.5+px, .5-(ly-.25)/.5) : (.5+px, .5-(ly+.25)/.5);
        }
        var level = Texture.FromAsset(asset).Levels[^1];
        var expected = new System.Collections.Generic.List<SKColor>();
        foreach (bool lower in new[] { true, false })
            foreach (var (px,py) in new[] { (-.3,.15),(.3,-.15),(.3,.15),(-.3,-.15) }) {
                double lx = -px, ly = lower ? .25-py*.5 : -.25+py*.5;
                var (col,row) = CenteredTexelPixel(Cap,(int)Math.Floor(128+signX*64*lx),255-(int)Math.Floor(128+signY*64*ly),16);
                Assert.That(Local(col,row).Ly > 0, Is.EqualTo(lower), "target pixel stays on its own cap");
                var (u,v) = Cap(col,row);
                var texel = Texel(level,u,v); expected.Add(texel);
                Assert.That(image.Bitmap.GetPixel(col,row), Is.EqualTo(texel), $"{(lower ? "lower" : "upper")} cap pixel ({col},{row}) u={u} v={v}");
            }
        Assert.That(expected.Distinct().Count(), Is.GreaterThanOrEqualTo(4), "U and V errors must each change the expected colors");
        Fixtures.Review("texture-circular-caps-"+(aboutY ? "about-y" : "about-x")+".png",image.Bitmap);
    }

    // The nearest pixel at or just beyond (col,row) whose center lies well inside a texel in both axes.
    private static (int Col,int Row) CenteredTexelPixel(Func<int,int,(double U,double V)> map,int col,int row,int size) {
        for (int dr = 0; dr < 4; ++dr) for (int dc = 0; dc < 4; ++dc) {
            var (u,v) = map(col+dc,row+dr);
            double fu = u*size-Math.Floor(u*size), fv = v*size-Math.Floor(v*size);
            if (fu is >= .2 and <= .8 && fv is >= .2 and <= .8) return (col+dc,row+dr);
        }
        Assert.Fail($"No texel-centered pixel near ({col},{row})."); return default;
    }

    private static SKColor Texel(TextureMip level,double u,double v) {
        int x = (int)Math.Floor((u-Math.Floor(u))*level.Width), y = (int)Math.Floor((v-Math.Floor(v))*level.Height);
        int offset = (y*level.Width+x)*4;
        return new SKColor(level.Pixels[offset],level.Pixels[offset+1],level.Pixels[offset+2],level.Pixels[offset+3]);
    }

    private static Texture DistinctTexture(int width,int height) {
        var rgba = new byte[width*height*4];
        for (int y=0;y<height;++y) for (int x=0;x<width;++x) {
            int offset=(y*width+x)*4;
            rgba[offset]=(byte)(10+x); rgba[offset+1]=(byte)(20+y); rgba[offset+2]=30; rgba[offset+3]=255;
        }
        return Texture.FromRgba(width,height,rgba);
    }

    private static Primitive.TextureEntryFace Face() => new Primitive.TextureEntry(new UUID(Texture.BLANK_TEXTURE_ID)).DefaultTexture;
}
