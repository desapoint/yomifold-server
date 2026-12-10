ALTER TABLE series_release_metadata ADD COLUMN title_source TEXT
    CHECK (title_source IS NULL OR (chapter <> '' AND title IS NOT NULL AND json_valid(title_source)));

-- A display title must not create a second identity beside a verified edition chapter during a scan.
DROP VIEW existing_chapter_labels;
CREATE VIEW existing_chapter_labels AS
    SELECT work_key, '' AS source, volume, chapter AS label FROM canonical_legacy_coverage
    UNION SELECT edition.work_key, edition.edition, edition.volume, label.value
    FROM edition_volume_manifest edition, json_each(edition.chapters) label;
