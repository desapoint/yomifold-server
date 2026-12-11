CREATE TABLE reader_page_manifest (
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    page_revision INTEGER NOT NULL CHECK (page_revision > 0),
    fingerprint TEXT,
    pages TEXT,
    PRIMARY KEY (content_id, page_revision),
    CHECK ((fingerprint IS NULL AND pages IS NULL) OR
        (fingerprint IS NOT NULL AND length(fingerprint) = 64 AND pages IS NOT NULL))
) WITHOUT ROWID;

CREATE INDEX yomi_chapter_slice_content ON yomi_chapter_slice(root_id, content_id);
