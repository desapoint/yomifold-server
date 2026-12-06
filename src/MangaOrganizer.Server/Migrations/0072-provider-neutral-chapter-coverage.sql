-- Rebuild chapter coverage for finished one-shots linked to any metadata provider.
DROP VIEW canonical_legacy_coverage;
CREATE VIEW canonical_legacy_coverage AS
    SELECT f.work_key, f.content_id, c.volume, c.chapter
    FROM chapter_location_work f JOIN content_chapter c USING (content_id)
    UNION
    SELECT f.work_key, f.content_id, i.volume, label.value
    FROM chapter_location_work f JOIN active_inferred_volume_chapters i USING (content_id), json_each(i.chapters) label
    WHERE NOT EXISTS(SELECT 1 FROM content_chapter c WHERE c.content_id = f.content_id)
    UNION
    SELECT f.work_key, f.content_id, COALESCE(f.volume_hint, ''), f.chapter_hint
    FROM chapter_location_work f WHERE f.chapter_hint IS NOT NULL
        AND NOT EXISTS(SELECT 1 FROM content_chapter c WHERE c.content_id = f.content_id)
        AND NOT EXISTS(SELECT 1 FROM active_inferred_volume_chapters i WHERE i.content_id = f.content_id)
    UNION
    SELECT f.work_key, f.content_id, COALESCE(f.volume_hint, ''), '1'
    FROM chapter_location_work f JOIN content_metadata link USING (content_id)
    JOIN series_metadata metadata ON metadata.id = link.metadata_id AND metadata.id = f.work_key
    WHERE f.chapter_hint IS NULL AND EXISTS(SELECT 1 FROM series_metadata_provider provider WHERE provider.series_id = metadata.id)
        AND metadata.status = 'FINISHED' COLLATE NOCASE AND metadata.total_chapters = 1
        AND (link.reviewed_locations_only = 0 OR EXISTS (
            SELECT 1 FROM file_association_review evidence WHERE evidence.file_id = f.id AND evidence.content_id = f.content_id))
        AND NOT EXISTS(SELECT 1 FROM content_chapter c WHERE c.content_id = f.content_id)
        AND NOT EXISTS(SELECT 1 FROM active_inferred_volume_chapters i WHERE i.content_id = f.content_id);

INSERT INTO cover_reading_invalidate
    SELECT id, NULL FROM series_metadata
    WHERE status = 'FINISHED' COLLATE NOCASE AND total_chapters = 1;
