CREATE TABLE reader_review_projection (
    content_id TEXT PRIMARY KEY REFERENCES library_content(id) ON DELETE CASCADE,
    manifest TEXT NOT NULL,
    visibility_revision TEXT,
    physical_count INTEGER NOT NULL CHECK (physical_count > 0),
    visible_count INTEGER NOT NULL CHECK (visible_count BETWEEN 0 AND physical_count)
) WITHOUT ROWID;

CREATE TABLE reader_review_hidden_range (
    content_id TEXT NOT NULL REFERENCES reader_review_projection(content_id) ON DELETE CASCADE,
    first_page INTEGER NOT NULL CHECK (first_page >= 0),
    last_page INTEGER NOT NULL CHECK (last_page >= first_page),
    PRIMARY KEY (content_id, first_page)
) WITHOUT ROWID;

CREATE TABLE reader_review_chapter_count (
    content_id TEXT NOT NULL REFERENCES reader_review_projection(content_id) ON DELETE CASCADE,
    page_index INTEGER NOT NULL CHECK (page_index >= 0),
    last_page INTEGER CHECK (last_page >= page_index),
    visible_count INTEGER CHECK (visible_count >= 0),
    PRIMARY KEY (content_id, page_index)
) WITHOUT ROWID;

CREATE VIEW active_reader_review_projection AS
    SELECT saved.* FROM reader_review_projection saved
    WHERE EXISTS (SELECT 1 FROM reader_page_manifest manifest WHERE manifest.content_id = saved.content_id
        AND manifest.fingerprint = saved.manifest AND manifest.page_revision = (SELECT MAX(current.page_revision)
            FROM reader_page_manifest current WHERE current.content_id = saved.content_id));

CREATE VIEW active_reader_review_chapters AS
    SELECT saved.content_id, projection.manifest, mark.volume, mark.chapter, saved.page_index, saved.last_page, saved.visible_count
    FROM reader_review_chapter_count saved JOIN active_reader_review_projection projection USING(content_id)
    JOIN reader_page_review mark ON mark.content_id = saved.content_id
        AND mark.manifest = projection.manifest AND mark.page_index = saved.page_index;

ALTER TABLE series_cover_preference ADD COLUMN thumbnail_data BLOB;
ALTER TABLE series_cover_preference ADD COLUMN thumbnail_etag TEXT;
DROP VIEW IF EXISTS reader_review_excluded_ranges;
