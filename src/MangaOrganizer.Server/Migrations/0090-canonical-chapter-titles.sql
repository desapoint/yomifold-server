CREATE TABLE canonical_chapter_title (
    chapter_id TEXT PRIMARY KEY REFERENCES canonical_chapter(id) ON DELETE CASCADE,
    title TEXT,
    title_source TEXT CHECK (title_source IS NULL OR (title IS NOT NULL AND json_valid(title_source)))
) WITHOUT ROWID;
