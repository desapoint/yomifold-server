CREATE TABLE yomi_chapter_slice (
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    id TEXT NOT NULL,
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    page_revision INTEGER NOT NULL,
    first_page INTEGER NOT NULL CHECK (first_page >= 0),
    page_count INTEGER NOT NULL CHECK (page_count > 0),
    PRIMARY KEY (root_id, id)
) WITHOUT ROWID;
