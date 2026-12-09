-- Publication declarations are distinct from historical reading marks.
-- Reuse the durable chapter reference; never relabel or delete existing IDs.
CREATE TABLE chapter_publication_declaration (
    reference_id TEXT PRIMARY KEY REFERENCES canonical_chapter(id) ON DELETE CASCADE,
    declared_by TEXT NOT NULL,
    active INTEGER NOT NULL CHECK (active IN (0, 1)),
    revision INTEGER NOT NULL CHECK (revision > 0),
    updated_at TEXT NOT NULL
) WITHOUT ROWID;

CREATE TRIGGER cover_reading_chapter_declaration_insert AFTER INSERT ON chapter_publication_declaration
BEGIN
    INSERT INTO cover_reading_invalidate SELECT work_key, NULL FROM canonical_chapter WHERE id = NEW.reference_id;
END;
CREATE TRIGGER cover_reading_chapter_declaration_update AFTER UPDATE OF active ON chapter_publication_declaration
WHEN OLD.active <> NEW.active
BEGIN
    INSERT INTO cover_reading_invalidate SELECT work_key, NULL FROM canonical_chapter WHERE id = NEW.reference_id;
END;
CREATE TRIGGER cover_reading_chapter_declaration_delete AFTER DELETE ON chapter_publication_declaration
BEGIN
    INSERT INTO cover_reading_invalidate SELECT work_key, NULL FROM canonical_chapter WHERE id = OLD.reference_id;
END;

-- Previous cached counts were based on reported integer slots.
DELETE FROM cover_reading_summary;
