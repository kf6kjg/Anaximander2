-- Synthesized for Anaximander2's tests, not copied: column names, types, nullability and defaults equivalent to the two
-- tables Halcyon's region database upgrades 2 (extended environments) and 3 (script_overrides) create, as recorded in
-- docs/execution/brief-04-eep-evidence.md section 1 (Halcyon d881bc44). Synthetic rows only.
-- parcel_environment.parcel_id is land.UUID; the land table is in land.sql (extracted from Halcyon's base dump). The parcel
-- read tests (ParcelEnvironmentReadTests) insert synthetic land and parcel_environment rows.
CREATE TABLE region_environment (
  region_id char(36) NOT NULL,
  env_version int NOT NULL DEFAULT 1,
  day_cycle mediumtext NULL,
  day_asset_id char(36) NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  day_name varchar(63) NOT NULL DEFAULT '',
  day_length int NOT NULL DEFAULT 14400,
  day_offset int NOT NULL DEFAULT 57600,
  track_alt1 double NOT NULL DEFAULT 1000,
  track_alt2 double NOT NULL DEFAULT 2000,
  track_alt3 double NOT NULL DEFAULT 3000,
  flags int unsigned NOT NULL DEFAULT 0,
  allow_parcel_override tinyint(1) NOT NULL DEFAULT 1,
  source tinyint unsigned NOT NULL DEFAULT 1,
  updated int unsigned NOT NULL DEFAULT 0,
  script_overrides mediumtext NULL,
  PRIMARY KEY (region_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_520_ci;

CREATE TABLE parcel_environment (
  parcel_id char(36) NOT NULL,
  region_id char(36) NOT NULL,
  env_version int NOT NULL DEFAULT 1,
  day_cycle mediumtext NULL,
  day_asset_id char(36) NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  day_name varchar(63) NOT NULL DEFAULT '',
  day_length int NOT NULL DEFAULT 14400,
  day_offset int NOT NULL DEFAULT 57600,
  flags int unsigned NOT NULL DEFAULT 0,
  updated int unsigned NOT NULL DEFAULT 0,
  script_overrides mediumtext NULL,
  PRIMARY KEY (parcel_id),
  KEY parcel_environment_region (region_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_520_ci;
