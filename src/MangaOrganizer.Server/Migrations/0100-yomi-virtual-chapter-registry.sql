CREATE TABLE yomi_catalog_epoch (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    generation INTEGER NOT NULL
);
INSERT INTO yomi_catalog_epoch VALUES (1, 0);

CREATE TABLE yomi_catalog_projection (
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    series_key TEXT NOT NULL,
    generation INTEGER NOT NULL,
    page_policy INTEGER NOT NULL,
    chapters TEXT NOT NULL CHECK (json_valid(chapters)),
    PRIMARY KEY (root_id, series_key)
) WITHOUT ROWID;

CREATE TABLE yomi_virtual_chapter (
    root_id TEXT NOT NULL REFERENCES library_root(id) ON DELETE CASCADE,
    id TEXT NOT NULL,
    work_id TEXT NOT NULL REFERENCES catalog_work(id) ON DELETE CASCADE,
    series_key TEXT NOT NULL,
    content_id TEXT NOT NULL,
    canonical_id TEXT NOT NULL,
    manifest TEXT NOT NULL,
    page_policy INTEGER NOT NULL,
    first_page INTEGER NOT NULL CHECK (first_page >= 0),
    page_count INTEGER NOT NULL CHECK (page_count > 0),
    page_revision INTEGER NOT NULL CHECK (page_revision BETWEEN 1 AND 2147483647),
    legacy_unversioned INTEGER NOT NULL CHECK (legacy_unversioned IN (0, 1)),
    active INTEGER NOT NULL CHECK (active IN (0, 1)),
    PRIMARY KEY (root_id, id)
) WITHOUT ROWID;
CREATE INDEX yomi_virtual_chapter_work ON yomi_virtual_chapter(root_id, work_id, content_id);
