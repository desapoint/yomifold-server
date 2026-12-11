ALTER TABLE reader_chapter_alignment ADD COLUMN chapter_manifest TEXT CHECK (chapter_manifest IS NULL OR length(chapter_manifest) = 64);
ALTER TABLE reader_chapter_alignment ADD COLUMN release_manifest TEXT CHECK (release_manifest IS NULL OR length(release_manifest) = 64);
ALTER TABLE yomi_chapter_slice ADD COLUMN manifest TEXT CHECK (manifest IS NULL OR length(manifest) = 64);
ALTER TABLE reading_progress ADD COLUMN manifest TEXT CHECK (manifest IS NULL OR length(manifest) = 64);
