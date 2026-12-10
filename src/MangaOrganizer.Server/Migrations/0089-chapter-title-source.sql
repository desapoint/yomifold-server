ALTER TABLE series_release_metadata ADD COLUMN title_source TEXT
    CHECK (title_source IS NULL OR (chapter <> '' AND title IS NOT NULL AND json_valid(title_source)));
