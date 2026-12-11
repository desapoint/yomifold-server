using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static void PublishArchiveEvidence(SqliteCommand command)
    {
        command.Parameters.AddWithValue("$extractor", ArchiveStructureExtractor.Revision);
        command.Parameters.AddWithValue("$page", BookReader.PageRevision);
        command.CommandText = """
            CREATE TEMP TABLE scan_publication_sources AS
            SELECT f.id, f.relative_path, f.extension, f.size, f.modified_at, f.content_id, c.sha256, f.series_key,
                f.series_title, f.volume_hint, f.chapter_hint, f.scan_chapters, f.scan_chapter_source,
                CASE WHEN length(f.relative_path) BETWEEN 1 AND 32768 AND instr(f.relative_path, char(0)) = 0
                    AND instr('/' || f.relative_path || '/', '//') = 0
                    AND instr('/' || f.relative_path || '/', '/./') = 0 AND instr('/' || f.relative_path || '/', '/../') = 0
                    THEN staged.directory END AS folder_path,
                EXISTS(SELECT 1 FROM file_association_review review WHERE review.file_id = f.id AND review.content_id = f.content_id) AS reviewed
            FROM library_file f JOIN scan_file staged ON staged.relative_path = f.relative_path
            LEFT JOIN library_content c ON c.id = f.content_id
            LEFT JOIN structure_current_path_snapshot current ON current.root_id = f.root_id AND current.location_id = f.id
            WHERE f.root_id = $id AND current.id IS NULL;

            INSERT INTO structure_folder_context(root_id, relative_path, parent_path, raw_component, source, completeness)
            VALUES ($id, '', NULL, '', 'scan', 'unknown') ON CONFLICT(root_id, relative_path) DO NOTHING;
            WITH RECURSIVE ancestors(path, parent, component, rest) AS (
                SELECT '', NULL, '', folder_path FROM scan_publication_sources WHERE folder_path <> ''
                UNION
                SELECT CASE WHEN path = '' THEN '' ELSE path || '/' END ||
                        CASE WHEN instr(rest, '/') = 0 THEN rest ELSE substr(rest, 1, instr(rest, '/') - 1) END,
                    path,
                    CASE WHEN instr(rest, '/') = 0 THEN rest ELSE substr(rest, 1, instr(rest, '/') - 1) END,
                    CASE WHEN instr(rest, '/') = 0 THEN '' ELSE substr(rest, instr(rest, '/') + 1) END
                FROM ancestors WHERE rest <> ''
            )
            INSERT INTO structure_folder_context(root_id, relative_path, parent_path, raw_component, source, completeness)
            SELECT DISTINCT $id, path, parent, component, 'scan', 'unknown' FROM ancestors WHERE path <> ''
            ON CONFLICT(root_id, relative_path) DO NOTHING;

            INSERT INTO structure_path_snapshot(root_id, location_id, live_file_id, observed_content_id, observed_sha256,
                folder_id, revision, relative_path, extension, size, modified_at, source, path_state, observed_at,
                legacy_series_key, legacy_series_title, legacy_volume_hint, legacy_chapter_hint, legacy_scan_chapters,
                legacy_scan_source, legacy_file_review)
            SELECT $id, f.id, f.id, f.content_id, f.sha256, folder.id,
                COALESCE((SELECT MAX(revision) FROM structure_path_snapshot last WHERE last.root_id = $id AND last.location_id = f.id), 0) + 1,
                f.relative_path, f.extension, f.size, f.modified_at, 'scan', CASE WHEN folder.id IS NULL THEN 'unresolved' ELSE 'indexed' END,
                $now, f.series_key, f.series_title, f.volume_hint, f.chapter_hint, f.scan_chapters, f.scan_chapter_source, f.reviewed
            FROM scan_publication_sources f LEFT JOIN structure_folder_context folder
                ON folder.root_id = $id AND folder.relative_path = f.folder_path;

            INSERT INTO structure_archive_extraction (content_id, extractor_revision, page_revision, observed_at, evidence)
            SELECT content.id, $extractor, $page, $now, staged.evidence
            FROM scan_archive_extraction staged JOIN library_content content ON content.sha256 = staged.sha256
            WHERE staged.evidence IS NOT NULL AND EXISTS(SELECT 1 FROM structure_current_path_snapshot current
                WHERE current.root_id = $id AND current.observed_content_id = content.id AND current.path_state = 'indexed')
            ON CONFLICT(content_id, extractor_revision, page_revision) DO NOTHING;

            INSERT INTO reader_page_manifest(content_id, page_revision, fingerprint, pages)
            SELECT content.id, $page, staged.manifest_fingerprint, staged.manifest_pages
            FROM scan_archive_extraction staged JOIN library_content content ON content.sha256 = staged.sha256
            WHERE EXISTS(SELECT 1 FROM library_file file
                WHERE file.root_id = $id AND file.content_id = content.id)
            ON CONFLICT(content_id, page_revision) DO UPDATE SET fingerprint = excluded.fingerprint, pages = excluded.pages
            WHERE reader_page_manifest.fingerprint IS NULL AND excluded.fingerprint IS NOT NULL;
            """;
        command.ExecuteNonQuery();
    }
}
