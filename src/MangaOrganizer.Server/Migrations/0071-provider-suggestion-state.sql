-- Keep legacy cached candidates; rescan incomplete legacy lookups against the current provider policy.
ALTER TABLE metadata_suggestion ADD COLUMN lookup_state TEXT;
ALTER TABLE metadata_suggestion ADD COLUMN lookup_failed INTEGER NOT NULL DEFAULT 0 CHECK (lookup_failed IN (0, 1));
