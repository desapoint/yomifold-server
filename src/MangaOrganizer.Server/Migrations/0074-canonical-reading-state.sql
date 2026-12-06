-- Keep migrated evidence on its original chapter reference so mappings can still expose disagreements.
ALTER TABLE canonical_chapter_state ADD COLUMN imported_completed INTEGER CHECK (imported_completed IN (0, 1));
ALTER TABLE canonical_chapter_state ADD COLUMN imported_preferred_content_id TEXT;
