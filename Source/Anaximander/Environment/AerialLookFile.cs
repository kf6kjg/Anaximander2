using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Anaximander.Eep;

/// <summary>
/// One region's entry of the 3D look file: its lowest terrain and water height codes (<c>round(256 * h)</c>; with each look's
/// reach they bound the region's fog boxes), the looks of its environment field's
/// frames (<see cref="AerialLook"/>, deduplicated) and the 64 x 64 map of its 4 m cells, each naming one of those looks. Row-major from the
/// south row, west to east, as <see cref="ParcelBitmap"/> and <see cref="EnvironmentField.FrameOfCell"/>. Immutable.
/// </summary>
internal sealed class AerialRegion {
    internal int X { get; }
    internal int Y { get; }
    internal int Water { get; }
    /// <summary>The region's lowest terrain, the floor of its fog boxes.</summary>
    internal int Floor { get; }
    internal IReadOnlyList<AerialLook> Looks { get; }
    private readonly byte[] _cells;

    internal AerialRegion(int x, int y, int floor, int water, IReadOnlyList<AerialLook> looks, byte[] cells) {
        if (cells == null || cells.Length != ParcelBitmap.CellCount) throw new ArgumentException("A region has 4096 cells.", nameof(cells));
        if (looks == null || looks.Count == 0 || looks.Count > 256 || cells.Any(c => c >= looks.Count)) throw new ArgumentException("Cells name the looks.", nameof(looks));
        X = x; Y = y; Floor = floor; Water = water; Looks = looks; _cells = (byte[])cells.Clone();
    }

    /// <summary>The look of cell (<paramref name="x"/>, <paramref name="y"/>), cell 0 at the south-west corner.</summary>
    internal AerialLook LookOfCell(int x, int y) => Looks[_cells[y * ParcelBitmap.CellsPerSide + x]];

    /// <summary>The look most of the region's cells name (the lowest index on a tie): its water's side panes take their colour from it (ADR
    /// 0068).</summary>
    internal AerialLook CommonLook() {
        var counts = new int[Looks.Count];
        foreach (byte c in _cells) ++counts[c];
        int best = 0;
        for (int i = 1; i < counts.Length; ++i) if (counts[i] > counts[best]) best = i;
        return Looks[best];
    }

    /// <summary>The region's entry from its resolved field (null: environments disabled, no entry), its lowest terrain and its water height.</summary>
    internal static AerialRegion From(int x, int y, EnvironmentField field, double floorHeight, double waterHeight, LookSalt salt) {
        if (field == null) return null;
        ArgumentNullException.ThrowIfNull(salt);
        var looks = new List<AerialLook>();
        var frameLook = new int[field.Frames.Count];
        for (int i = 0; i < field.Frames.Count; ++i) {
            var look = AerialLook.Derive(field.Frames[i], salt);
            int index = looks.IndexOf(look);
            if (index < 0) { index = looks.Count; looks.Add(look); }
            frameLook[i] = index;
        }
        var cells = new byte[ParcelBitmap.CellCount];
        for (int cy = 0; cy < ParcelBitmap.CellsPerSide; ++cy)
            for (int cx = 0; cx < ParcelBitmap.CellsPerSide; ++cx) cells[cy * ParcelBitmap.CellsPerSide + cx] = (byte)frameLook[field.FrameOfCell(cx, cy)];
        return new AerialRegion(x, y, WaterCode(floorHeight), WaterCode(waterHeight), looks, cells);
    }

    internal static int WaterCode(double height) =>
        (int)Math.Clamp(Math.Round(height * 256, MidpointRounding.AwayFromZero), -AerialLookFile.WaterLimit, AerialLookFile.WaterLimit);

    /// <summary>The same region at another place (tests) or the same content: equal looks and cells.</summary>
    internal bool SameContent(AerialRegion other) =>
        other != null && X == other.X && Y == other.Y && Floor == other.Floor && Water == other.Water && Enumerable.Range(0, ParcelBitmap.CellCount)
            .All(i => Looks[_cells[i]].Equals(other.Looks[other._cells[i]]));
}

/// <summary>
/// The 3D look file: <c>3d/environment-&lt;hash16&gt;.json</c>, compact JSON of integers only, written by one writer in one key
/// order, so the same content is the same bytes. Schema 4 is the contract of ADR 0064 with the water values of ADR 0068 (schema 3 had the same shape): <c>format</c>,
/// <c>version</c>, <c>void</c>, <c>sky</c>, <c>looks</c> (each with its <c>water</c>, <see cref="WaterLook"/>) and <c>regions</c>, nothing else. The
/// reader accepts exactly that shape.
/// </summary>
internal static class AerialLookFile {
    internal const string Format = "anaximander-aerial";
    /// <summary>2: fog boxes, so each region gains its floor and the file loses the path cap. 3 (ADR 0068): each look
    /// carries its derived water values. 4 (ADR 0069): the same shape, but each value's jitter is keyed on its own quantized code under a private salt, so
    /// a file of schema 3 (jitter keyed on the whole look) is never taken for a current one.</summary>
    internal const int Version = 4;
    /// <summary>Water heights are coded within +-1 million metres (the region row allows less).</summary>
    internal const int WaterLimit = 256 * 1000000;
    internal const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>The file's bytes for these regions (any order) under the grid default <paramref name="grid"/>.</summary>
    internal static byte[] Write(IEnumerable<AerialRegion> regions, EnvironmentFrame grid, LookSalt salt) {
        var sorted = regions.OrderBy(r => r.Y).ThenBy(r => r.X).ToList();
        var looks = new List<AerialLook> { AerialLook.Derive(grid, salt) };
        var indexes = new Dictionary<AerialLook, int> { [looks[0]] = 0 };
        int IndexOf(AerialLook look) {
            if (!indexes.TryGetValue(look, out int index)) { index = looks.Count; looks.Add(look); indexes[look] = index; }
            return index;
        }
        var cells = new List<List<int>>();
        foreach (var region in sorted) {
            var runs = new List<int>();
            for (int cy = 0; cy < ParcelBitmap.CellsPerSide; ++cy)
                for (int cx = 0; cx < ParcelBitmap.CellsPerSide; ++cx) {
                    int look = IndexOf(region.LookOfCell(cx, cy));
                    if (runs.Count > 0 && runs[^2] == look) runs[^1]++;
                    else { runs.Add(look); runs.Add(1); }
                }
            cells.Add(runs);
        }
        var sky = AerialSky.Table(grid, salt);
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false })) {
            w.WriteStartObject();
            w.WriteString("format", Format);
            w.WriteNumber("version", Version);
            w.WriteNumber("void", 0);
            w.WriteStartArray("sky"); foreach (byte b in sky) w.WriteNumberValue(b); w.WriteEndArray();
            w.WriteStartArray("looks");
            foreach (var look in looks) {
                w.WriteStartObject();
                Ints(w, "ext", look.Ext); Ints(w, "scatter", look.Scatter); w.WriteNumber("reach", look.Reach); Ints(w, "light", look.Light);
                Ints(w, "tone", look.Tone); w.WriteNumber("hdr", look.Hdr);
                var water = look.Water ?? throw new InvalidOperationException("A shipped look carries its water values.");
                w.WriteStartObject("water");
                Ints(w, "fog", water.Fog); w.WriteNumber("thick", water.Thick); Ints(w, "reflect", water.Reflect); Ints(w, "lean", water.Lean);
                Ints(w, "sun", water.Sun); Ints(w, "glint", water.Glint);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("regions");
            for (int i = 0; i < sorted.Count; ++i) {
                w.WriteStartObject();
                w.WriteNumber("x", sorted[i].X); w.WriteNumber("y", sorted[i].Y); w.WriteNumber("floor", sorted[i].Floor);
                w.WriteNumber("water", sorted[i].Water);
                Ints(w, "cells", cells[i]);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static void Ints(Utf8JsonWriter w, string name, IEnumerable<int> values) {
        w.WriteStartArray(name);
        foreach (int v in values) w.WriteNumberValue(v);
        w.WriteEndArray();
    }

    /// <summary>The regions of a file this writer wrote; <see cref="InvalidDataException"/> for anything else.</summary>
    internal static List<AerialRegion> Read(ReadOnlySpan<byte> bytes) {
        try {
            using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            Keys(root, "format", "version", "void", "sky", "looks", "regions");
            if (root.GetProperty("format").GetString() != Format || Int(root.GetProperty("version")) != Version || Int(root.GetProperty("void")) != 0)
                throw new InvalidDataException("Not a schema 4 look file.");
            if (Ints(root.GetProperty("sky")).Length != AerialSky.Rows * AerialSky.Columns * 3) throw new InvalidDataException("Bad sky table.");
            var looks = new List<AerialLook>();
            foreach (var look in root.GetProperty("looks").EnumerateArray()) {
                Keys(look, "ext", "scatter", "reach", "light", "tone", "hdr", "water");
                var water = look.GetProperty("water");
                Keys(water, "fog", "thick", "reflect", "lean", "sun", "glint");
                looks.Add(AerialLook.FromCodes(Ints(look.GetProperty("ext")), Ints(look.GetProperty("scatter")), Int(look.GetProperty("reach")),
                    Ints(look.GetProperty("light")), Ints(look.GetProperty("tone")), Int(look.GetProperty("hdr")),
                    WaterLook.FromCodes(Ints(water.GetProperty("fog")), Int(water.GetProperty("thick")), Ints(water.GetProperty("reflect")),
                        Ints(water.GetProperty("lean")), Ints(water.GetProperty("sun")), Ints(water.GetProperty("glint")))));
            }
            if (looks.Count == 0) throw new InvalidDataException("No looks.");
            var regions = new List<AerialRegion>();
            foreach (var region in root.GetProperty("regions").EnumerateArray()) {
                Keys(region, "x", "y", "floor", "water", "cells");
                var runs = Ints(region.GetProperty("cells"));
                if (runs.Length % 2 != 0) throw new InvalidDataException("Bad cell runs.");
                var global = new int[ParcelBitmap.CellCount];
                int at = 0;
                for (int i = 0; i < runs.Length; i += 2) {
                    if (runs[i] < 0 || runs[i] >= looks.Count || runs[i + 1] <= 0 || at + runs[i + 1] > global.Length) throw new InvalidDataException("Bad cell runs.");
                    Array.Fill(global, runs[i], at, runs[i + 1]);
                    at += runs[i + 1];
                }
                if (at != global.Length) throw new InvalidDataException("Bad cell runs.");
                var used = global.Distinct().ToList();
                if (used.Count > 256) throw new InvalidDataException("Too many looks in a region.");
                var cells = global.Select(g => (byte)used.IndexOf(g)).ToArray();
                int floor = Int(region.GetProperty("floor")), water = Int(region.GetProperty("water"));
                if (Math.Abs((long)water) > WaterLimit || Math.Abs((long)floor) > WaterLimit) throw new InvalidDataException("Bad height.");
                regions.Add(new AerialRegion(Int(region.GetProperty("x")), Int(region.GetProperty("y")), floor, water, used.Select(g => looks[g]).ToList(), cells));
            }
            return regions;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException) {
            throw new InvalidDataException("Not an Anaximander look file.", e);
        }
    }

    private static void Keys(JsonElement element, params string[] names) {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected an object.");
        var found = element.EnumerateObject().Select(p => p.Name).ToList();
        if (found.Count != names.Length || !found.SequenceEqual(names)) throw new InvalidDataException("Unexpected keys.");
    }

    private static int Int(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value) ? value : throw new InvalidDataException("Expected an integer.");

    private static int[] Ints(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray().Select(Int).ToArray() : throw new InvalidDataException("Expected an array.");
}
