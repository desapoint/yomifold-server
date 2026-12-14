ALTER TABLE reader_page_review ADD COLUMN skipped_start INTEGER NOT NULL DEFAULT 0 CHECK (skipped_start IN (0, 1));
ALTER TABLE yomi_virtual_chapter ADD COLUMN sequence_revision TEXT;

CREATE TABLE simple_chapter_mapping (
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    series_key TEXT NOT NULL,
    dirty INTEGER NOT NULL DEFAULT 1 CHECK (dirty IN (0, 1)),
    revision INTEGER NOT NULL DEFAULT 0,
    plan TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(plan)),
    PRIMARY KEY (root_id, series_key)
) WITHOUT ROWID;
CREATE INDEX simple_chapter_mapping_pending ON simple_chapter_mapping(root_id, series_key) WHERE dirty = 1;

INSERT OR IGNORE INTO simple_chapter_mapping(root_id, series_key)
SELECT file.root_id, file.series_key FROM library_file file
JOIN active_reader_page_review review ON review.content_id = file.content_id
WHERE file.series_key IS NOT NULL AND review.chapter IS NOT NULL;

INSERT OR IGNORE INTO simple_chapter_mapping(root_id, series_key)
SELECT file.root_id, file.series_key FROM library_file file JOIN content_metadata USING(content_id)
WHERE file.series_key IS NOT NULL AND file.volume_hint IS NOT NULL AND file.scan_chapters IS NOT NULL;

CREATE TRIGGER simple_chapter_mapping_file_insert AFTER INSERT ON library_file
BEGIN UPDATE simple_chapter_mapping SET dirty = 1 WHERE root_id = NEW.root_id AND series_key = NEW.series_key; END;
CREATE TRIGGER simple_chapter_mapping_file_delete AFTER DELETE ON library_file
BEGIN UPDATE simple_chapter_mapping SET dirty = 1 WHERE root_id = OLD.root_id AND (series_key = OLD.series_key OR
    EXISTS (SELECT 1 FROM json_each(plan, '$.files') WHERE value = OLD.id)); END;
CREATE TRIGGER simple_chapter_mapping_file_update AFTER UPDATE OF root_id, series_key, content_id, relative_path, scan_chapters, chapter_hint, volume_hint ON library_file
WHEN OLD.root_id IS NOT NEW.root_id OR OLD.series_key IS NOT NEW.series_key OR OLD.content_id IS NOT NEW.content_id OR
    OLD.relative_path IS NOT NEW.relative_path OR OLD.scan_chapters IS NOT NEW.scan_chapters OR OLD.chapter_hint IS NOT NEW.chapter_hint OR
    OLD.volume_hint IS NOT NEW.volume_hint
BEGIN UPDATE simple_chapter_mapping SET dirty = 1 WHERE root_id IN (OLD.root_id, NEW.root_id) AND
    (series_key IN (OLD.series_key, NEW.series_key) OR EXISTS (SELECT 1 FROM json_each(plan, '$.files') WHERE value = OLD.id)); END;

CREATE TRIGGER simple_chapter_mapping_published AFTER INSERT ON content_metadata
BEGIN
    INSERT INTO simple_chapter_mapping(root_id, series_key)
    SELECT DISTINCT file.root_id, file.series_key FROM library_file file WHERE file.content_id = NEW.content_id
        AND file.series_key IS NOT NULL AND file.volume_hint IS NOT NULL AND file.scan_chapters IS NOT NULL
    ON CONFLICT(root_id, series_key) DO UPDATE SET dirty = 1;
END;

CREATE TRIGGER simple_chapter_mapping_manifest AFTER UPDATE OF fingerprint ON reader_page_manifest
WHEN OLD.fingerprint IS NOT NEW.fingerprint
BEGIN
    UPDATE simple_chapter_mapping SET dirty = 1 WHERE EXISTS (
        SELECT 1 FROM library_file file JOIN json_each(plan, '$.files') source ON source.value = file.id
        WHERE file.root_id = simple_chapter_mapping.root_id AND file.content_id = NEW.content_id);
END;

CREATE TRIGGER yomi_catalog_epoch_release_layout_insert AFTER INSERT ON publication_release
BEGIN
    UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1;
    UPDATE simple_chapter_mapping SET dirty = 1 WHERE plan ->> 'release' = NEW.work_id;
END;
CREATE TRIGGER yomi_catalog_epoch_release_layout_update AFTER UPDATE ON publication_release
BEGIN
    UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1;
    UPDATE simple_chapter_mapping SET dirty = 1 WHERE plan ->> 'release' IN (OLD.work_id, NEW.work_id);
END;
CREATE TRIGGER yomi_catalog_epoch_release_layout_delete AFTER DELETE ON publication_release
BEGIN
    UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1;
    UPDATE simple_chapter_mapping SET dirty = 1 WHERE plan ->> 'release' = OLD.work_id;
END;
UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1;
