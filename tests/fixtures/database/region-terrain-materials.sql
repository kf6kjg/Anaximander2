-- Synthesized for Anaximander2's tests, not copied: column names, types, nullability and defaults equivalent to the table Halcyon's region
-- database upgrade 4 (PBR terrain materials) creates, as read from Halcyon 8c4dd09 database/upgrades/rdb/0004-terrain-pbr-materials.sql
-- (the reference file's SHA-256 is recorded in provenance.json). Synthetic rows only. The ids are the four slots' material ids and the overrides
-- column is a protobuf list (field 1) of up to four override records, the slot as the face.
CREATE TABLE region_terrain_materials (
  region_id char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_520_ci NOT NULL,
  material_1 char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_520_ci NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  material_2 char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_520_ci NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  material_3 char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_520_ci NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  material_4 char(36) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_520_ci NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  overrides blob NULL,
  updated int unsigned NOT NULL DEFAULT 0,
  PRIMARY KEY (region_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_520_ci;
