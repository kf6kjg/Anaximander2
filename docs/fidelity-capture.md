# Taking matching Firestorm shots for the fidelity measurements

The terrain and water fidelity measurements need the same views from Firestorm (Linux) and from the
3D page. Each **preset** below is one camera; the page and Firestorm are put at the same eye, heading, pitch and 60 degree vertical field of view, and
the two PNGs are compared by `eng/fidelity/measure.py`. The table is `eng/map-demo/view3d-presets.js` (also `eng/fidelity/presets.json`); a test keeps
this list and that file in step.

Regions are the development grid's. Coordinates are region-local metres (x east, y north, z up); heading is clockwise from north (0 = looking north,
90 = looking east); pitch is degrees below the horizon (90 = straight down). **Focus** is the point the camera looks at.

| Preset | Region | Eye x, y, z | Heading | Pitch | Focus x, y, z | What it is for |
| --- | --- | --- | --- | --- | --- | --- |
| `land-down-1040-1010` | 1040,1010 | 128, 128, 300 | 0 | 90 | 128, 128, 24 | Land colour and detail, whole region, no prims |
| `land-down-1000-1000` | 1000,1000 | 128, 128, 300 | 0 | 90 | 128, 128, 25 | Same, a second region (some prims, a pond) |
| `water-down-1010-1000` | 1010,1000 | 128, 160, 140 | 0 | 90 | 128, 160, 40 | Water seen straight down (4 m and 8 m deep) |
| `water-p10` | 1010,1000 | 29.5, 160, 57.4 | 90 | 10 | 128, 160, 40 | Water colour against pitch (the fresnel curve) |
| `water-p30` | 1010,1000 | 41.4, 160, 90 | 90 | 30 | 128, 160, 40 | " |
| `water-p60` | 1010,1000 | 78, 160, 126.6 | 90 | 60 | 128, 160, 40 | " |
| `land-p10` | 1040,1010 | 128, 9.8, 44.8 | 0 | 10 | 128, 128, 24 | Land texture at a low angle |
| `land-p30` | 1040,1010 | 128, 24.1, 84 | 0 | 30 | 128, 128, 24 | " |
| `land-p60` | 1040,1010 | 128, 68, 127.9 | 0 | 60 | 128, 128, 24 | " |
| `fog-down-1021-1000` | 1021,1000 | 128, 128, 300 | 0 | 90 | 128, 128, 22 | Aerial perspective in a fog region (ADR 0064) |
| `fog-p30-1021-1000` | 1021,1000 | 128, 24.1, 82 | 0 | 30 | 128, 128, 22 | " |
| `fog-p10-1021-1000` | 1021,1000 | 128, 9.8, 42.8 | 0 | 10 | 128, 128, 22 | " |
| `fog-down-1030-1010` | 1030,1010 | 128, 128, 300 | 0 | 90 | 128, 128, 22 | The same in the second fog region |
| `fog-p30-1030-1010` | 1030,1010 | 128, 24.1, 82 | 0 | 30 | 128, 128, 22 | " |
| `fog-p10-1030-1010` | 1030,1010 | 128, 9.8, 42.8 | 0 | 10 | 128, 128, 22 | " |
| `far-p20-1021-1000` | 1021,994 | 128, 66.5, 603.4 | 0 | 20 | 128, 1664, 22 | Overview at about 1.7 km: the void shows only the sky, region edges hold. A far eye is given in the region under it; the name gives the target's region |
| `far-p30-1022-1004` | 1022,987 | 128, 149.9, 2522 | 0 | 30 | 128, 4480, 22 | The same at about 5 km |
| `far-down-1022-1004` | 1022,1004 | 128, 128, 5022 | 0 | 90 | 128, 128, 22 | The same straight down from 5 km |
| `approach-1000-1021-1000` | 1021,996 | 128, 212.3, 364 | 0 | 20 | 128, 1152, 22 | The fog region of 1021,1000 from 1000 m, looking north: a white box from afar, shapes appearing as the camera closes in |
| `approach-500-1021-1000` | 1021,998 | 128, 170.2, 193 | 0 | 20 | 128, 640, 22 | " (500 m) |
| `approach-250-1021-1000` | 1021,999 | 128, 149.1, 107.5 | 0 | 20 | 128, 384, 22 | " (250 m) |
| `approach-100-1021-1000` | 1021,1000 | 128, 34, 56.2 | 0 | 20 | 128, 128, 22 | " (100 m) |

A coastal region of the owner's choosing replaces the water ones later: add presets to `view3d-presets.js` (`node eng/fidelity/export-presets.mjs >
eng/fidelity/presets.json`, then `mise run test:demo`) and list them here.

## Fix these first, and write them in `notes.txt`

Do the whole session at one setting; change nothing between shots. Names are as in Firestorm's Preferences and Debug Settings (Advanced, Show Debug
Settings); they were not checked against a running Firestorm, so correct this list if a name differs, and record the real values.

- **Window:** windowed, exactly **1600 x 900** (16:9). Snapshots use the window's size ("Current Window"); do not scale or crop them.
- **Field of view:** `CameraAngle` at its default, 1.0472 (60 degrees vertical). Do not zoom with the mouse wheel.
- **Terrain:** `RenderTerrainScale` at its default (12, metres per repeat; "Reset to default" if it was touched). Terrain detail High.
- **Graphics:** Advanced Lighting Model on; **Shadows: Sun/Moon + Projectors**; **Water Reflections: Minimal** (sky only, so the water patch shows the sky
  rather than neighbouring terrain); **Anisotropic Filtering on, 16x**; **Antialiasing 4x**; Draw Distance **512 m** (the straight-down shots sit 300 m up);
  texture quality high, no "Reduce texture memory".
- **Environment (EEP):** one fixed sky and water for every shot: the region's own EEP at its midday frame, or **World, Environment, Fixed
  Environments, Midday** with the default water. Write down which. Do not use a day cycle.
- **Interface:** none in the shot (Snapshot floater: untick "Show interface" and "Show HUD objects"). Your avatar must be out of frame.
- **Network:** wait until textures stop changing (about 30 s after the camera lands) before shooting.

## Putting the camera at a preset

Firestorm has no "go to this camera" box, so use a small attachment script (rez a prim, drop this in, wear it, accept the camera permission). Stand in
the preset's region first; every eye above is inside its own region.

```lsl
// /5 ex ey ez fx fy fz  puts the camera at region-local eye (ex,ey,ez) looking at focus (fx,fy,fz). /5 where  reports the camera.
default {
    attach(key id) { if (id) { llRequestPermissions(id, PERMISSION_CONTROL_CAMERA | PERMISSION_TRACK_CAMERA); llListen(5, "", id, ""); } }
    listen(integer c, string n, key id, string m) {
        if (m == "where") { llOwnerSay((string)llGetCameraPos() + " rot " + (string)llGetCameraRot()); return; }
        list v = llParseString2List(m, [" "], []);
        if (llGetListLength(v) != 6) return;
        llSetCameraParams([CAMERA_ACTIVE, 1, CAMERA_POSITION_LOCKED, TRUE, CAMERA_FOCUS_LOCKED, TRUE,
            CAMERA_POSITION_LAG, 0.0, CAMERA_FOCUS_LAG, 0.0, CAMERA_POSITION_THRESHOLD, 0.0, CAMERA_FOCUS_THRESHOLD, 0.0,
            CAMERA_POSITION, <llList2Float(v,0), llList2Float(v,1), llList2Float(v,2)>,
            CAMERA_FOCUS, <llList2Float(v,3), llList2Float(v,4), llList2Float(v,5)>]);
    }
}
```

For example `/5 41.4 160 90 128 160 40` for `water-p30`. `/5 where` should print the eye you asked for (to a few centimetres); that is the check that the
camera landed. If the viewer clamps the camera above the ground or inside the region edge, or the script cannot be used, set the camera by hand to the
same position, heading and pitch and use `/5 where` or the position readout to confirm, and say so in `notes.txt`.

## Taking and filing the shots

1. Snapshot floater: **Save to disk**, PNG (lossless), size **Current Window** (1600 x 900), no interface, no filters.
2. File name = the preset name: `water-p30.png`. Put all of them in **`artifacts/fidelity/firestorm/`** (ignored by git; copy it with the baseline).
   In the same folder, `notes.txt`: Firestorm version, date, dev-grid region versions if known, and every setting above as it really was.
3. A preset that cannot be shot (for instance a prim stands in front of the water patch) is skipped and noted, not approximated.

## Comparing

The page side of each preset (headless Chrome, 1600 x 900, no panels) and the numbers:

```sh
python3 eng/vendor-three.py                                    # once
node --experimental-websocket eng/fidelity/capture-presets.mjs --maps MAPS --out artifacts/fidelity/page
python3 eng/fidelity/measure.py compare --maps MAPS --preset land-down-1040-1010 --image artifacts/fidelity/firestorm/land-down-1040-1010.png
# a water shot scored on base colour only: --sparkles leaves the 2D tile's baked glint out (pixels over --sparkle-threshold L* above the local median,
# grown --sparkle-grow pixels for the JPEG halo); the same ground samples are dropped from both sides. Use it with the page's ?water=nosun
python3 eng/fidelity/measure.py compare --maps MAPS --preset water-down-1010-1000 --image artifacts/fidelity/page/water-down-1010-1000.png --mask water --sparkles
python3 eng/fidelity/measure.py water-pitch --shots artifacts/fidelity/page --reference artifacts/fidelity/firestorm --maps MAPS
```

`MAPS` is a read-only copy of the map folder the shots were taken against. To see the page by hand: `mise run demo -- --maps MAPS`, then
`/3d?preset=water-p30` (or `/3d?camera=1010,1000,41.4,160,90,90,30` for any camera).
