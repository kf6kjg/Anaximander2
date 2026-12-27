using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Anaximander.Eep;
using Anaximander.Geometry;
using Anaximander.Tiles3D.Plants;
using Anaximander.Tiles3D.Structures;
using DataReader;

namespace Anaximander.Reuse;

/// <summary>
/// What a region's tiles were or would be drawn from (ADR 0100): three digests, which together cover every input, and two sketches, which say how large a difference is.
/// </summary>
/// <param name="Look">What can change every pixel: the code, the settings, the environment and the terrain's textures and materials.</param>
/// <param name="Main">Everything else but what a script can change; of the region's own scripted prims, which ones there are.</param>
/// <param name="Scripted">What a script can change: the state of the scripted prims and lights.</param>
internal sealed record RegionState(byte[] Look, byte[] Main, byte[] Scripted, ChangeSketch MainSketch, ChangeSketch ScriptedSketch) {
    /// <summary>The version of what the digests and sketches hold; a record of another version is not read.</summary>
    internal const int Version = 1;

    /// <summary>
    /// How far past the region's square its bakes read at most, over every voxel an automatic bake may be made coarser to or a cell size may ask for: a neighbour's prims past it
    /// change neither the 2D tile, which draws nothing outside the square, nor the 3D one.
    /// </summary>
    internal static readonly double Margin = Enumerable.Range(0, StructureBake.MaxRegionCoarsening + 1)
        .Max(level => Math.Max(StructureLimits.Production.ReadMarginFor(StructureBake.RegionVoxel * (1 << level)), StructureLimits.Unlimited.ReadMarginFor(StructureBake.RegionVoxel * (1 << level))));

    /// <param name="common">What every region of this run shares: code, settings, the look salt's fingerprint (<see cref="Common"/>).</param>
    /// <param name="neighbours">The region's neighbour mask (<see cref="StructureBake.NeighbourMask"/>).</param>
    internal static RegionState Of(Guid region, int x, int y, int neighbours, RegionRows rows, byte[] common, CancellationToken cancellationToken) {
        var terrain = rows.Terrain;
        byte[] look = Digest("look", w => {
            w.Bytes(common);
            WriteField(w, rows.Environment);
            w.Guid(terrain.TerrainTexture1); w.Guid(terrain.TerrainTexture2); w.Guid(terrain.TerrainTexture3); w.Guid(terrain.TerrainTexture4);
            foreach (double e in (ReadOnlySpan<double>)[terrain.ElevationNWLow, terrain.ElevationNWHigh, terrain.ElevationNELow, terrain.ElevationNEHigh,
                terrain.ElevationSWLow, terrain.ElevationSWHigh, terrain.ElevationSELow, terrain.ElevationSEHigh])
                w.Double(e);
            w.Int(rows.TerrainMaterials == null ? 0 : 1);
            rows.TerrainMaterials?.WriteKey(w);
        });

        double maxPrimHeight = StructureBake.MaxPrimHeight(terrain);
        // The prims either pass may draw: near the region or its own, then the plants wherever they stand, since those of the neighbours share the budgets.
        var prims = StructureBake.Inputs(rows.Prims, maxPrimHeight, whole: region, hood: null, margin: Margin);
        prims.AddRange(RegionPlants.Inputs(rows.Prims, maxPrimHeight));
        // An object that is posed outside the region altogether (ADR 0092) is in neither list, but beside a void the 3D tile holds the region's own objects wherever they are.
        prims.AddRange(rows.Prims.Where(prim => prim.RegionId == region && ReferenceEquals(prim.Pose, AnimeshPose.Elsewhere)).Except(prims));
        bool Scripts(Guid linkset) => rows.Scripted.Linksets.Contains(linkset);

        var mainSketch = new ChangeSketch();
        var scriptedSketch = new ChangeSketch();
        mainSketch.AddGround(terrain.GetBlendedHeight, terrain.WaterHeight);
        foreach (var prim in prims) {
            cancellationToken.ThrowIfCancellationRequested();
            (Scripts(prim.LinksetId) ? scriptedSketch : mainSketch).AddPrim(prim);
        }
        // Scripted lights are in no sketch: a street lamp at dusk is no reason to draw.
        foreach (var light in rows.Lights ?? [])
            if (!Scripts(light.LinksetId) && ExtraParams.TryReadLight(light.ExtraParams, out var values, out _)) {
                var at = light.ComputeWorldPosition();
                mainSketch.AddLight(at.X, at.Y, values.Radius, values.Intensity);
            }

        byte[] main = Digest("main", w => {
            w.Guid(region); w.Int(x); w.Int(y); w.Int(neighbours);
            WriteGround(w, terrain, cancellationToken);
            w.Int(rows.Adjacent?.Count ?? -1);
            if (rows.Adjacent != null) Neighbourhood.Of(region, terrain, rows.Adjacent).WriteKey(w);
            WritePrims(w, region, prims.Where(prim => !Scripts(prim.LinksetId)), cancellationToken);
            WriteLights(w, rows.Lights, light => !Scripts(light.LinksetId));
            w.Text("scripted"); w.Int(rows.Scripted.OwnPrims.Count);
            foreach (var id in rows.Scripted.OwnPrims) w.Guid(id);
            // Not which of the neighbours' reach over the border: a chairlift that comes and goes there would draw this region each time. Those count by what they change.
        });
        byte[] scripted = Digest("scripted", w => {
            WritePrims(w, region, prims.Where(prim => Scripts(prim.LinksetId)), cancellationToken);
            WriteLights(w, rows.Lights, light => Scripts(light.LinksetId));
        });
        return new RegionState(look, main, scripted, mainSketch, scriptedSketch);
    }

    /// <summary>The whole state in one digest: equal only when nothing that either tile is drawn from differs.</summary>
    internal byte[] Whole() => Digest("whole", w => { w.Bytes(Look); w.Bytes(Main); w.Bytes(Scripted); });

    /// <summary>What all regions of a run share: the code, the settings, and the secret that keys the look values (by its one-way fingerprint).</summary>
    internal static byte[] Common(string code, Action<StructureInputKey.Writer> configuration, LookSalt salt) => Digest("common", w => {
        w.Text(code);
        w.Text(StructureInputKey.CodeVersion);
        configuration(w);
        w.Text(salt?.Fingerprint);
    });

    internal static byte[] Digest(string part, Action<StructureInputKey.Writer> write) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var writer = new StructureInputKey.Writer(hash);
        writer.Text("anaximander-region-state"); writer.Int(Version); writer.Text(part);
        write(writer);
        return hash.GetHashAndReset();
    }

    private static void WriteField(StructureInputKey.Writer w, EnvironmentField field) {
        w.Int(field?.Frames.Count ?? -1);
        if (field == null) return;
        foreach (var frame in field.Frames) w.Bytes(EnvironmentFrameCodec.Encode(frame));
        for (int cy = 0; cy < ParcelBitmap.CellsPerSide; ++cy)
            for (int cx = 0; cx < ParcelBitmap.CellsPerSide; ++cx) w.Int(field.FrameOfCell(cx, cy));
    }

    private static void WriteGround(StructureInputKey.Writer w, Terrain terrain, CancellationToken cancellationToken) {
        for (int x = 0; x < 256; ++x) {
            cancellationToken.ThrowIfCancellationRequested();
            for (int y = 0; y < 256; ++y) w.Double(terrain.GetBlendedHeight(x, y));
        }
        w.Double(terrain.WaterHeight); w.Double(terrain.TerrainHeightMin);
    }

    private static void WritePrims(StructureInputKey.Writer w, Guid region, IEnumerable<Prim> prims, CancellationToken cancellationToken) {
        w.Text("prims");
        foreach (var prim in prims) {
            cancellationToken.ThrowIfCancellationRequested();
            StructureInputKey.WritePrim(w, prim, prim.RegionId != null && prim.RegionId != region);
            // How it stands with the skeleton: a mesh whose rig cannot be read yet, and one posed elsewhere, are both left out of a tile, and only the first can change by an asset's arrival.
            if (ReferenceEquals(prim.Pose, AnimeshPose.Elsewhere)) { w.Int((int)(prim.Animation?.Status ?? 0)); w.Guid(prim.Animation?.Asset ?? Guid.Empty); w.Bytes(prim.RootExtraParams); }
            w.Int(prim.Pose switch { null => 0, var pose when ReferenceEquals(pose, AnimeshPose.Elsewhere) => 1, AnimeshPose { Omitted: true } => 2, _ => 3 });
        }
        w.Text("end");
    }

    private static void WriteLights(StructureInputKey.Writer w, IReadOnlyList<PrimLight> lights, Func<PrimLight, bool> which) {
        w.Text("lights"); w.Int(lights == null ? 0 : 1);
        foreach (var light in (lights ?? []).Where(which)) StructureInputKey.WriteLight(w, light);
        w.Text("end");
    }
}
