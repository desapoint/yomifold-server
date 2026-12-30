-- Evidence survives revocation. Never use it as authority.
CREATE TABLE extension_archive_intent (
    decision_id TEXT PRIMARY KEY,
    owner_id TEXT NOT NULL,
    package_name TEXT NOT NULL,
    source_id TEXT NOT NULL,
    remote_id TEXT NOT NULL,
    release_id TEXT NOT NULL,
    root_id TEXT NOT NULL,
    path_digest TEXT NOT NULL,
    receipt TEXT NOT NULL CHECK (json_valid(receipt) AND length(CAST(receipt AS BLOB)) BETWEEN 1 AND 65536),
    staged_file TEXT,
    staged_content TEXT,
    staged_chapter TEXT,
    recorded_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE(owner_id,package_name,source_id,remote_id,release_id)
) WITHOUT ROWID;
