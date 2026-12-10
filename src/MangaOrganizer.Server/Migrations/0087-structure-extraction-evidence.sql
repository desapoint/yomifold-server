-- Intrinsic observations belong to verified content, independently of catalog association.
CREATE TABLE structure_archive_extraction (
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    extractor_revision INTEGER NOT NULL CHECK (extractor_revision > 0),
    page_revision INTEGER NOT NULL CHECK (page_revision > 0),
    observed_at TEXT NOT NULL,
    evidence TEXT NOT NULL CHECK (length(CAST(evidence AS BLOB)) <= 1048576 AND json_valid(evidence)
        AND json_type(evidence) = 'object'),
    PRIMARY KEY (content_id, extractor_revision, page_revision)
) WITHOUT ROWID;
