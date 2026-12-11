CREATE TABLE publication_release (
    id TEXT PRIMARY KEY,
    work_id TEXT NOT NULL REFERENCES catalog_work(id) ON DELETE CASCADE,
    revision INTEGER NOT NULL CHECK (revision > 0),
    retired INTEGER NOT NULL DEFAULT 0 CHECK (retired IN (0, 1))
) WITHOUT ROWID;
CREATE INDEX publication_release_work ON publication_release(work_id, id);

CREATE TABLE publication_release_revision (
    release_id TEXT NOT NULL REFERENCES publication_release(id) ON DELETE CASCADE,
    revision INTEGER NOT NULL CHECK (revision > 0),
    owner_id TEXT NOT NULL,
    saved_at TEXT NOT NULL,
    layout TEXT NOT NULL CHECK (json_valid(layout)),
    PRIMARY KEY (release_id, revision)
) WITHOUT ROWID;

CREATE TABLE publication_release_source (
    release_id TEXT NOT NULL REFERENCES publication_release(id) ON DELETE CASCADE,
    content_id TEXT NOT NULL REFERENCES library_content(id),
    PRIMARY KEY (release_id, content_id)
) WITHOUT ROWID;
CREATE INDEX publication_release_source_content ON publication_release_source(content_id, release_id);

CREATE TABLE publication_release_page (
    release_id TEXT NOT NULL REFERENCES publication_release(id) ON DELETE CASCADE,
    node TEXT NOT NULL,
    extra INTEGER NOT NULL CHECK (extra IN (0, 1)),
    ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
    content_id TEXT NOT NULL,
    manifest TEXT NOT NULL,
    page_index INTEGER NOT NULL CHECK (page_index >= 0),
    PRIMARY KEY (release_id, node, extra, ordinal),
    FOREIGN KEY(release_id, content_id) REFERENCES publication_release_source(release_id, content_id) ON DELETE CASCADE
) WITHOUT ROWID;
