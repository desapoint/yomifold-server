-- Each published scan group points to its cohort's canonical row. Only that row stores the cover source.
CREATE TABLE published_series_cover (
    root_id TEXT NOT NULL,
    series_key TEXT NOT NULL,
    canonical_key TEXT NOT NULL,
    metadata_id TEXT,
    relative_path TEXT,
    size INTEGER,
    modified_at TEXT,
    archive_entry TEXT,
    sha256 BLOB,
    PRIMARY KEY (root_id, series_key)
) WITHOUT ROWID;

CREATE INDEX published_series_cover_canonical ON published_series_cover(root_id, canonical_key);

-- Capture writes to either side of the association. The writer resolves the affected cohorts before committing.
CREATE TABLE published_cover_dirty (
    root_id TEXT NOT NULL,
    series_key TEXT NOT NULL,
    PRIMARY KEY (root_id, series_key)
) WITHOUT ROWID;

INSERT INTO published_cover_dirty
SELECT DISTINCT f.root_id, f.series_key FROM library_folder folder
JOIN library_file f ON f.root_id = folder.root_id
JOIN content_metadata link ON link.content_id = f.content_id
WHERE folder.kind IN ('library', 'both') AND f.series_key IS NOT NULL;

CREATE TRIGGER published_cover_file_insert AFTER INSERT ON library_file
WHEN new.series_key IS NOT NULL AND EXISTS (SELECT 1 FROM content_metadata WHERE content_id = new.content_id) BEGIN
    INSERT INTO published_cover_dirty VALUES (new.root_id, new.series_key) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_file_update AFTER UPDATE OF root_id, series_key, content_id, relative_path, size, modified_at,
    series_title, volume_hint, chapter_hint, scan_chapters, scan_chapter_source ON library_file
WHEN (old.root_id, old.series_key, old.content_id, old.relative_path, old.size, old.modified_at, old.series_title,
        old.volume_hint, old.chapter_hint, old.scan_chapters, old.scan_chapter_source)
    IS NOT (new.root_id, new.series_key, new.content_id, new.relative_path, new.size, new.modified_at, new.series_title,
        new.volume_hint, new.chapter_hint, new.scan_chapters, new.scan_chapter_source) BEGIN
    INSERT INTO published_cover_dirty
    SELECT old.root_id, old.series_key WHERE EXISTS (
        SELECT 1 FROM published_series_cover WHERE root_id = old.root_id AND series_key = old.series_key)
    UNION SELECT new.root_id, new.series_key WHERE new.series_key IS NOT NULL AND (
        EXISTS (SELECT 1 FROM content_metadata WHERE content_id = new.content_id)
        OR EXISTS (SELECT 1 FROM published_series_cover WHERE root_id = new.root_id AND series_key = new.series_key))
    ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_file_delete AFTER DELETE ON library_file
WHEN EXISTS (SELECT 1 FROM published_series_cover WHERE root_id = old.root_id AND series_key = old.series_key) BEGIN
    INSERT INTO published_cover_dirty VALUES (old.root_id, old.series_key) ON CONFLICT DO NOTHING;
END;

CREATE TRIGGER published_cover_source_insert AFTER INSERT ON library_series_cover
WHEN EXISTS (SELECT 1 FROM published_series_cover WHERE root_id = new.root_id AND series_key = new.series_key) BEGIN
    INSERT INTO published_cover_dirty VALUES (new.root_id, new.series_key) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_source_update AFTER UPDATE ON library_series_cover
WHEN (old.relative_path, old.size, old.modified_at, old.archive_entry, old.sha256)
    IS NOT (new.relative_path, new.size, new.modified_at, new.archive_entry, new.sha256)
AND EXISTS (SELECT 1 FROM published_series_cover WHERE root_id = new.root_id AND series_key = new.series_key) BEGIN
    INSERT INTO published_cover_dirty VALUES (new.root_id, new.series_key) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_source_delete AFTER DELETE ON library_series_cover
WHEN EXISTS (SELECT 1 FROM published_series_cover WHERE root_id = old.root_id AND series_key = old.series_key) BEGIN
    INSERT INTO published_cover_dirty VALUES (old.root_id, old.series_key) ON CONFLICT DO NOTHING;
END;

CREATE TRIGGER published_cover_link_insert AFTER INSERT ON content_metadata BEGIN
    INSERT INTO published_cover_dirty
    SELECT DISTINCT root_id, series_key FROM library_file WHERE content_id = new.content_id AND series_key IS NOT NULL ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_link_update AFTER UPDATE ON content_metadata
WHEN (old.metadata_id, old.reviewed_locations_only) IS NOT (new.metadata_id, new.reviewed_locations_only) BEGIN
    INSERT INTO published_cover_dirty
    SELECT DISTINCT root_id, series_key FROM library_file WHERE content_id = new.content_id AND series_key IS NOT NULL ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_link_delete AFTER DELETE ON content_metadata BEGIN
    INSERT INTO published_cover_dirty
    SELECT DISTINCT root_id, series_key FROM library_file WHERE content_id = old.content_id AND series_key IS NOT NULL ON CONFLICT DO NOTHING;
END;

CREATE TRIGGER published_cover_review_insert AFTER INSERT ON file_association_review BEGIN
    INSERT INTO published_cover_dirty
    SELECT root_id, series_key FROM library_file WHERE id = new.file_id AND content_id = new.content_id AND series_key IS NOT NULL ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_review_delete AFTER DELETE ON file_association_review BEGIN
    INSERT INTO published_cover_dirty
    SELECT root_id, series_key FROM library_file WHERE id = old.file_id AND content_id = old.content_id AND series_key IS NOT NULL ON CONFLICT DO NOTHING;
END;

CREATE TRIGGER published_cover_binding_insert AFTER INSERT ON series_metadata_binding BEGIN
    INSERT INTO published_cover_dirty VALUES (new.root_id, new.series_key) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_binding_update AFTER UPDATE OF metadata_id ON series_metadata_binding WHEN old.metadata_id IS NOT new.metadata_id BEGIN
    INSERT INTO published_cover_dirty VALUES (new.root_id, new.series_key) ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_binding_delete AFTER DELETE ON series_metadata_binding BEGIN
    INSERT INTO published_cover_dirty VALUES (old.root_id, old.series_key) ON CONFLICT DO NOTHING;
END;

CREATE TRIGGER published_cover_folder_insert AFTER INSERT ON library_folder WHEN new.kind IN ('library', 'both') BEGIN
    INSERT INTO published_cover_dirty
    SELECT DISTINCT f.root_id, f.series_key FROM library_file f JOIN content_metadata link ON link.content_id = f.content_id
    WHERE f.root_id = new.root_id AND f.series_key IS NOT NULL ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_folder_update AFTER UPDATE OF root_id, kind ON library_folder
WHEN old.root_id IS NOT new.root_id OR (old.kind = 'import') <> (new.kind = 'import') BEGIN
    INSERT INTO published_cover_dirty
    SELECT root_id, series_key FROM published_series_cover WHERE root_id = old.root_id
    UNION SELECT f.root_id, f.series_key FROM library_file f JOIN content_metadata link ON link.content_id = f.content_id
    WHERE f.root_id = new.root_id AND new.kind IN ('library', 'both') AND f.series_key IS NOT NULL
    ON CONFLICT DO NOTHING;
END;
CREATE TRIGGER published_cover_folder_delete AFTER DELETE ON library_folder BEGIN
    INSERT INTO published_cover_dirty SELECT root_id, series_key FROM published_series_cover WHERE root_id = old.root_id ON CONFLICT DO NOTHING;
END;
