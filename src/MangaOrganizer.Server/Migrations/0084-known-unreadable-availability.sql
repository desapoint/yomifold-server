-- Page count zero is existing scan evidence that a content identity has no
-- supported image pages. Both read models now depend on this distinction.
-- Keep migration 0083 immutable for existing development databases.
DROP TRIGGER chapter_availability_archive_pages;
CREATE TRIGGER chapter_availability_archive_pages AFTER UPDATE OF archive_page_count ON library_content
WHEN OLD.archive_page_count IS NOT NEW.archive_page_count
BEGIN
    INSERT INTO cover_reading_invalidate
        SELECT DISTINCT work_key, NULL FROM cover_reading_content_work WHERE content_id = NEW.id;
END;

-- The old projections treated a supported file extension as sufficient even
-- when the recorded page count was zero. Rebuild only derived summaries.
DELETE FROM chapter_availability_summary;
DELETE FROM cover_reading_summary;
