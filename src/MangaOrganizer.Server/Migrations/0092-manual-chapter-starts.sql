CREATE TABLE reader_chapter_starts (
    content_id TEXT PRIMARY KEY NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    manifest TEXT NOT NULL CHECK (length(manifest) = 64),
    starts TEXT NOT NULL CHECK (json_valid(starts) AND json_type(starts) = 'object')
) WITHOUT ROWID;
