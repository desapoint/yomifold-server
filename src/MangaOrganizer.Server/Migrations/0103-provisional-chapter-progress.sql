CREATE TABLE provisional_chapter_number (
    work_key TEXT NOT NULL,
    slot INTEGER NOT NULL CHECK (slot >= 1),
    shift INTEGER NOT NULL,
    label TEXT,
    PRIMARY KEY (work_key, slot)
) WITHOUT ROWID;

CREATE TABLE provisional_chapter_read (
    owner_id TEXT NOT NULL,
    work_key TEXT NOT NULL,
    slot INTEGER NOT NULL CHECK (slot >= 1),
    PRIMARY KEY (owner_id, work_key, slot)
) WITHOUT ROWID;
