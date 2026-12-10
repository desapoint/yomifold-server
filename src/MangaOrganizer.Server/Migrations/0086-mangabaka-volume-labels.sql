-- MangaBaka final_volume is a label. Correct only saved totals attributed to that provider.
INSERT INTO cover_reading_invalidate(work_key)
SELECT id FROM series_metadata
WHERE total_volumes IS NOT NULL AND json_extract(field_origins, '$.volumes.Source') = 'mangabaka';

UPDATE series_metadata
SET provider_details = CASE WHEN provider_details IS NULL THEN NULL
        ELSE json_set(provider_details, '$.FinalVolumeLabel', CAST(total_volumes AS TEXT)) END,
    total_volumes = NULL, field_origins = json_remove(field_origins, '$.volumes'),
    updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
WHERE total_volumes IS NOT NULL AND json_extract(field_origins, '$.volumes.Source') = 'mangabaka';

DELETE FROM provider_metadata_cache WHERE provider = 'mangabaka';
