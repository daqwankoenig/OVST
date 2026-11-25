namespace OVST.Infrastructure;

/// <summary>Ordered schema migrations. Index + 1 == schema version (stored in PRAGMA user_version).</summary>
internal static class Migrations
{
    public static readonly string[] All =
    [
        // v1
        """
        CREATE TABLE sites (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            address TEXT NOT NULL,
            notes TEXT
        );
        CREATE TABLE inspections (
            id TEXT PRIMARY KEY,
            site_id TEXT NOT NULL REFERENCES sites(id) ON DELETE CASCADE,
            inspection_date TEXT NOT NULL,            -- yyyy-MM-dd
            status TEXT NOT NULL DEFAULT 'InProgress',
            completed_on TEXT,                        -- P5: last time it entered Completed
            UNIQUE (site_id, inspection_date)         -- P1
        );
        CREATE TABLE photos (
            id TEXT PRIMARY KEY,
            inspection_id TEXT NOT NULL REFERENCES inspections(id) ON DELETE CASCADE,
            file_name TEXT NOT NULL,
            sha256 TEXT NOT NULL,                     -- P10: exact content duplicates
            analyzed INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX ix_photos_inspection_hash ON photos(inspection_id, sha256);
        CREATE TABLE automated_observations (
            id TEXT PRIMARY KEY,
            photo_id TEXT NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
            text TEXT NOT NULL,
            decision TEXT NOT NULL DEFAULT 'Pending'
        );
        CREATE TABLE image_suitability_warnings (     -- P19: not a finding
            id TEXT PRIMARY KEY,
            photo_id TEXT NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
            acknowledged INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE operation_journal (              -- recoverable file+DB operations
            id TEXT PRIMARY KEY,
            kind TEXT NOT NULL,
            payload TEXT NOT NULL,
            state TEXT NOT NULL                       -- Started | Done | NeedsAttention
        );
        """,
        // v2: the on-disk folder name for each Site (identity stays the id, never the path)
        "ALTER TABLE sites ADD COLUMN folder_name TEXT;",
        // v3 (P22): Site Names are unique, case-insensitively. Backstop for the app-level check.
        "CREATE UNIQUE INDEX ux_sites_name_nocase ON sites(name COLLATE NOCASE);",
        // v4: file name of the stored original inside the Inspection's Photos folder (path is derived, never stored)
        "ALTER TABLE photos ADD COLUMN stored_name TEXT;",
    ];
}
