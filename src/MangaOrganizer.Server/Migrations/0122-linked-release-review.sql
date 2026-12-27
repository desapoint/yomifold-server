CREATE TABLE extension_chapter_match (
    package_name TEXT NOT NULL,
    source_id TEXT NOT NULL,
    remote_id TEXT NOT NULL,
    release_id TEXT NOT NULL,
    package_sha256 TEXT NOT NULL,
    release_json TEXT NOT NULL CHECK (json_valid(release_json)),
    chapter_id TEXT NOT NULL REFERENCES canonical_chapter(id) ON DELETE CASCADE,
    reviewed_at TEXT NOT NULL,
    PRIMARY KEY(package_name,source_id,remote_id,release_id),
    FOREIGN KEY(package_name,source_id,remote_id)
        REFERENCES extension_chapter_snapshot(package_name,source_id,remote_id) ON DELETE CASCADE
) WITHOUT ROWID;
CREATE INDEX extension_match_target ON extension_chapter_match(chapter_id);
