using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using Anaximander.Geometry;
using Anaximander.Plants;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;

namespace Anaximander.Reuse;

/// <summary>
/// Roughly what lies where in a region (ADR 0100): <see cref="Features"/> sums for each of 16 x 16 cells of 16 m. The sums move as much as the scene does, so the distance
/// between two sketches says how large a change was and where. It never says that nothing changed: two edits can cancel out, which is what the digests are for.
/// </summary>
/// <remarks>
/// Each object adds its footprint, the area its box covers seen from above, spread evenly over the footprint's bounds. Beside the area itself go that area times where its middle
/// lies in the cell, times the cosine and sine of its top's height at two wavelengths, and times three unit vectors that a hash of its shape and surface turns. So an object that moves,
/// rises, is replaced or is repainted counts by the area it covers, however tall it is.
/// </remarks>
internal sealed class ChangeSketch {
    internal const int Side = 16, Features = 15, Length = Side * Side * Features;
    internal const double CellMetres = 256d / Side;
    private const double CellArea = CellMetres * CellMetres;
    // Of the features: area 0, its middle's place 1 and 2, height 3 to 6, look 7 to 12, ground 13, light 14.
    private const int Place = 1, Height = 3, Look = 7, Ground = 13, Light = 14;
    /// <summary>The metres of ground height that count as a full change.</summary>
    internal const double GroundScale = 2;
    /// <summary>Two wavelengths, so that no plausible rise brings both back to where they were.</summary>
    private const double ShortWave = 16, LongWave = 43;

    private readonly float[] _values;
    internal ChangeSketch() : this(new float[Length]) { }
    internal ChangeSketch(float[] values) => _values = values.Length == Length ? values : throw new ArgumentException($"A sketch has {Length} numbers.", nameof(values));
    internal ReadOnlySpan<float> Values => _values;

    /// <summary>How much two sketches differ, 0 to 1: each cell's largest difference, at most 1, averaged over the cells.</summary>
    internal double Distance(ChangeSketch other) {
        double total = 0;
        for (int cell = 0; cell < Side * Side; ++cell) {
            double largest = 0;
            for (int f = 0; f < Features; ++f) {
                double difference = Math.Abs((double)_values[cell * Features + f] - other._values[cell * Features + f]);
                if (!(difference <= 1)) difference = 1; // not a number counts as a full change
                largest = Math.Max(largest, difference);
            }
            total += largest;
        }
        return total / (Side * Side);
    }

    internal void AddGround(Func<double, double, double> height, double water) {
        for (int cy = 0; cy < Side; ++cy)
            for (int cx = 0; cx < Side; ++cx) {
                double sum = 0;
                for (int y = 0; y < 16; ++y) for (int x = 0; x < 16; ++x) sum += height(cx * 16 + x, cy * 16 + y) + water;
                _values[(cy * Side + cx) * Features + Ground] += (float)(sum / 256 / GroundScale);
            }
    }

    /// <summary>Adds a prim where the map draws it; one that is not placed adds nothing.</summary>
    internal void AddPrim(Prim prim) {
        if (!OBBRenderer.TryPlace(prim, out var at, out var turn)) return;
        double halfX, halfY, area, top;
        double midX = at.X, midY = at.Y;
        if (prim.Pose is AnimeshPose { Omitted: false } pose) {
            midX = (pose.Min.X + pose.Max.X) / 2; midY = (pose.Min.Y + pose.Max.Y) / 2;
            halfX = (pose.Max.X - pose.Min.X) / 2; halfY = (pose.Max.Y - pose.Min.Y) / 2;
            area = 4 * halfX * halfY; top = pose.Max.Z;
        }
        else {
            var size = SizeOf(prim);
            var x = Vector3.UnitX * turn * size.X; var y = Vector3.UnitY * turn * size.Y; var z = Vector3.UnitZ * turn * size.Z;
            halfX = (Math.Abs(x.X) + Math.Abs(y.X) + Math.Abs(z.X)) / 2; halfY = (Math.Abs(x.Y) + Math.Abs(y.Y) + Math.Abs(z.Y)) / 2;
            area = Math.Abs((double)x.X * y.Y - (double)x.Y * y.X) + Math.Abs((double)y.X * z.Y - (double)y.Y * z.X) + Math.Abs((double)z.X * x.Y - (double)z.Y * x.X);
            top = at.Z + (Math.Abs(x.Z) + Math.Abs(y.Z) + Math.Abs(z.Z)) / 2;
        }
        if (!double.IsFinite(area) || !double.IsFinite(top) || !double.IsFinite(midX) || !double.IsFinite(midY) || !(area > 0)) return;
        Span<double> each = stackalloc double[Features];
        each[0] = 1;
        each[Height] = Math.Cos(top * Math.Tau / ShortWave); each[Height + 1] = Math.Sin(top * Math.Tau / ShortWave);
        each[Height + 2] = Math.Cos(top * Math.Tau / LongWave); each[Height + 3] = Math.Sin(top * Math.Tau / LongWave);
        LookOf(prim, each[Look..(Look + 6)]);
        Spread(midX - halfX, midX + halfX, midY - halfY, midY + halfY, area, each);
    }

    /// <summary>A plant is drawn at its species' size, not its prim's.</summary>
    private static Vector3 SizeOf(Prim prim) {
        if (prim.IsTree) return TreeTemplateBuilder.GetBounds(LindenPlantTable.ResolveTree(prim.State ?? 0).Species) is { } bounds
            && PlantPlacement.Radius(prim.Scale) is > 0 and var radius ? PlantPlacement.RenderedSize(bounds, radius) : prim.Scale;
        return prim.IsPlant ? GrassPlacement.RenderedSize(LindenPlantTable.ResolveGrass(prim.State ?? 0), prim.Scale) : prim.Scale;
    }

    /// <summary>Adds what a light reaches, by its strength.</summary>
    internal void AddLight(double x, double y, double radius, double strength) {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !(radius > 0) || !(strength > 0)) return;
        radius = Math.Min(radius, 64);
        Span<double> each = stackalloc double[Features];
        each[Light] = Math.Min(strength, 1);
        Spread(x - radius, x + radius, y - radius, y + radius, Math.PI * radius * radius, each);
    }

    private void Spread(double west, double east, double south, double north, double area, ReadOnlySpan<double> each) {
        double width = Math.Max(east - west, 1e-3), depth = Math.Max(north - south, 1e-3), density = area / (width * depth);
        int first = Cell(west), last = Cell(east), low = Cell(south), high = Cell(north);
        for (int cy = low; cy <= high; ++cy)
            for (int cx = first; cx <= last; ++cx) {
                double cellWest = cx * CellMetres, cellSouth = cy * CellMetres;
                double x0 = Math.Max(west, cellWest), x1 = Math.Min(west + width, cellWest + CellMetres), y0 = Math.Max(south, cellSouth), y1 = Math.Min(south + depth, cellSouth + CellMetres);
                if (x1 <= x0 || y1 <= y0) continue;
                double share = density * (x1 - x0) * (y1 - y0) / CellArea;
                int at = (cy * Side + cx) * Features;
                for (int f = 0; f < Features; ++f) _values[at + f] += (float)(share * each[f]);
                if (each[0] == 0) continue;
                _values[at + Place] += (float)(share * ((x0 + x1) / 2 - cellWest) / CellMetres);
                _values[at + Place + 1] += (float)(share * ((y0 + y1) / 2 - cellSouth) / CellMetres);
            }
        static int Cell(double metres) => (int)Math.Clamp(Math.Floor(metres / CellMetres), 0, Side - 1);
    }

    // Three directions of length one half from a hash of what the prim looks like, whatever its place and size: another look is about as far off as another object.
    private static void LookOf(Prim prim, Span<double> directions) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var w = new StructureInputKey.Writer(hash);
        w.Int(prim.PCode ?? -1); w.Int(prim.State ?? -1);
        StructureInputKey.WriteShape(w, prim.Shape);
        w.Bytes(prim.Texture); w.Bytes(WithoutLight(prim.ExtraParams)); w.Bytes(prim.Materials);
        Span<byte> bytes = stackalloc byte[32];
        hash.GetHashAndReset(bytes);
        for (int i = 0; i < 3; ++i) {
            double angle = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i * 4)..]) * (Math.Tau / 4294967296d);
            directions[i * 2] = Math.Cos(angle) / 2; directions[i * 2 + 1] = Math.Sin(angle) / 2;
        }
    }

    /// <summary>
    /// Extra parameters without the light and light image entries, so that switching a lamp does not repaint the lamp in a sketch. A blob whose framing is broken is returned as
    /// it is.
    /// </summary>
    internal static byte[] WithoutLight(byte[] blob) {
        if (blob == null || blob.Length < 1) return blob;
        var kept = new List<byte>(blob.Length);
        int at = 1;
        for (int i = 0; i < blob[0]; ++i) {
            if (blob.Length - at < 6) return blob;
            ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(at));
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(at + 2));
            if (length > blob.Length - at - 6) return blob;
            int size = 6 + (int)length;
            if (kind is not (ExtraParams.LightKind or ExtraParams.LightImageKind)) kept.AddRange(blob.AsSpan(at, size));
            at += size;
        }
        return kept.ToArray();
    }
}
