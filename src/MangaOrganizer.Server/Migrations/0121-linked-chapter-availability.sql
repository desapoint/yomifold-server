CREATE TABLE extension_chapter_snapshot (
    package_name TEXT NOT NULL,
    source_id TEXT NOT NULL,
    remote_id TEXT NOT NULL,
    package_sha256 TEXT NOT NULL,
    refreshed_at TEXT NOT NULL,
    partial INTEGER NOT NULL CHECK (partial IN (0,1)),
    releases TEXT NOT NULL CHECK (json_valid(releases) AND json_array_length(releases) <= 200),
    PRIMARY KEY(package_name,source_id,remote_id),
    FOREIGN KEY(package_name,source_id,remote_id) REFERENCES extension_work_link(package_name,source_id,remote_id)
) WITHOUT ROWID;
