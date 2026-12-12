CREATE TABLE reader_release_policy (
    owner_id TEXT NOT NULL,
    work_id TEXT NOT NULL REFERENCES catalog_work(id) ON DELETE CASCADE,
    release_id TEXT REFERENCES publication_release(id) ON DELETE SET NULL,
    fallback TEXT NOT NULL DEFAULT 'strict' CHECK (fallback IN ('strict', 'verified', 'priority')),
    priority_order TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(priority_order)),
    PRIMARY KEY (owner_id, work_id)
) WITHOUT ROWID;

CREATE INDEX reader_release_policy_release ON reader_release_policy(release_id);
