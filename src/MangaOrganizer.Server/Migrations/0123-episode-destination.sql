CREATE TABLE IF NOT EXISTS extension_episode_destination (
    package_name TEXT NOT NULL,
    source_id TEXT NOT NULL,
    remote_id TEXT NOT NULL,
    release_id TEXT NOT NULL,
    owner_id TEXT NOT NULL,
    work_id TEXT NOT NULL,
    signer TEXT NOT NULL,
    package_sha256 TEXT NOT NULL,
    release_json TEXT NOT NULL CHECK (json_valid(release_json)),
    root_id TEXT NOT NULL REFERENCES library_folder(root_id) ON DELETE CASCADE,
    path_digest TEXT NOT NULL,
    decision_id TEXT NOT NULL UNIQUE,
    approved_at TEXT NOT NULL,
    PRIMARY KEY(package_name,source_id,remote_id,release_id,owner_id),
    FOREIGN KEY(package_name,source_id,remote_id)
        REFERENCES extension_chapter_snapshot(package_name,source_id,remote_id) ON DELETE CASCADE
) WITHOUT ROWID;

CREATE TRIGGER IF NOT EXISTS extension_episode_folder_changed
AFTER UPDATE OF path,kind,managed ON library_folder
WHEN NEW.path <> OLD.path OR NEW.kind <> OLD.kind OR NEW.managed <> OLD.managed
BEGIN
    DELETE FROM extension_episode_destination WHERE root_id=OLD.root_id;
END;
