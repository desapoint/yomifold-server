CREATE TABLE mihon_release_export (
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    work_id TEXT NOT NULL REFERENCES catalog_work(id) ON DELETE CASCADE,
    release_id TEXT NOT NULL REFERENCES publication_release(id) ON DELETE CASCADE,
    series_key TEXT NOT NULL,
    sort_order TEXT NOT NULL CHECK (sort_order IN ('layout', 'number')),
    numbering TEXT NOT NULL CHECK (numbering IN ('release', 'sequential')),
    PRIMARY KEY (root_id, work_id)
) WITHOUT ROWID;
CREATE INDEX mihon_release_export_layout ON mihon_release_export(release_id, root_id);

CREATE TABLE mihon_release_entry (
    id TEXT PRIMARY KEY,
    release_id TEXT NOT NULL REFERENCES publication_release(id) ON DELETE CASCADE,
    node TEXT NOT NULL
) WITHOUT ROWID;
CREATE INDEX mihon_release_entry_layout ON mihon_release_entry(release_id, id);
