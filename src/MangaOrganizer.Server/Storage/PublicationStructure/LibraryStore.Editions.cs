using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ChapterRelease(string ContentId, string RelativePath, string Format, int? PageIndex, int? PageCount,
    bool UnresolvedVolume = false, bool Preferred = false, bool OpenWholeFile = false);
internal sealed record EditionVolume(string Id, string Edition, string Volume, string[] Chapters, string[] ContentIds,
    string[] Available, string State, bool AbsoluteNumbering, string Revision);
internal sealed record EditionVolumeChange(string? Edition, string? Volume, string[]? Chapters, string[]? ContentIds, string? FullVolumeContentId, bool? AbsoluteNumbering = null);

internal sealed partial class LibraryStore
{
    private const string GroupVolumeMatch = """
        ((f.volume_hint = $volume AND NOT EXISTS(SELECT 1 FROM content_chapter manual WHERE manual.content_id = f.content_id))
            OR EXISTS(SELECT 1 FROM covered c WHERE c.volume = $volume AND c.content_id = f.content_id)
            OR EXISTS(SELECT 1 FROM edition_volume_release e JOIN edition_volume_manifest m ON m.id = e.manifest_id
                WHERE m.work_key IN (
        """ + " " + GroupWorkKeys + """
                ) AND m.volume = $volume AND e.content_id = f.content_id))
        """;

    private static string GroupVolumeArchives =>
        IndexedVolumeArchives("library_file_numbered", "f.root_id = $root AND " + GroupSeriesKeys);

    private static string IndexedVolumeArchives(string source, string scope) => $$"""
        SELECT f.volume_hint AS volume, f.content_id FROM {{source}} f
        WHERE {{scope}} AND f.content_id IS NOT NULL
            AND f.volume_hint IS NOT NULL AND f.chapter_hint IS NULL
            AND NOT EXISTS(SELECT 1 FROM covered c WHERE c.content_id = f.content_id AND c.volume <> f.volume_hint)
        UNION
        SELECT volume, content_id FROM covered WHERE volume <> ''
        GROUP BY volume, content_id HAVING COUNT(DISTINCT chapter) > 1
        """;

    // A stored zero page count is explicit evidence from the existing scan,
    // unlike NULL (not inspected). Keep the asset and identity in coverage,
    // but do not advertise a known zero-page location as a readable release.
    private const string ReadableLocation = """
        r.state <> 'unavailable' AND f.content_id IS NOT NULL
            AND f.extension IN ('cbz', 'zip', 'cbr', 'rar', 'cb7', '7z', 'pdf', 'epub', 'images')
            AND NOT EXISTS (SELECT 1 FROM library_content inspected
                WHERE inspected.id = f.content_id AND inspected.archive_page_count = 0)
        """;

    private const string ReadableGroupFiles = $$"""
        SELECT f.content_id, f.relative_path, f.extension FROM library_file f JOIN library_root r ON r.id = f.root_id
        WHERE f.root_id = $root AND {{GroupSeriesKeys}} AND {{ReadableLocation}}
        """;

    private static void AddWorkKey(SqliteCommand command, Guid root)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var metadataId = command.ExecuteScalar() as string;
        var group = ReadSeriesGroup(command);
        var localKey = $"{root:D}/{group[0]}";
        var work = metadataId ?? localKey;
        var workKeys = group.Select(key => $"{root:D}/{key}").ToHashSet(StringComparer.Ordinal);
        workKeys.Add(work);
        if (metadataId is not null)
        {
            command.Parameters.AddWithValue("$identity", metadataId);
            command.CommandText = "SELECT previous_id FROM series_identity_alias WHERE series_id = $identity;";
            using var aliases = command.ExecuteReader();
            while (aliases.Read()) workKeys.Add(aliases.GetString(0));
        }

        command.CommandText = """
            SELECT work.work_id, alias.work_key FROM catalog_work_alias work
            JOIN catalog_work_alias alias ON alias.work_id = work.work_id
            WHERE work.work_key = $activeIdentity;
            """;
        command.Parameters.AddWithValue("$activeIdentity", work);
        string? workId = null;
        using (var aliases = command.ExecuteReader())
        {
            while (aliases.Read())
            {
                workId = aliases.GetString(0);
                workKeys.Add(aliases.GetString(1));
            }
        }

        command.Parameters.AddWithValue("$workId", (object?)workId ?? DBNull.Value);
        command.Parameters.AddWithValue("$localWork", localKey);
        command.Parameters.AddWithValue("$work", work);
        command.Parameters.AddWithValue("$workKeys", JsonSerializer.Serialize(workKeys));
    }

    public IReadOnlyList<ChapterRelease>? ReadChapterReleases(Guid root, string series, string volume, string chapter, Guid owner, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return null;

        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$volume", volume);
        command.Parameters.AddWithValue("$chapter", chapter);
        command.Parameters.AddWithValue("$owner", owner);
        return ResolveChapterTuple(command) is { } canonical
            ? CanonicalChapterReleases(command, canonical, published)
            : [];
    }

    public IReadOnlyList<ChapterRelease>? ReadVolumeReleases(Guid root, string series, string volume, Guid owner, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return null;
        AddWorkKey(command, root);
        return ReadVolumeReleases(command, volume, owner, published);
    }

    private static IReadOnlyList<ChapterRelease> ReadVolumeReleases(SqliteCommand command, string volume, Guid owner, bool published)
    {
        command.Parameters.AddWithValue("$volume", volume);
        command.Parameters.AddWithValue("$owner", owner);
        command.CommandText = "WITH covered AS (" + ScopedGroupCoverage(published) + "), volume_archive AS (" + GroupVolumeArchives
            + "), readable AS (" + ReadableGroupFiles + SeriesVisibility(published) + $$"""
            )
            SELECT f.content_id, MIN(f.relative_path), f.extension, {{ReaderDisplayPageIndex("f.content_id", "p.page_index", "visibility")}},
                COALESCE(visibility.visible_count, p.page_count, content.archive_page_count),
                NOT EXISTS(SELECT 1 FROM covered c WHERE c.content_id = f.content_id AND c.volume = $volume),
                COALESCE(preference.content_id = f.content_id, 0),
                COALESCE(content.manual_volume = $volume, 0)
            FROM volume_archive a JOIN readable f ON f.content_id = a.content_id
            JOIN library_content content ON content.id = f.content_id
            LEFT JOIN active_reader_review_projection visibility ON visibility.content_id = f.content_id
            LEFT JOIN reading_progress p ON p.content_id = f.content_id AND p.owner_id = $owner
                AND {{ReadingActivity("p")}}
            LEFT JOIN volume_file_preference preference ON preference.owner_id = $owner AND preference.root_id = $root
                AND preference.work_id = $workId AND preference.volume = a.volume AND preference.content_id = f.content_id
            WHERE a.volume = $volume
            GROUP BY f.content_id ORDER BY preference.content_id IS NOT NULL DESC, p.updated_at DESC, MIN(f.relative_path), f.content_id;
            """;
        return ReadReleases(command);
    }

    public bool SaveChapterCompletion(Guid root, string series, string volume, string chapter, Guid owner, bool completed, bool published) =>
        SaveChapterCompletions(root, series, [new(volume, chapter)], owner, completed, published);

    public bool SaveChapterCompletions(Guid root, string series, IReadOnlyList<SeriesChapter> chapters,
        Guid owner, bool completed, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published) && !HasStoredSeriesMetadata(command)) return false;

        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$chapters", JsonSerializer.Serialize(chapters));
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$completed", completed);
        const string targets = """
            SELECT COALESCE(value ->> '$.Volume', '') AS volume, value ->> '$.Chapter' AS chapter FROM json_each($chapters)
            """;
        command.CommandText = "WITH covered AS (" + ScopedGroupCoverage(published) + "), verified AS (" + VerifiedChapterLabels
            + "), " + ChapterStateQueries + ", targets AS (" + targets + """
        )
        SELECT COUNT(*) FROM targets target
        WHERE EXISTS(SELECT 1 FROM covered c WHERE c.volume = target.volume AND c.chapter = target.chapter)
            OR EXISTS(SELECT 1 FROM verified v WHERE v.volume = target.volume AND v.chapter = target.chapter)
            OR EXISTS (
                SELECT 1 FROM chapter_tuples tuple JOIN chapter_refs ref USING(canonical_id)
                LEFT JOIN canonical_chapter_state state ON state.chapter_id = ref.id AND state.owner_id = $owner
                WHERE tuple.volume = target.volume AND tuple.label = target.chapter
                    AND (state.chapter_id IS NOT NULL OR ref.resolution IN ('reviewed', 'separate'))
            );
        """;
        if ((long)command.ExecuteScalar()! != chapters.Count) return false;
        EnsureChapterReferences(database, command, targets);
        command.CommandText = "WITH " + ChapterStateQueries + ", targets AS (" + targets + """
            )
            SELECT COUNT(*) FROM targets JOIN chapter_tuples t ON t.volume = targets.volume AND t.label = targets.chapter;
            """;
        if ((long)command.ExecuteScalar()! != chapters.Count) return false;
        SaveCanonicalChapterCompletions(command, """
            SELECT DISTINCT t.canonical_id FROM chapter_tuples t JOIN (
            """ + targets + """
            ) target ON t.volume = target.volume AND t.label = target.chapter
            """);
        transaction.Commit();
        return true;
    }

    private static void EnsureChapterReferences(SqliteConnection database, SqliteCommand command, string targets)
    {
        RecordChapterIdentities(database, command, GroupWorkKeys);
        command.CommandText = "WITH " + ChapterStateQueries + ", targets AS (" + targets + """
            )
            INSERT OR IGNORE INTO canonical_chapter(work_key, source, volume, label, kind)
            SELECT $work, '', target.volume, target.chapter, chapter_label_kind(target.chapter)
            FROM targets target
            WHERE NOT EXISTS (SELECT 1 FROM chapter_refs ref WHERE ref.source = '' AND ref.volume = target.volume AND ref.label = target.chapter)
                AND NOT EXISTS (SELECT 1 FROM chapter_tuples ref WHERE ref.volume = target.volume AND ref.label = target.chapter);
            """;
        if (command.ExecuteNonQuery() > 0) RecordChapterIdentities(database, command, GroupWorkKeys);
    }

    public bool SavePreferredChapterRelease(Guid root, string series, string volume, string chapter, Guid owner, string? contentId, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return false;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$volume", volume);
        command.Parameters.AddWithValue("$chapter", chapter);
        command.Parameters.AddWithValue("$owner", owner);
        var canonical = ResolveChapterTuple(command);
        if (canonical is null ? contentId is not null : !SaveCanonicalPreference(command, canonical, contentId, published)) return false;
        transaction.Commit();
        return true;
    }

    public IReadOnlyList<(string Content, string Volume, string Chapter)> ReadVerifiedFileVolumeCoverage(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        AddWorkKey(command, root);
        // A volume manifest lists the chapters in the edition. Match each file against its own coverage.
        command.CommandText = "WITH covered AS (" + ScopedGroupCoverage(true) + $$"""
            )
            SELECT DISTINCT coverage.content_id, manifest.volume, coverage.chapter
            FROM edition_volume_manifest manifest
            JOIN edition_volume_release membership ON membership.manifest_id = manifest.id
            JOIN covered coverage ON coverage.content_id = membership.content_id AND coverage.volume = manifest.volume
            WHERE manifest.work_key IN ({{GroupWorkKeys}})
                AND coverage.chapter IN (SELECT value FROM json_each(manifest.chapters))
            ORDER BY chapter_sort(manifest.volume), chapter_sort(coverage.chapter);
            """;
        using var rows = command.ExecuteReader();
        var result = new List<(string Content, string Volume, string Chapter)>();
        while (rows.Read()) result.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        return result;
    }

    public IReadOnlyList<EditionVolume>? ReadEditionVolumes(Guid root, string series, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return null;

        AddWorkKey(command, root);
        command.CommandText = "WITH covered AS (" + ScopedGroupCoverage(published) + $"""
            )
            SELECT m.id, m.edition, m.volume, m.chapters,
                {EditionVolumeReleaseIds},
                (SELECT json_group_array(chapter) FROM (
                    SELECT DISTINCT c.chapter FROM covered c
                    JOIN edition_volume_release e ON e.content_id = c.content_id AND e.manifest_id = m.id
                    WHERE c.volume = m.volume)),
                EXISTS(SELECT 1 FROM edition_volume_release e JOIN library_file f ON f.content_id = e.content_id
                    WHERE e.manifest_id = m.id AND f.root_id = $root AND
            """ + " " + GroupSeriesKeys + SeriesVisibility(published) + """

                        AND NOT EXISTS(SELECT 1 FROM covered c WHERE c.content_id = e.content_id AND c.volume = m.volume)), m.absolute_numbering
            FROM edition_volume_manifest m WHERE m.work_key IN (
            """ + " " + GroupWorkKeys + """
            )
            ORDER BY chapter_sort(m.volume), m.volume, m.edition, m.id;
            """;
        using var rows = command.ExecuteReader();
        var volumes = new List<EditionVolume>();
        while (rows.Read())
        {
            var manifest = rows.GetString(3);
            var releases = rows.GetString(4);
            var absolute = rows.GetBoolean(7);
            var chapters = JsonSerializer.Deserialize<string[]>(manifest)!;
            var ids = JsonSerializer.Deserialize<string[]>(releases)!;
            var available = JsonSerializer.Deserialize<string[]>(rows.GetString(5))!.Intersect(chapters, StringComparer.Ordinal)
                .OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).ToArray();
            var state = available.Length == chapters.Length ? "complete"
                : ids.Length == 0 || rows.GetBoolean(6) ? "unknown" : available.Length == 0 ? "missing" : "partial";
            volumes.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), chapters, ids, available, state, absolute,
                EditionVolumeRevision(manifest, releases, absolute)));
        }
        return volumes;
    }

    private const string EditionVolumeReleaseIds = """
        (SELECT json_group_array(e.content_id ORDER BY e.content_id) FROM edition_volume_release e WHERE e.manifest_id = m.id)
        """;

    private static string EditionVolumeRevision(string chapters, string releases, bool absolute) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { chapters, releases, absolute })));

    public bool RemoveEditionManifest(Guid root, string series, string manifestId, string revision, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published) || GroupHasActiveDeletion(command)) return false;

        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$manifest", manifestId);
        command.CommandText = $"""
            SELECT m.chapters, {EditionVolumeReleaseIds}, m.absolute_numbering
            FROM edition_volume_manifest m WHERE m.id = $manifest AND m.work_key IN ({GroupWorkKeys});
            """;
        using (var row = command.ExecuteReader())
            if (!row.Read() || revision != EditionVolumeRevision(row.GetString(0), row.GetString(1), row.GetBoolean(2)))
                return false;

        // Remove only edition membership. File coverage and chapter histories are independent records.
        command.CommandText = """
            DELETE FROM edition_volume_release WHERE manifest_id = $manifest;
            DELETE FROM edition_volume_manifest WHERE id = $manifest;
            """;
        command.ExecuteNonQuery();
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return true;
    }

    public IReadOnlyList<ChapterRelease>? ReadEditionCandidates(Guid root, string series, string volume, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return null;

        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$volume", volume);
        command.CommandText = "WITH covered AS (" + ScopedGroupCoverage(published) + """
            )
            SELECT f.content_id, MIN(f.relative_path), f.extension, NULL, NULL,
                MAX(f.volume_hint = $volume AND f.chapter_hint IS NULL
                    AND NOT EXISTS(SELECT 1 FROM covered c WHERE c.content_id = f.content_id)),
                0
            FROM library_file_numbered f
            WHERE f.root_id = $root AND
            """ + " " + GroupSeriesKeys + """
             AND f.content_id IS NOT NULL
            """ + SeriesVisibility(published) + " AND " + GroupVolumeMatch + """

            GROUP BY f.content_id ORDER BY MIN(f.relative_path);
            """;
        return ReadReleases(command);
    }

    private static IReadOnlyList<ChapterRelease> ReadReleases(SqliteCommand command)
    {
        using var rows = command.ExecuteReader();
        var releases = new List<ChapterRelease>();
        while (rows.Read()) releases.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), ReadInt(rows, 3), ReadInt(rows, 4),
            !rows.IsDBNull(5) && rows.GetBoolean(5), rows.GetBoolean(6), rows.FieldCount > 7 && rows.GetBoolean(7)));
        return releases;
    }

    public bool SaveEditionManifest(Guid root, string series, string edition, string volume, string[] chapters, bool? absolute,
        string[] contentIds, string? fullVolume, bool published)
    {
        using var database = fullVolume is null ? OpenDatabase() : OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published) || GroupHasActiveDeletion(command)) return false;

        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$volume", volume);
        command.Parameters.AddWithValue("$edition", edition);
        using var membership = GroupCommand(database, transaction, root, series, published);
        var content = membership.Parameters.Add("$content", SqliteType.Text);
        foreach (var item in contentIds)
        {
            content.Value = item;
            if (!ContentInGroup(membership, published)) return false;
        }

        if (fullVolume is not null)
        {
            command.Parameters.AddWithValue("$full", fullVolume);
            command.CommandText = "WITH covered AS (" + ScopedGroupCoverage(published) + """
                )
                SELECT 1 FROM library_file_numbered f WHERE f.root_id = $root AND
                """ + " " + GroupSeriesKeys + """
                 AND f.content_id = $full
                    AND f.volume_hint = $volume AND f.chapter_hint IS NULL
                    AND NOT EXISTS(SELECT 1 FROM covered c WHERE c.content_id = $full)
                """ + SeriesVisibility(published) + """
                 LIMIT 1;
                """;
            if (command.ExecuteScalar() is null) return false;
            command.CommandText = "INSERT INTO content_chapter(content_id, volume, chapter) SELECT $full, $volume, value FROM json_each($chapters);";
            command.Parameters.AddWithValue("$chapters", JsonSerializer.Serialize(chapters));
            command.ExecuteNonQuery();
        }
        else command.Parameters.AddWithValue("$chapters", JsonSerializer.Serialize(chapters));

        command.Parameters.AddWithValue("$absolute", (object?)absolute ?? DBNull.Value);
        command.CommandText = """
            INSERT INTO edition_volume_manifest(id, work_key, edition, volume, chapters, absolute_numbering)
            VALUES($newId, $work, $edition, $volume, $chapters, COALESCE($absolute, 0))
            ON CONFLICT(work_key, edition, volume) DO UPDATE SET chapters = excluded.chapters,
                absolute_numbering = COALESCE($absolute, edition_volume_manifest.absolute_numbering)
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$newId", Guid.NewGuid().ToString("N"));
        var id = (string)command.ExecuteScalar()!;
        command.Parameters.AddWithValue("$manifest", id);
        command.Parameters.AddWithValue("$releases", JsonSerializer.Serialize(contentIds));
        command.CommandText = """
            DELETE FROM edition_volume_release WHERE manifest_id = $manifest;
            INSERT INTO edition_volume_release(manifest_id, content_id) SELECT $manifest, value FROM json_each($releases);
            """;
        command.ExecuteNonQuery();
        RecordChapterIdentities(database, command, GroupWorkKeys);
        if (fullVolume is not null) RefreshCoversForCoverage(database, transaction, [fullVolume]);
        CommitCoverChanges(transaction);
        return true;
    }
}
