CREATE TABLE volume_file_preference (
    owner_id TEXT NOT NULL,
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    work_id TEXT NOT NULL REFERENCES catalog_work(id) ON DELETE CASCADE,
    volume TEXT NOT NULL,
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    PRIMARY KEY (owner_id, root_id, work_id, volume)
) WITHOUT ROWID;

CREATE INDEX volume_file_preference_content ON volume_file_preference(content_id);
