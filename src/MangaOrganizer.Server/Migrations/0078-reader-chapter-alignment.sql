CREATE TABLE reader_chapter_alignment (
    chapter_id TEXT NOT NULL REFERENCES canonical_chapter(id) ON DELETE CASCADE,
    chapter_content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    release_content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    page_revision INTEGER NOT NULL,
    chapter_pages INTEGER NOT NULL CHECK (chapter_pages > 0),
    release_pages INTEGER NOT NULL CHECK (release_pages >= chapter_pages),
    first_page INTEGER NOT NULL CHECK (first_page >= 0 AND first_page + chapter_pages <= release_pages),
    PRIMARY KEY (chapter_id, chapter_content_id, release_content_id, page_revision),
    CHECK (chapter_content_id <> release_content_id)
) WITHOUT ROWID;

CREATE INDEX reader_chapter_alignment_chapter_content ON reader_chapter_alignment(chapter_content_id, page_revision);
CREATE INDEX reader_chapter_alignment_release_content ON reader_chapter_alignment(release_content_id, page_revision);
