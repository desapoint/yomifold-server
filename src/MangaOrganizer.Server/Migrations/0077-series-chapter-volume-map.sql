CREATE TABLE series_provider_chapter_volume (
    series_id TEXT NOT NULL REFERENCES series_metadata(id) ON DELETE CASCADE,
    provider TEXT NOT NULL,
    external_id TEXT NOT NULL,
    chapter TEXT NOT NULL,
    volume TEXT NOT NULL,
    PRIMARY KEY (series_id, provider, external_id, chapter)
) WITHOUT ROWID;

CREATE VIEW active_series_provider_chapter_volume AS
    SELECT mapping.series_id, mapping.provider, mapping.external_id, mapping.chapter, mapping.volume
    FROM series_provider_chapter_volume mapping
    JOIN series_metadata_provider link USING (series_id, provider, external_id);

DROP VIEW existing_chapter_labels;
CREATE VIEW existing_chapter_labels AS
    SELECT work_key, '' AS source, volume, chapter AS label FROM canonical_legacy_coverage
    UNION SELECT series_id, '', volume, chapter FROM series_release_metadata WHERE chapter <> ''
    UNION SELECT edition.work_key, edition.edition, edition.volume, label.value
        FROM edition_volume_manifest edition, json_each(edition.chapters) label
    UNION SELECT series_id, '', '', chapter FROM active_series_provider_chapter_volume;
