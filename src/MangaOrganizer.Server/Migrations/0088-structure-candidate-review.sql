-- The proposal is evidence. Canonical links and reader slices have separate owners.
CREATE UNIQUE INDEX structure_path_snapshot_root_identity ON structure_path_snapshot(root_id, id);

CREATE TABLE structure_candidate_group (
    id TEXT NOT NULL PRIMARY KEY,
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    location_id TEXT NOT NULL,
    snapshot_id TEXT NOT NULL,
    group_key TEXT NOT NULL COLLATE BINARY,
    revision INTEGER NOT NULL CHECK (revision > 0),
    observed_at TEXT NOT NULL,
    proposal TEXT NOT NULL CHECK (length(CAST(proposal AS BLOB)) <= 262144 AND json_valid(proposal) AND json_type(proposal) = 'object'),
    UNIQUE(root_id, location_id, group_key, revision),
    UNIQUE(root_id, id),
    FOREIGN KEY(root_id, snapshot_id) REFERENCES structure_path_snapshot(root_id, id)
);
CREATE INDEX structure_candidate_group_snapshot ON structure_candidate_group(root_id, snapshot_id);

CREATE TABLE structure_candidate_lookup (
    root_id TEXT NOT NULL,
    group_id TEXT NOT NULL,
    kind INTEGER NOT NULL CHECK (kind IN (0, 1)),
    lookup_key TEXT NOT NULL COLLATE BINARY,
    PRIMARY KEY(root_id, group_id, kind, lookup_key),
    FOREIGN KEY(root_id, group_id) REFERENCES structure_candidate_group(root_id, id) ON DELETE CASCADE
) WITHOUT ROWID;
CREATE INDEX structure_candidate_lookup_key ON structure_candidate_lookup(root_id, kind, lookup_key, group_id);

CREATE TABLE structure_candidate_review (
    root_id TEXT NOT NULL,
    group_id TEXT NOT NULL,
    version INTEGER NOT NULL CHECK (version > 0),
    operation_id TEXT NOT NULL,
    actor_id TEXT NOT NULL,
    decided_at TEXT NOT NULL,
    action INTEGER NOT NULL CHECK (action BETWEEN 0 AND 4),
    disposition INTEGER NOT NULL CHECK (disposition BETWEEN 0 AND 3),
    candidate_id TEXT,
    undo_version INTEGER,
    PRIMARY KEY(root_id, group_id, version),
    UNIQUE(root_id, group_id, operation_id),
    FOREIGN KEY(root_id, group_id) REFERENCES structure_candidate_group(root_id, id) ON DELETE CASCADE,
    FOREIGN KEY(root_id, group_id, undo_version) REFERENCES structure_candidate_review(root_id, group_id, version),
    CHECK ((candidate_id IS NOT NULL) = (disposition IN (1, 2))),
    CHECK ((undo_version IS NOT NULL) = (action = 4)),
    CHECK (undo_version IS NULL OR undo_version < version)
) WITHOUT ROWID;
