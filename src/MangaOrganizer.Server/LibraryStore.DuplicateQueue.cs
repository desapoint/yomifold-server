using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record DuplicateSeries(Guid RootId, string SeriesKey, string Title, long CandidateFiles);
internal sealed record DuplicateQueueFile(string FileId, string RelativePath, string[] Reasons);

internal sealed partial class LibraryStore
{
    private const string ScopedDuplicateCoverage = """
        WITH scoped AS (
            SELECT f.id, f.root_id, f.series_key, f.series_title, f.content_id, f.relative_path, f.volume_hint, f.chapter_hint
            FROM library_file_numbered f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.content_id IS NOT NULL AND ($root IS NULL OR f.root_id = $root)
                AND ($series IS NULL OR f.series_key = $series)
                AND ($scopedFile IS NULL OR f.id = $scopedFile)
        ), chapter_labels AS (
            SELECT f.id, f.root_id, f.series_key, c.chapter, c.volume
            FROM scoped f JOIN content_chapter c ON c.content_id = f.content_id
            UNION
            SELECT f.id, f.root_id, f.series_key, c.value, inferred.volume
            FROM scoped f JOIN active_inferred_volume_chapters inferred ON inferred.content_id = f.content_id, json_each(inferred.chapters) c
            WHERE NOT EXISTS(SELECT 1 FROM content_chapter manual WHERE manual.content_id = f.content_id)
            UNION
            SELECT f.id, f.root_id, f.series_key, f.chapter_hint, COALESCE(f.volume_hint, '') FROM scoped f
            WHERE f.chapter_hint IS NOT NULL
                AND NOT EXISTS(SELECT 1 FROM content_chapter manual WHERE manual.content_id = f.content_id)
                AND NOT EXISTS(SELECT 1 FROM active_inferred_volume_chapters inferred WHERE inferred.content_id = f.content_id)
        )
        """;

    private const string DuplicateReasons = ScopedDuplicateCoverage + """
        , resolved_chapters AS MATERIALIZED (
            SELECT DISTINCT label.id, label.root_id, label.series_key, ref.canonical_id
            FROM chapter_labels label JOIN chapter_location_work location ON location.id = label.id
            JOIN chapter_reference ref ON ref.work_key = location.work_key AND ref.source = ''
                AND ref.volume = label.volume AND ref.label = label.chapter
            WHERE NOT EXISTS (
                SELECT 1 FROM edition_volume_release release JOIN edition_volume_manifest manifest ON manifest.id = release.manifest_id
                WHERE release.content_id = location.content_id AND manifest.work_key = location.work_key AND manifest.volume = label.volume
            )
            UNION
            SELECT file.id, file.root_id, file.series_key, member.canonical_id
            FROM scoped file JOIN edition_volume_release release ON release.content_id = file.content_id
            JOIN chapter_edition_member member ON member.manifest_id = release.manifest_id
            JOIN chapter_location_work location ON location.id = file.id AND location.work_key = member.work_key
            WHERE EXISTS (SELECT 1 FROM chapter_labels label WHERE label.id = file.id AND label.volume = member.volume AND label.chapter = member.label)
        ), repeated_chapters AS (
            SELECT DISTINCT a.id FROM chapter_labels a JOIN chapter_labels b USING (root_id, series_key, chapter)
            WHERE a.id <> b.id AND (a.volume = b.volume OR a.volume = '' OR b.volume = '')
            UNION
            SELECT a.id FROM resolved_chapters a JOIN resolved_chapters b USING (root_id, series_key, canonical_id)
            WHERE a.id <> b.id
        ), files_with_chapter_labels AS MATERIALIZED (
            SELECT DISTINCT id FROM chapter_labels
        ), repeated_volumes AS (
            SELECT f.root_id, f.series_key, f.volume_hint FROM scoped f
            LEFT JOIN files_with_chapter_labels labels ON labels.id = f.id
            WHERE f.volume_hint IS NOT NULL AND f.chapter_hint IS NULL
            GROUP BY f.root_id, f.series_key, f.volume_hint HAVING COUNT(*) > 1
                AND MAX(labels.id IS NULL)
        ), reasons AS (
            SELECT f.id, 'bytes' AS reason FROM scoped f WHERE EXISTS(
                SELECT 1 FROM library_file copy JOIN library_folder folder ON folder.root_id = copy.root_id
                WHERE copy.content_id = f.content_id AND copy.id <> f.id)
            UNION
            SELECT id, 'chapter' FROM repeated_chapters
            UNION
            SELECT f.id, 'volume' FROM scoped f JOIN repeated_volumes USING (root_id, series_key, volume_hint)
            WHERE f.chapter_hint IS NULL
        )
        """;

    private static string DuplicateQueue(string? status) => DuplicateReasons + (status is null
        ? """
          , matching AS (SELECT DISTINCT id FROM reasons WHERE $kind IS NULL OR reason = $kind)
          """
        : DuplicateReviewStatuses + """
          , status_reasons AS (
              SELECT r.id, r.reason FROM reasons r JOIN scoped f ON f.id = r.id
              -- Look up each finding's status by its full group key on the inner side of the join.
              CROSS JOIN review_status s ON s.root_id = f.root_id AND s.series_key = f.series_key AND s.reason = r.reason
          WHERE s.status = $status
              AND ($status <> 'pending' OR r.reason = 'bytes' OR NOT EXISTS (
                  SELECT 1 FROM release_alternative a WHERE a.content_id = f.content_id AND
          """ + AlternativeScope + " AND a.evidence = " + AlternativeEvidence + """
              ))
          ), matching AS (SELECT DISTINCT id FROM status_reasons)
          """);

    public CatalogPage<DuplicateSeries> ReadDuplicateSeries(Guid? root, string? kind, string? status, string search, int offset, int limit)
    {
        using var database = OpenDatabase();
        RegisterTitleSearch(database);
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = DuplicateQueueCommand(database, transaction, root, null, kind, offset, limit, status);
        command.Parameters.AddWithValue("$search", search);
        command.CommandText = DuplicateQueue(status) + """
            , grouped AS MATERIALIZED (
                SELECT f.root_id, f.series_key, MIN(COALESCE(m.title, f.series_title, f.relative_path)) AS title, COUNT(*) AS files
                FROM scoped f JOIN matching USING (id)
                LEFT JOIN series_metadata_binding binding ON binding.root_id = f.root_id AND binding.series_key = f.series_key
                LEFT JOIN content_metadata cm ON cm.content_id = f.content_id
                LEFT JOIN series_metadata m ON m.id = COALESCE(binding.metadata_id, cm.metadata_id)
                WHERE $search = '' OR title_contains(COALESCE(m.title, f.series_title, f.relative_path), $search)
                    OR title_contains(COALESCE(f.series_title, ''), $search)
                GROUP BY f.root_id, f.series_key
            ), series_page AS (
                SELECT * FROM grouped
                ORDER BY title COLLATE NOCASE, root_id, series_key LIMIT $limit OFFSET $offset
            ), series_total AS (SELECT COUNT(*) AS total FROM grouped)
            SELECT page.root_id, page.series_key, page.title, page.files, series_total.total
            FROM series_total LEFT JOIN series_page page ON 1
            ORDER BY page.title COLLATE NOCASE, page.root_id, page.series_key;
            """;
        // The total is present even when the requested page is empty.
        long total = 0;
        var rows = new List<DuplicateSeries>(limit);
        using var result = command.ExecuteReader();
        while (result.Read())
        {
            total = result.GetInt64(4);
            if (result.IsDBNull(0)) break;
            rows.Add(new(result.GetGuid(0), result.GetString(1), result.GetString(2), result.GetInt64(3)));
        }
        return new(total, rows);
    }

    public CatalogPage<DuplicateQueueFile> ReadDuplicateQueue(Guid root, string series, string? kind, string? status, int offset, int limit)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = DuplicateQueueCommand(database, transaction, root, series, kind, offset, limit, status);
        var matchingReasons = status is null ? "reasons" : "status_reasons";
        command.CommandText = DuplicateQueue(status) + $"""
            , file_page AS (
                SELECT f.id, f.relative_path FROM scoped f JOIN matching USING (id)
                ORDER BY f.relative_path, f.id LIMIT $limit OFFSET $offset
            ), file_total AS (SELECT COUNT(*) AS total FROM matching)
            SELECT page.id, page.relative_path, (SELECT group_concat(reason) FROM {matchingReasons} WHERE id = page.id),
                file_total.total
            FROM file_total LEFT JOIN file_page page ON 1
            ORDER BY page.relative_path, page.id;
            """;
        long total = 0;
        var rows = new List<DuplicateQueueFile>(limit);
        using var result = command.ExecuteReader();
        while (result.Read())
        {
            total = result.GetInt64(3);
            if (result.IsDBNull(0)) break;
            rows.Add(new(result.GetString(0), result.GetString(1), result.GetString(2).Split(',')));
        }
        return new(total, rows);
    }

    public IReadOnlyList<DuplicateFile> ReadDuplicateGroup(Guid root, string series, string? kind, string? status)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = DuplicateQueueCommand(database, transaction, root, series, kind, 0, 0, status);
        var reasons = status is null ? "reasons" : "status_reasons";
        command.CommandText = DuplicateQueue(status) + $$"""
            , matching_bytes AS (
                SELECT DISTINCT s.content_id FROM scoped s JOIN matching m ON s.id = m.id
                JOIN {{reasons}} r ON s.id = r.id
                WHERE r.reason = 'bytes' AND ($kind IS NULL OR $kind = 'bytes')
            ), locations AS (
                SELECT id FROM matching
                UNION
                SELECT f.id FROM library_file f JOIN matching_bytes bytes ON f.content_id = bytes.content_id
            )
            SELECT {{DuplicateColumns}} {{DuplicateSources}}
            JOIN locations location ON location.id = f.id
            ORDER BY f.root_id <> $root, folder.path, f.relative_path, f.id;
            """;
        var files = new List<DuplicateFile>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read()) files.Add(ReadDuplicateRow(rows));
        }
        var canonical = ReadDuplicateCanonicalCoverage(database, transaction, root, series);
        return files.Select(file => WithDuplicateCoverage(command, file, file.RootId == root ? canonical : null)).ToArray();
    }

    private static SqliteCommand DuplicateQueueCommand(SqliteConnection database, SqliteTransaction transaction, Guid? root,
        string? series, string? kind, int offset, int limit, string? status = null)
    {
        var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", (object?)root ?? DBNull.Value);
        command.Parameters.AddWithValue("$series", (object?)series ?? DBNull.Value);
        command.Parameters.AddWithValue("$scopedFile", DBNull.Value);
        command.Parameters.AddWithValue("$kind", (object?)kind ?? DBNull.Value);
        command.Parameters.AddWithValue("$offset", offset);
        command.Parameters.AddWithValue("$limit", limit);
        if (status is not null)
        {
            RegisterReviewFingerprint(database);
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$snapshot", false);
        }
        return command;
    }
}
