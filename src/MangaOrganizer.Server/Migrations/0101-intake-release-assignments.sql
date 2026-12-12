CREATE TABLE import_publication_release_draft (
    file_id TEXT NOT NULL REFERENCES library_file(id) ON DELETE CASCADE,
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    choice TEXT NOT NULL CHECK (choice IN ('default', 'existing', 'new')),
    release_id TEXT,
    new_name TEXT,
    intent TEXT,
    owner_id TEXT NOT NULL,
    CHECK (
        (choice = 'default' AND release_id IS NULL AND new_name IS NULL AND intent IS NULL)
        OR (choice = 'existing' AND release_id IS NOT NULL AND new_name IS NULL AND intent IS NULL)
        OR (choice = 'new' AND release_id IS NULL AND new_name IS NOT NULL AND intent IS NOT NULL)
    ),
    PRIMARY KEY (file_id, content_id)
) WITHOUT ROWID;

CREATE TABLE publication_release_assignment (
    file_id TEXT NOT NULL REFERENCES library_file(id) ON DELETE CASCADE,
    content_id TEXT NOT NULL REFERENCES library_content(id) ON DELETE CASCADE,
    work_id TEXT NOT NULL REFERENCES catalog_work(id) ON DELETE CASCADE,
    release_id TEXT REFERENCES publication_release(id) ON DELETE SET NULL,
    PRIMARY KEY (file_id, content_id)
) WITHOUT ROWID;
CREATE INDEX publication_release_assignment_release ON publication_release_assignment(release_id, content_id);
CREATE INDEX publication_release_assignment_work ON publication_release_assignment(work_id, content_id);
