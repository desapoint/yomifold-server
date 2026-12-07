-- Remove the retired provider map without changing reviewed file assignments,
-- edition manifests, explicit chapter links or durable reading identities.
DROP VIEW existing_chapter_labels;
DROP VIEW active_series_provider_chapter_volume;
DROP TABLE series_provider_chapter_volume;

CREATE VIEW existing_chapter_labels AS
    SELECT work_key, '' AS source, volume, chapter AS label FROM canonical_legacy_coverage
    UNION SELECT series_id, '', volume, chapter FROM series_release_metadata WHERE chapter <> ''
    UNION SELECT edition.work_key, edition.edition, edition.volume, label.value
        FROM edition_volume_manifest edition, json_each(edition.chapters) label;

INSERT INTO cover_reading_invalidate
    SELECT id, NULL FROM series_metadata;
