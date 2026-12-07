ALTER TABLE maintenance_reset RENAME TO previous_maintenance_reset;

CREATE TABLE maintenance_reset (
    id TEXT PRIMARY KEY,
    owner_id TEXT NOT NULL,
    level TEXT NOT NULL CHECK (level IN ('catalog', 'progress', 'configuration', 'library')),
    affected TEXT NOT NULL CHECK (json_valid(affected)),
    backup_directory TEXT NOT NULL,
    completed_at TEXT NOT NULL
);

INSERT INTO maintenance_reset (id, owner_id, level, affected, backup_directory, completed_at)
SELECT id, owner_id, level, affected, backup_directory, completed_at FROM previous_maintenance_reset;

DROP TABLE previous_maintenance_reset;
