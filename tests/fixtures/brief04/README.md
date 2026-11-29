# Brief 04 environment fixtures

Hand-synthesized LLSD notation in the shape Halcyon stores in `region_environment.day_cycle`
and `script_overrides` (no header line, no whitespace, single-quoted keys, `r` reals), written
for Anaximander2's tests. None of them is copied from Halcyon or a viewer: names and numbers are
invented, frames are minimal (only the keys a map uses), and the suns rotate about the y axis
so their elevations are easy to check by hand (`[0, -sin(e/2), 0, cos(e/2)]` points the sun east
at elevation `e`). They are CC0-1.0.

| File | Content |
| --- | --- |
| `murky-water.llsd` | Water fog (0.12, 0.2, 0.06), density 14; ground sky keyframes 0.125 (sun 20 degrees) and 0.375 (sun 60 degrees, midday). |
| `clear-water.llsd` | The same sky; water fog (0.05, 0.35, 0.45), density 0.5. |
| `night-only.llsd` | The sun stays below the horizon (-10 and -30 degrees): midday falls back to 0.5. |
| `overrides-red-water.llsd` | Script water fog (0.6, 0.1, 0.1), density 6. |
| `overrides-murky-water.llsd` | Script water fog (0.12, 0.2, 0.06), density 14, on the default sky: a water-only frame whose light and haze are neutral (E1 tests). |
| `overrides-clear-water.llsd` | Script water fog (0.05, 0.35, 0.45), density 0.5, on the default sky. |
| `overrides-fixed-sun.llsd` | Script sun at 45 degrees on every sky track (`all`), haze density 2.5 on track 1, gamma on track 3 (ignored), water density 9. |

Malformed, truncated, oversized and hostile documents are generated in the tests themselves.
Halcyon's shipped default day cycle is not here: its values are embedded, with provenance, in
`Source/Anaximander/Environment/HalcyonDefaultEnvironment.cs`, and the tests serialize that model.
