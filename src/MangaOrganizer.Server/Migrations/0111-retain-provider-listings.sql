CREATE TABLE IF NOT EXISTS provider_listing_cache (
    provider TEXT NOT NULL,
    external_id TEXT NOT NULL,
    fetched_at INTEGER NOT NULL,
    value TEXT NOT NULL CHECK (json_valid(value)),
    PRIMARY KEY (provider, external_id)
) WITHOUT ROWID;

INSERT INTO provider_listing_cache (provider, external_id, fetched_at, value)
SELECT provider, external_id, fetched_at, value FROM (
    SELECT provider, external_id, fetched_at, value, row_number() OVER (
        PARTITION BY provider, external_id ORDER BY fetched_at DESC, series_id) AS row
    FROM provider_metadata_cache WHERE field = 'Listing'
) WHERE row = 1
ON CONFLICT(provider, external_id) DO UPDATE SET fetched_at = excluded.fetched_at, value = excluded.value
    WHERE provider_listing_cache.fetched_at < excluded.fetched_at;

-- Older AniList refreshes blanked the kind when the listing had no tags.
UPDATE provider_listing_cache SET value = json_set(value, '$.Metadata.Kind', 'manga')
    WHERE provider = 'anilist' AND json_extract(value, '$.Metadata.Kind') = '';

DELETE FROM provider_metadata_cache WHERE field = 'Listing';
DROP INDEX IF EXISTS provider_metadata_cache_age;
