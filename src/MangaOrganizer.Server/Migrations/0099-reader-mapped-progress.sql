CREATE TABLE reader_mapped_progress (
    owner_id TEXT NOT NULL,
    window_id TEXT NOT NULL,
    root_id TEXT NOT NULL,
    series_key TEXT NOT NULL,
    anchor_content_id TEXT NOT NULL,
    chapter TEXT,
    volume TEXT,
    release_id TEXT,
    node TEXT,
    mapping_revision TEXT NOT NULL,
    page_index INTEGER NOT NULL CHECK (page_index >= 0),
    page_count INTEGER NOT NULL CHECK (page_count > page_index),
    source_content_id TEXT NOT NULL,
    source_manifest TEXT NOT NULL,
    source_index INTEGER NOT NULL CHECK (source_index >= 0),
    occurrence_id TEXT,
    scroll_offset INTEGER CHECK (scroll_offset BETWEEN 0 AND 1000),
    revision INTEGER NOT NULL CHECK (revision > 0),
    completed INTEGER NOT NULL CHECK (completed IN (0, 1)),
    updated_at TEXT NOT NULL,
    PRIMARY KEY (owner_id, window_id)
) WITHOUT ROWID;
CREATE INDEX reader_mapped_latest ON reader_mapped_progress(owner_id, updated_at DESC);

CREATE TABLE reader_mapped_progress_event (
    owner_id TEXT NOT NULL,
    window_id TEXT NOT NULL,
    update_id TEXT NOT NULL,
    PRIMARY KEY (owner_id, window_id, update_id),
    FOREIGN KEY (owner_id, window_id) REFERENCES reader_mapped_progress(owner_id, window_id) ON DELETE CASCADE
) WITHOUT ROWID;
