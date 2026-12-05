CREATE TABLE import_series_draft (
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    series_key TEXT NOT NULL,
    revision TEXT NOT NULL,
    draft TEXT NOT NULL CHECK (json_valid(draft)),
    provider_snapshots TEXT NOT NULL CHECK (json_valid(provider_snapshots)),
    PRIMARY KEY (root_id, series_key)
) WITHOUT ROWID;

CREATE TABLE import_file_coverage (
    file_id TEXT NOT NULL REFERENCES library_file(id) ON DELETE CASCADE,
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    volume TEXT NOT NULL,
    chapters TEXT NOT NULL CHECK (json_valid(chapters)),
    whole_volume INTEGER NOT NULL,
    PRIMARY KEY (file_id, content_id)
) WITHOUT ROWID;

CREATE TABLE import_release_draft (
    file_id TEXT NOT NULL REFERENCES library_file(id) ON DELETE CASCADE,
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    tags TEXT NOT NULL CHECK (json_valid(tags)),
    evidence TEXT CHECK (evidence IS NULL OR json_valid(evidence)),
    PRIMARY KEY (file_id, content_id)
) WITHOUT ROWID;
