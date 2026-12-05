ALTER TABLE library_folder ADD COLUMN import_revision INTEGER NOT NULL DEFAULT 0;
ALTER TABLE library_file ADD COLUMN refresh_import_evidence INTEGER NOT NULL DEFAULT 0;
