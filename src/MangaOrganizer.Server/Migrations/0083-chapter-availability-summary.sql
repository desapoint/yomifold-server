-- Rebuildable, owner-independent published availability read model.
-- Only canonical evidence determines counts. Never persist owner reading state here.
CREATE TABLE chapter_availability_summary (
    id INTEGER PRIMARY KEY,
    root_id TEXT NOT NULL,
    series_key TEXT NOT NULL,
    member_keys TEXT NOT NULL CHECK (json_valid(member_keys)),
    member_works TEXT NOT NULL CHECK (json_valid(member_works)),
    reported_volumes INTEGER NOT NULL,
    identified_count INTEGER NOT NULL CHECK (identified_count >= 0),
    owned_count INTEGER NOT NULL CHECK (owned_count >= 0),
    readable_count INTEGER NOT NULL CHECK (readable_count >= 0),
    missing_count INTEGER NOT NULL CHECK (missing_count >= 0),
    unavailable_count INTEGER NOT NULL CHECK (unavailable_count >= 0),
    unresolved_count INTEGER NOT NULL CHECK (unresolved_count >= 0),
    all_chapters_mapped INTEGER NOT NULL CHECK (all_chapters_mapped IN (0, 1)),
    volume_slots INTEGER NOT NULL CHECK (volume_slots >= 0),
    page_sum INTEGER,
    refreshed_at TEXT NOT NULL,
    UNIQUE (root_id, series_key)
);
CREATE INDEX chapter_availability_summary_owned ON chapter_availability_summary(root_id, owned_count, series_key);

CREATE TABLE chapter_availability_dependency (
    summary_id INTEGER NOT NULL REFERENCES chapter_availability_summary(id) ON DELETE CASCADE,
    work_key TEXT NOT NULL,
    PRIMARY KEY (work_key, summary_id)
) WITHOUT ROWID;
CREATE INDEX chapter_availability_dependency_summary ON chapter_availability_dependency(summary_id);

-- The server's legacy connection configuration does not explicitly enable
-- foreign_keys; clean up even on connections without FK enforcement.
CREATE TRIGGER chapter_availability_summary_delete AFTER DELETE ON chapter_availability_summary
BEGIN
    DELETE FROM chapter_availability_dependency WHERE summary_id = OLD.id;
END;

-- Use the existing shared work invalidation event. Reading marks and progress
-- have an owner_id and must not evict the owner-independent availability model.
CREATE TRIGGER chapter_availability_invalidate_work INSTEAD OF INSERT ON cover_reading_invalidate
WHEN NEW.owner_id IS NULL
BEGIN
    DELETE FROM chapter_availability_summary
    WHERE id IN (SELECT summary_id FROM chapter_availability_dependency WHERE work_key = NEW.work_key);
END;

CREATE TRIGGER chapter_availability_root_availability AFTER UPDATE OF state ON library_root
WHEN (NEW.state = 'unavailable') <> (OLD.state = 'unavailable')
BEGIN
    DELETE FROM chapter_availability_summary WHERE root_id = NEW.id;
END;
CREATE TRIGGER chapter_availability_root_removed AFTER DELETE ON library_root
BEGIN
    DELETE FROM chapter_availability_summary WHERE root_id = OLD.id;
END;
CREATE TRIGGER chapter_availability_folder_role AFTER UPDATE OF kind ON library_folder
WHEN (NEW.kind IN ('library', 'both')) <> (OLD.kind IN ('library', 'both'))
BEGIN
    DELETE FROM chapter_availability_summary WHERE root_id = NEW.root_id;
END;
CREATE TRIGGER chapter_availability_folder_removed AFTER DELETE ON library_folder
BEGIN
    DELETE FROM chapter_availability_summary WHERE root_id = OLD.root_id;
END;

-- Additional facts used by this projection but not by the old reading-card cache.
CREATE TRIGGER chapter_availability_archive_pages AFTER UPDATE OF archive_page_count ON library_content
WHEN OLD.archive_page_count IS NOT NEW.archive_page_count
BEGIN
    DELETE FROM chapter_availability_summary WHERE id IN (
        SELECT dependency.summary_id FROM chapter_availability_dependency dependency
        JOIN cover_reading_content_work content ON content.work_key = dependency.work_key
        WHERE content.content_id = NEW.id);
END;
CREATE TRIGGER chapter_availability_chapter_kind AFTER UPDATE OF kind ON canonical_chapter
WHEN OLD.kind IS NOT NEW.kind
BEGIN
    INSERT INTO cover_reading_invalidate SELECT OLD.work_key, NULL UNION SELECT NEW.work_key, NULL;
END;
CREATE TRIGGER chapter_availability_alignment_insert AFTER INSERT ON reader_chapter_alignment
BEGIN
    INSERT INTO cover_reading_invalidate
        SELECT work_key, NULL FROM canonical_chapter WHERE id = NEW.chapter_id
        UNION SELECT work_key, NULL FROM cover_reading_content_work
        WHERE content_id IN (NEW.chapter_content_id, NEW.release_content_id);
END;
CREATE TRIGGER chapter_availability_alignment_update AFTER UPDATE OF chapter_id, chapter_content_id, release_content_id, page_revision ON reader_chapter_alignment
WHEN OLD.chapter_id IS NOT NEW.chapter_id OR OLD.chapter_content_id IS NOT NEW.chapter_content_id
    OR OLD.release_content_id IS NOT NEW.release_content_id OR OLD.page_revision IS NOT NEW.page_revision
BEGIN
    INSERT INTO cover_reading_invalidate
        SELECT work_key, NULL FROM canonical_chapter WHERE id IN (OLD.chapter_id, NEW.chapter_id)
        UNION SELECT work_key, NULL FROM cover_reading_content_work
        WHERE content_id IN (OLD.chapter_content_id, OLD.release_content_id, NEW.chapter_content_id, NEW.release_content_id);
END;
CREATE TRIGGER chapter_availability_alignment_delete AFTER DELETE ON reader_chapter_alignment
BEGIN
    INSERT INTO cover_reading_invalidate
        SELECT work_key, NULL FROM canonical_chapter WHERE id = OLD.chapter_id
        UNION SELECT work_key, NULL FROM cover_reading_content_work
        WHERE content_id IN (OLD.chapter_content_id, OLD.release_content_id);
END;
