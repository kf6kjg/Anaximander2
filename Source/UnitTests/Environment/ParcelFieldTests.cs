using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.Eep;
using NUnit.Framework;

namespace UnitTests.Eep;

/// <summary>E5 (ADR 0036): the parcel bitmap layout, the cell-to-pixel map and the frame table built from parcel claims.</summary>
[TestFixture]
public class ParcelFieldTests {
    /// <summary>A bitmap in Halcyon's layout (LSB first, cell = y * 64 + x, y = 0 the southern row) from a cell predicate, written the long way.</summary>
    internal static byte[] Bitmap(Func<int, int, bool> cell) {
        var bytes = new byte[ParcelBitmap.Bytes];
        for (int y = 0; y < 64; ++y)
            for (int x = 0; x < 64; ++x)
                if (cell(x, y)) bytes[(y * 64 + x) / 8] |= (byte)(1 << ((y * 64 + x) % 8));
        return bytes;
    }

    private static readonly EnvironmentFrame Night = TestFrames.PitchBlack();
    private static readonly EnvironmentFrame Dusk = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(12, 0) });
    private static readonly EnvironmentFrame Fog = TestFrames.DenseFog();

    private static Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");
    private static ParcelClaim Claim(int n, byte[] bitmap, EnvironmentFrame frame) => new(Id(n), bitmap, () => frame);

    [Test]
    public void BitsAreLeastSignificantFirstRowMajorWithRowZeroSouth() {
        var bytes = new byte[512];
        bytes[0] = 0b0000_0001;           // Cell 0: x 0, y 0 (south-west).
        bytes[1] = 0b1000_0000;           // Cell 15: x 15, y 0.
        bytes[8] = 0b0000_0010;           // Cell 65: x 1, y 1.
        bytes[511] = 0b1000_0000;         // Cell 4095: x 63, y 63 (north-east).
        Assert.That(ParcelBitmap.Contains(bytes, 0, 0));
        Assert.That(ParcelBitmap.Contains(bytes, 15, 0));
        Assert.That(ParcelBitmap.Contains(bytes, 1, 1));
        Assert.That(ParcelBitmap.Contains(bytes, 63, 63));
        int set = 0;
        for (int y = 0; y < 64; ++y) for (int x = 0; x < 64; ++x) if (ParcelBitmap.Contains(bytes, x, y)) ++set;
        Assert.That(set, Is.EqualTo(4));
        // Bit 0 of a byte is the westernmost of its eight cells, not the easternmost.
        Assert.That(ParcelBitmap.Contains(new byte[512].Select((_, i) => i == 3 ? (byte)0x01 : (byte)0).ToArray(), 24, 0));
        // A whole row is 8 bytes: the second row starts at byte 8.
        Assert.That(ParcelBitmap.Contains(Bitmap((x, y) => y == 1 && x == 5), 5, 1));
        Assert.That(Bitmap((x, y) => y == 1 && x == 5)[8 + 0], Is.EqualTo(0b0010_0000));
    }

    [Test]
    public void ACellsCentreMapsToTheCellOfItsPixelAtEveryScale() {
        // 256 px: four pixels (4 m) per cell, so pixel x is in cell x / 4; row 0 of the image is the northernmost cell row (63).
        for (int x = 0; x < 256; ++x) Assert.That(ParcelBitmap.CellColumn(x, 256), Is.EqualTo(x / 4));
        for (int row = 0; row < 256; ++row) Assert.That(ParcelBitmap.CellRow(row, 256), Is.EqualTo(63 - row / 4));
        // The smallest scale: two pixels, whose centres are 64 m and 192 m in, are in cells 16 and 48 (the south row is cell row 16 for pixel row 1).
        Assert.That(new[] { ParcelBitmap.CellColumn(0, 2), ParcelBitmap.CellColumn(1, 2) }, Is.EqualTo(new[] { 16, 48 }));
        Assert.That(new[] { ParcelBitmap.CellRow(0, 2), ParcelBitmap.CellRow(1, 2) }, Is.EqualTo(new[] { 48, 16 }));
        // Other scales, including ones that do not divide 256, stay inside the table, never decrease eastwards, and cover it end to end.
        foreach (int width in new[] { 2, 3, 7, 64, 100, 128, 257, 512, 1000, 4096 }) {
            int previous = -1;
            for (int x = 0; x < width; ++x) {
                int cell = ParcelBitmap.CellColumn(x, width);
                Assert.That(cell, Is.InRange(0, 63), $"width {width} x {x}");
                Assert.That(cell, Is.GreaterThanOrEqualTo(previous));
                previous = cell;
                // Rows are the mirror image of columns: the image's row r holds the cell row of its mirrored column.
                Assert.That(ParcelBitmap.CellRow(x, width), Is.EqualTo(ParcelBitmap.CellColumn(width - 1 - x, width)));
            }
            if (width < 64) continue; // Fewer pixels than cells: the end pixels' centres are not in the end cells.
            Assert.That(ParcelBitmap.CellColumn(0, width), Is.EqualTo(0));
            Assert.That(ParcelBitmap.CellColumn(width - 1, width), Is.EqualTo(63));
        }
        // A pixel centre exactly on a cell edge (512 px: pixel 15's centre is at 4.0 m) goes to the cell to the east / north.
        Assert.That(ParcelBitmap.CellColumn(15, 512), Is.EqualTo(1));
        Assert.That(ParcelBitmap.CellRow(512 - 1 - 15, 512), Is.EqualTo(1));
    }

    [Test]
    public void NoParcelsOrOnlyParcelsThatLookLikeTheRegionIsAUniformField() {
        var warnings = new List<string>();
        Assert.That(EnvironmentField.Build(Night, Array.Empty<ParcelClaim>(), warnings.Add).IsUniform);
        Assert.That(EnvironmentField.Build(Night, null, warnings.Add).IsUniform);
        // A parcel whose frame equals the region's by value, even if it is another object, adds no frame.
        var twin = TestFrames.PitchBlack();
        var field = EnvironmentField.Build(Night, new[] { Claim(1, null, twin), Claim(2, Bitmap((x, _) => x < 8), Night) }, warnings.Add);
        Assert.That(field.IsUniform);
        Assert.That(field.Frames, Has.Count.EqualTo(1));
        Assert.That(warnings.Single(), Does.Contain("512 cell(s)"), "the whole-region parcel and the west strip claim the strip twice; that is all that is said");
    }

    [Test]
    public void FourQuadrantParcelsGetTheirOwnFramesAndTheRestUsesTheRegion() {
        var west = Bitmap((x, _) => x < 32); // Not used as a claim: quadrants only.
        var sw = Bitmap((x, y) => x < 32 && y < 32); var se = Bitmap((x, y) => x >= 32 && y < 32); var nw = Bitmap((x, y) => x < 32 && y >= 32);
        var ne = Bitmap((x, y) => x >= 32 && y >= 32);
        var field = EnvironmentField.Build(EnvironmentFrame.Default, new[] { Claim(1, sw, Night), Claim(2, se, Dusk), Claim(3, nw, Fog), Claim(4, ne, EnvironmentFrame.Default) }, null);
        Assert.That(field.IsUniform, Is.False);
        // The NE parcel equals the region (the default), so it is frame 0; the others follow in parcel id order.
        Assert.That(field.Frames, Has.Count.EqualTo(4));
        Assert.That(field.FrameOfCell(0, 0), Is.EqualTo(1)); Assert.That(field.FrameOfCell(31, 31), Is.EqualTo(1));
        Assert.That(field.FrameOfCell(32, 0), Is.EqualTo(2)); Assert.That(field.FrameOfCell(63, 31), Is.EqualTo(2));
        Assert.That(field.FrameOfCell(0, 32), Is.EqualTo(3)); Assert.That(field.FrameOfCell(31, 63), Is.EqualTo(3));
        Assert.That(field.FrameOfCell(32, 32), Is.EqualTo(0)); Assert.That(field.FrameOfCell(63, 63), Is.EqualTo(0));
        Assert.That(west.Length, Is.EqualTo(512));
    }

    [Test]
    public void AThinStripeOfOneCellIsKept() {
        var stripe = Bitmap((x, y) => y == 20);       // One cell (4 m) tall across the whole width.
        var field = EnvironmentField.Build(EnvironmentFrame.Default, new[] { Claim(7, stripe, Night) }, null);
        Assert.That(field.FrameOfCell(0, 20), Is.EqualTo(1)); Assert.That(field.FrameOfCell(63, 20), Is.EqualTo(1));
        Assert.That(field.FrameOfCell(0, 19), Is.Zero); Assert.That(field.FrameOfCell(0, 21), Is.Zero);
        int cells = Enumerable.Range(0, 64).SelectMany(y => Enumerable.Range(0, 64).Select(x => field.FrameOfCell(x, y))).Count(f => f == 1);
        Assert.That(cells, Is.EqualTo(64));
    }

    [Test]
    public void ANullBitmapIsTheWholeRegionAndTheLowestIdWinsOverlapsInAnyOrder() {
        var warnings = new List<string>();
        var left = Bitmap((x, _) => x < 40); var right = Bitmap((x, _) => x >= 24);   // Overlap: columns 24..39 = 16 columns x 64 rows = 1024 cells.
        var forward = EnvironmentField.Build(EnvironmentFrame.Default, new[] { Claim(1, left, Night), Claim(2, right, Dusk) }, warnings.Add);
        var reversed = EnvironmentField.Build(EnvironmentFrame.Default, new[] { Claim(2, right, Dusk), Claim(1, left, Night) }, warnings.Add);
        foreach (var field in new[] { forward, reversed }) {
            Assert.That(field.FrameOfCell(30, 10), Is.EqualTo(1), "the contested cells go to the lowest id");
            Assert.That(field.FrameOfCell(39, 63), Is.EqualTo(1));
            Assert.That(field.FrameOfCell(40, 63), Is.EqualTo(2));
            Assert.That(field.FrameOfCell(5, 5), Is.EqualTo(1));
        }
        Assert.That(warnings, Has.Count.EqualTo(2));
        Assert.That(warnings[0], Does.Contain("1024").And.Contain("more than once"));
        // A NULL bitmap claims the whole region: with the lowest id it takes everything, so the higher ids own nothing and are never resolved.
        bool resolved = false;
        var all = EnvironmentField.Build(EnvironmentFrame.Default, new[] {
            Claim(1, null, Night), new ParcelClaim(Id(2), right, () => { resolved = true; return Dusk; }) }, null);
        Assert.That(all.Frames, Has.Count.EqualTo(2));
        Assert.That(all.FrameOfCell(63, 63), Is.EqualTo(1)); Assert.That(all.FrameOfCell(0, 0), Is.EqualTo(1));
        Assert.That(resolved, Is.False);
    }

    [Test]
    public void ABitmapOfTheWrongLengthClaimsNothing() {
        var field = EnvironmentField.Build(EnvironmentFrame.Default, new[] { Claim(1, new byte[511], Night), Claim(2, new byte[513], Dusk), Claim(3, Array.Empty<byte>(), Fog) }, null);
        Assert.That(field.IsUniform);
    }

    [Test]
    public void FramesAreDeduplicatedByValueAndCappedWithOneWarning() {
        var warnings = new List<string>();
        // Two parcels with equal frames share a table entry.
        var same = EnvironmentField.Build(EnvironmentFrame.Default, new[] { Claim(1, Bitmap((x, _) => x < 8), Night), Claim(2, Bitmap((x, _) => x >= 56), TestFrames.PitchBlack()) }, warnings.Add);
        Assert.That(same.Frames, Has.Count.EqualTo(2));
        Assert.That(same.FrameOfCell(0, 0), Is.EqualTo(1)); Assert.That(same.FrameOfCell(63, 0), Is.EqualTo(1));

        // 40 parcels, one column each, every one with a distinct sun: only EnvironmentField.MaxFrames frames fit; the rest show the region's.
        var claims = Enumerable.Range(0, 40).Select(i => Claim(i + 1, Bitmap((x, _) => x == i),
            TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(10 + i, 0) }))).ToArray();
        var capped = EnvironmentField.Build(EnvironmentFrame.Default, claims, warnings.Add);
        Assert.That(capped.Frames, Has.Count.EqualTo(EnvironmentField.MaxFrames));
        Assert.That(capped.FrameOfCell(0, 5), Is.EqualTo(1));
        Assert.That(capped.FrameOfCell(EnvironmentField.MaxFrames - 2, 5), Is.EqualTo(EnvironmentField.MaxFrames - 1));
        Assert.That(capped.FrameOfCell(EnvironmentField.MaxFrames - 1, 5), Is.Zero, "past the cap: the region's frame");
        Assert.That(capped.FrameOfCell(39, 5), Is.Zero);
        Assert.That(warnings.Count(w => w.Contains("more distinct environments")), Is.EqualTo(1));
        Assert.That(warnings.Single(w => w.Contains("more distinct environments")), Does.Contain("9 parcel(s)"));
    }

    [Test]
    public void ParcelsThatOwnNoCellAreNeverResolvedAndDoNotUseTableSlots() {
        int resolved = 0;
        ParcelClaim Lazy(int n, byte[] bitmap, EnvironmentFrame frame) => new(Id(n), bitmap, () => { ++resolved; return frame; });
        var claims = Enumerable.Range(0, 200).Select(i => Lazy(i + 1, i < 2 ? Bitmap((x, _) => x == i) : Bitmap((x, _) => x < 2), Night)).ToArray();
        var field = EnvironmentField.Build(EnvironmentFrame.Default, claims, null);
        Assert.That(resolved, Is.EqualTo(2), "parcel 1 and 2 own columns 0 and 1; the other 198 own nothing");
        Assert.That(field.Frames, Has.Count.EqualTo(2));
    }

    [Test]
    public void ShadowSweepsAreSharedByDirectionAndCapped() {
        var warnings = new List<string>();
        // The same direction in two frames (different haze) is one sweep; a different direction is another; a night with no body up is none.
        var east = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(20, 0) });
        var eastFoggy = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(20, 0), HazeDensity = 2.5 });
        var west = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(20, 180) });
        var field = EnvironmentField.Build(EnvironmentFrame.Default, new[] {
            Claim(1, Bitmap((x, _) => x < 16), east), Claim(2, Bitmap((x, _) => x is >= 16 and < 32), eastFoggy),
            Claim(3, Bitmap((x, _) => x is >= 32 and < 48), west), Claim(4, Bitmap((x, _) => x >= 48), Night) }, warnings.Add);
        Assert.That(field.ShadowDirections, Has.Count.EqualTo(3));
        Assert.That(field.ShadowGroupOf(0), Is.EqualTo(0), "the default frame casts in its own direction (ADR 0043)");
        Assert.That(field.ShadowGroupOf(1), Is.EqualTo(field.ShadowGroupOf(2)));
        Assert.That(field.ShadowGroupOf(1), Is.Not.EqualTo(field.ShadowGroupOf(0)));
        Assert.That(field.ShadowGroupOf(3), Is.Not.EqualTo(field.ShadowGroupOf(1)));
        Assert.That(field.ShadowGroupOf(4), Is.EqualTo(-1), "a night with nothing lit casts none");
        Assert.That(warnings, Is.Empty);

        // Six distinct directions beside the region's own: the first four frames, in table order (the default region frame first), get sweeps;
        // the rest are lit but do not cast, with one warning.
        var many = Enumerable.Range(0, 6).Select(i => Claim(i + 1, Bitmap((x, _) => x / 10 == i),
            TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(20, i * 50) }))).ToArray();
        var capped = EnvironmentField.Build(EnvironmentFrame.Default, many, warnings.Add);
        Assert.That(capped.ShadowDirections, Has.Count.EqualTo(EnvironmentField.MaxShadowDirections));
        Assert.That(Enumerable.Range(1, 6).Select(capped.ShadowGroupOf), Is.EqualTo(new[] { 1, 2, 3, -1, -1, -1 }));
        Assert.That(capped.ShadowGroupOf(0), Is.EqualTo(0));
        Assert.That(warnings.Single(), Does.Contain("3 environment(s)").And.Contain("without cast shadows"));
    }

    [Test]
    public void TheResultDoesNotDependOnTheOrderClaimsArrive() {
        var claims = new[] {
            Claim(5, Bitmap((x, y) => x < 40 && y < 40), Night), Claim(2, Bitmap((x, y) => x >= 20 && y >= 20), Dusk),
            Claim(9, Bitmap((x, y) => (x + y) % 3 == 0), Fog), Claim(1, Bitmap((x, y) => y == 63), Night),
        };
        var expected = Cells(EnvironmentField.Build(EnvironmentFrame.Default, claims, null));
        var random = new Random(4);
        for (int i = 0; i < 20; ++i)
            Assert.That(Cells(EnvironmentField.Build(EnvironmentFrame.Default, claims.OrderBy(_ => random.Next()).ToArray(), null)), Is.EqualTo(expected));
    }

    private static int[] Cells(EnvironmentField field) => Enumerable.Range(0, 4096).Select(i => field.FrameOfCell(i % 64, i / 64)).ToArray();
}
