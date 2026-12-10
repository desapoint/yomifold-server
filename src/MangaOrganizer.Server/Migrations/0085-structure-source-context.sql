-- T03A1: preserve the existing indexed location context. These snapshots
-- describe the database at upgrade, not a fresh filesystem enumeration.
-- The existing library_file/content/canonical tables remain authoritative.
CREATE TABLE structure_folder_context (
    id TEXT NOT NULL PRIMARY KEY DEFAULT (lower(hex(randomblob(16)))),
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    relative_path TEXT NOT NULL COLLATE BINARY,
    parent_path TEXT COLLATE BINARY,
    raw_component TEXT NOT NULL,
    source TEXT NOT NULL CHECK (source IN ('legacy-index', 'scan')),
    completeness TEXT NOT NULL CHECK (completeness IN ('unknown', 'partial', 'complete')),
    UNIQUE(root_id, relative_path),
    UNIQUE(root_id, id),
    FOREIGN KEY(root_id, parent_path) REFERENCES structure_folder_context(root_id, relative_path)
        DEFERRABLE INITIALLY DEFERRED,
    CHECK ((relative_path = '' AND parent_path IS NULL AND raw_component = '') OR
        (relative_path <> '' AND parent_path IS NOT NULL
         AND raw_component NOT IN ('', '.', '..') AND instr(raw_component, '/') = 0
         AND relative_path = CASE WHEN parent_path = '' THEN raw_component ELSE parent_path || '/' || raw_component END))
);
CREATE INDEX structure_folder_children ON structure_folder_context(root_id, parent_path, relative_path);

CREATE TABLE structure_path_snapshot (
    id TEXT NOT NULL PRIMARY KEY DEFAULT (lower(hex(randomblob(16)))),
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    -- Historical IDs are literal observed values, not live identity links.
    -- A nullable typed link permits retaining the old record after deletion.
    location_id TEXT NOT NULL,
    live_file_id TEXT REFERENCES library_file(id) ON DELETE SET NULL,
    observed_content_id TEXT,
    observed_sha256 BLOB CHECK (observed_sha256 IS NULL OR length(observed_sha256) = 32),
    folder_id TEXT,
    revision INTEGER NOT NULL CHECK (revision > 0),
    relative_path TEXT NOT NULL COLLATE BINARY,
    extension TEXT NOT NULL,
    size INTEGER NOT NULL,
    modified_at TEXT NOT NULL,
    source TEXT NOT NULL CHECK (source IN ('legacy-index', 'scan')),
    path_state TEXT NOT NULL CHECK (path_state IN ('indexed', 'unresolved')),
    observed_at TEXT NOT NULL,
    legacy_series_key TEXT,
    legacy_series_title TEXT,
    legacy_volume_hint TEXT,
    legacy_chapter_hint TEXT,
    legacy_scan_chapters TEXT,
    legacy_scan_source TEXT,
    legacy_file_review INTEGER NOT NULL CHECK (legacy_file_review IN (0, 1)),
    UNIQUE(root_id, location_id, revision),
    FOREIGN KEY(root_id, folder_id) REFERENCES structure_folder_context(root_id, id),
    CHECK (live_file_id IS NULL OR live_file_id = location_id),
    CHECK ((folder_id IS NOT NULL AND path_state = 'indexed') OR
           (folder_id IS NULL AND path_state = 'unresolved'))
);
CREATE INDEX structure_path_by_folder ON structure_path_snapshot(root_id, folder_id, location_id, revision);
CREATE INDEX structure_path_by_content ON structure_path_snapshot(observed_content_id, root_id, location_id);
CREATE INDEX structure_path_by_live_file ON structure_path_snapshot(live_file_id);

-- Build ancestors only from the slash-delimited indexed paths. Keep original
-- spelling with BINARY equality, including case-sensitive siblings. Invalid
-- or overlong historical paths stay in the raw snapshot without a folder link;
-- none of these strings are used to access a filesystem.
CREATE TEMP TABLE t03_seed_context AS
WITH RECURSIVE components(root_id, location_id, extension, path, parent, component, rest) AS (
    SELECT f.root_id, f.id, f.extension, '', NULL, '', f.relative_path
    FROM library_file f JOIN library_folder configured ON configured.root_id = f.root_id
    WHERE length(f.relative_path) BETWEEN 1 AND 32768
        AND instr(f.relative_path, char(0)) = 0
        AND instr('/' || f.relative_path || '/', '//') = 0
        AND instr('/' || f.relative_path || '/', '/./') = 0
        AND instr('/' || f.relative_path || '/', '/../') = 0
    UNION ALL
    SELECT root_id, location_id, extension,
        CASE WHEN path = '' THEN '' ELSE path || '/' END ||
            CASE WHEN instr(rest, '/') = 0 THEN rest ELSE substr(rest, 1, instr(rest, '/') - 1) END,
        path,
        CASE WHEN instr(rest, '/') = 0 THEN rest ELSE substr(rest, 1, instr(rest, '/') - 1) END,
        CASE WHEN instr(rest, '/') = 0 THEN '' ELSE substr(rest, instr(rest, '/') + 1) END
    FROM components WHERE instr(rest, '/') > 0 OR (extension = 'images' AND rest <> '')
)
SELECT root_id, location_id, path, parent, component,
    CASE WHEN instr(rest, '/') = 0 AND (extension <> 'images' OR rest = '') THEN 1 ELSE 0 END AS terminal
FROM components;
CREATE INDEX temp.t03_seed_terminal ON t03_seed_context(root_id, location_id) WHERE terminal = 1;

INSERT INTO structure_folder_context(root_id, relative_path, parent_path, raw_component, source, completeness)
SELECT root_id, '', NULL, '', 'legacy-index', 'unknown' FROM library_folder
UNION
SELECT root_id, path, parent, component, 'legacy-index', 'unknown' FROM t03_seed_context;

INSERT INTO structure_path_snapshot(root_id, location_id, live_file_id, observed_content_id, observed_sha256,
    folder_id, revision, relative_path, extension, size, modified_at, source, path_state, observed_at,
    legacy_series_key, legacy_series_title, legacy_volume_hint, legacy_chapter_hint, legacy_scan_chapters,
    legacy_scan_source, legacy_file_review)
SELECT f.root_id, f.id, f.id, f.content_id, c.sha256, folder.id, 1, f.relative_path, f.extension, f.size,
    f.modified_at, 'legacy-index', CASE WHEN folder.id IS NULL THEN 'unresolved' ELSE 'indexed' END,
    strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
    f.series_key, f.series_title, f.volume_hint, f.chapter_hint, f.scan_chapters, f.scan_chapter_source,
    EXISTS(SELECT 1 FROM file_association_review review WHERE review.file_id = f.id AND review.content_id = f.content_id)
FROM library_file f JOIN library_folder configured ON configured.root_id = f.root_id
LEFT JOIN library_content c ON c.id = f.content_id
LEFT JOIN t03_seed_context context ON context.root_id = f.root_id AND context.location_id = f.id AND context.terminal = 1
LEFT JOIN structure_folder_context folder ON folder.root_id = context.root_id AND folder.relative_path = context.path;
DROP TABLE temp.t03_seed_context;

-- Internal query contract: an old observation can be historical without
-- being current. Require exact current path/content/stat/projection values
-- and an active configured root; do not fall back to an older revision.
-- Authorization/visibility must still be established by the calling owner
-- service. This view does not create a public endpoint or a readable asset.
CREATE VIEW structure_current_path_snapshot AS
SELECT s.*, root.state AS root_state
FROM structure_path_snapshot s
JOIN library_folder configured ON configured.root_id = s.root_id
JOIN library_root root ON root.id = s.root_id
JOIN library_file f ON f.id = s.live_file_id AND f.id = s.location_id AND f.root_id = s.root_id
LEFT JOIN library_content c ON c.id = f.content_id
WHERE f.relative_path = s.relative_path COLLATE BINARY
    AND f.content_id IS s.observed_content_id AND c.sha256 IS s.observed_sha256
    AND f.extension = s.extension AND f.size = s.size AND f.modified_at = s.modified_at
    AND f.series_key IS s.legacy_series_key AND f.series_title IS s.legacy_series_title
    AND f.volume_hint IS s.legacy_volume_hint AND f.chapter_hint IS s.legacy_chapter_hint
    AND f.scan_chapters IS s.legacy_scan_chapters AND f.scan_chapter_source IS s.legacy_scan_source
    AND f.refresh_import_evidence = 0
    AND s.legacy_file_review = EXISTS(SELECT 1 FROM file_association_review review
        WHERE review.file_id = f.id AND review.content_id = f.content_id)
    AND NOT EXISTS (SELECT 1 FROM structure_path_snapshot newer
        WHERE newer.root_id = s.root_id AND newer.location_id = s.location_id AND newer.revision > s.revision);
