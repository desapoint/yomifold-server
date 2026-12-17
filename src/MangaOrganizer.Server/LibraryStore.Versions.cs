using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record ReleaseTags(string? Language, string Color, string Censorship, string? Edition, string? Group, int Revision,
    string SourceType = "unknown")
{
    public static bool ValidColor(string? value) => value is null or "unknown" or "black-and-white" or "full-color" or "partial";
    public static bool ValidCensorship(string? value) => value is null or "unknown" or "uncensored" or "decensored" or "censored" or "mixed";
    public static bool ValidSourceType(string? value) => value is null or "unknown" or "digital" or "scan";
}
internal sealed record VersionFile(Guid RootId, string FileId, string ContentId, string RelativePath, string Reason, ReleaseTags Tags);
internal sealed record VersionSeries(Guid RootId, string SeriesKey, string Title, long ReleaseCount);
internal sealed record StoredRelease(string ContentId, string RelativePath, ReleaseTags Tags,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReleaseObservation[]? SourceEvidence);
internal sealed record SelectedRelease(string FileId, string ContentId, string RelativePath, ReleaseTags Tags,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReleaseObservation[]? Evidence = null);
internal sealed record VersionFilters(string Search, string? Language, string? Color, string? Censorship, string? Edition, string? Group,
    bool? Reviewed, string? SourceType);

internal sealed partial class LibraryStore
{
    private const string ReleaseTagColumns = """
        tag.language, COALESCE(tag.color, 'unknown') AS color, COALESCE(tag.censorship, 'unknown') AS censorship,
        tag.edition_name, tag.group_name, COALESCE(tag.revision, 0) AS revision, COALESCE(tag.source_type, 'unknown') AS source_type
        """;

    private const string VersionCandidates = ScopedDuplicateCoverage + """
        , spans AS (
            SELECT id, json_group_array(json_array(volume, chapter) ORDER BY volume, chapter) AS span
            FROM chapter_labels GROUP BY id
        ), same_span AS (
            SELECT f.root_id, f.series_key, s.span FROM scoped f JOIN spans s USING (id)
            GROUP BY f.root_id, f.series_key, s.span HAVING COUNT(DISTINCT f.content_id) > 1
        ), same_volume AS (
            SELECT f.root_id, f.series_key, f.volume_hint FROM scoped f LEFT JOIN spans s USING (id)
            WHERE f.volume_hint IS NOT NULL AND f.chapter_hint IS NULL
            GROUP BY f.root_id, f.series_key, f.volume_hint
            HAVING COUNT(DISTINCT f.content_id) > 1 AND MAX(s.span IS NULL)
        ), candidates AS (
            SELECT f.*,
                CASE WHEN matched.span IS NOT NULL THEN 'span' ELSE 'volume' END AS reason,
                ROW_NUMBER() OVER (PARTITION BY f.root_id, f.series_key, f.content_id
                    ORDER BY matched.span IS NULL, f.relative_path, f.id) AS representative
            FROM scoped f LEFT JOIN spans s USING (id)
            LEFT JOIN same_span matched ON matched.root_id = f.root_id AND matched.series_key = f.series_key AND matched.span = s.span
            LEFT JOIN same_volume volume ON volume.root_id = f.root_id AND volume.series_key = f.series_key AND volume.volume_hint = f.volume_hint
            WHERE matched.span IS NOT NULL OR volume.volume_hint IS NOT NULL AND f.chapter_hint IS NULL
        ), tagged AS (
            SELECT f.*, COALESCE(m.title, f.series_title, f.relative_path) AS title,
                CASE WHEN draft.file_id IS NULL THEN tag.language ELSE draft.tags ->> '$.Language' END AS language,
                COALESCE(draft.tags ->> '$.Color', tag.color, 'unknown') AS color,
                COALESCE(draft.tags ->> '$.Censorship', tag.censorship, 'unknown') AS censorship,
                CASE WHEN draft.file_id IS NULL THEN tag.edition_name ELSE draft.tags ->> '$.Edition' END AS edition_name,
                CASE WHEN draft.file_id IS NULL THEN tag.group_name ELSE draft.tags ->> '$.Group' END AS group_name,
                COALESCE(draft.tags ->> '$.Revision', tag.revision, 0) AS revision,
                COALESCE(draft.tags ->> '$.SourceType', tag.source_type, 'unknown') AS source_type
            FROM candidates f
            LEFT JOIN release_tag tag ON tag.content_id = f.content_id
            LEFT JOIN import_release_draft draft ON draft.file_id = f.id AND draft.content_id = f.content_id
            LEFT JOIN series_metadata_binding binding ON binding.root_id = f.root_id AND binding.series_key = f.series_key
            LEFT JOIN content_metadata link ON link.content_id = f.content_id
            LEFT JOIN series_metadata m ON m.id = COALESCE(binding.metadata_id, link.metadata_id)
            WHERE f.representative = 1
        ), matched AS (
            SELECT * FROM tagged
            WHERE ($search = '' OR title_contains(title, $search) OR title_contains(relative_path, $search))
                AND ($language IS NULL OR language = $language)
                AND ($color IS NULL OR color = $color)
                AND ($censorship IS NULL OR censorship = $censorship
                    OR ($censorship = 'uncensored' AND censorship = 'decensored'))
                AND ($sourceType IS NULL OR source_type = $sourceType)
                AND ($edition IS NULL OR title_contains(COALESCE(edition_name, ''), $edition))
                AND ($group IS NULL OR title_contains(COALESCE(group_name, ''), $group))
                AND ($reviewed IS NULL OR (revision > 0) = $reviewed)
        )
        """;

    public CatalogPage<VersionSeries> ReadVersionSeries(Guid? root, VersionFilters filters, int offset, int limit) =>
        ReadVersions(root, null, filters, offset, limit, """
             , grouped AS (
                SELECT root_id, series_key, MIN(title) AS title, COUNT(*) AS releases
                FROM matched GROUP BY root_id, series_key
             )
            """, "grouped", "root_id, series_key, title, releases", "title COLLATE NOCASE, root_id, series_key",
            row => new VersionSeries(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetInt64(3)));

    public CatalogPage<VersionFile> ReadVersionFiles(Guid root, string series, VersionFilters filters, int offset, int limit) =>
        ReadVersions(root, series, filters, offset, limit, "", "matched",
            "root_id, id, content_id, relative_path, reason, language, color, censorship, edition_name, group_name, revision, source_type",
            "relative_path, id",
            row => new VersionFile(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), ReadTags(row, 5)));

    private CatalogPage<T> ReadVersions<T>(Guid? root, string? series, VersionFilters filters, int offset, int limit,
        string group, string table, string columns, string sort, Func<SqliteDataReader, T> materialize)
    {
        using var database = OpenDatabase();
        RegisterTitleSearch(database);
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", (object?)root ?? DBNull.Value);
        command.Parameters.AddWithValue("$series", (object?)series ?? DBNull.Value);
        command.Parameters.AddWithValue("$scopedFile", DBNull.Value);
        command.Parameters.AddWithValue("$search", filters.Search);
        command.Parameters.AddWithValue("$reviewed", (object?)filters.Reviewed ?? DBNull.Value);
        BindTagValues(command, filters.Language, filters.Color, filters.Censorship, filters.Edition, filters.Group, filters.SourceType);
        command.CommandText = VersionCandidates + group + " SELECT COUNT(*) FROM " + table;
        var total = (long)command.ExecuteScalar()!;
        command.CommandText = VersionCandidates + group + " SELECT " + columns + " FROM " + table
            + " ORDER BY " + sort + " LIMIT $limit OFFSET $offset;";
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        using var rows = command.ExecuteReader();
        var result = new List<T>(limit);
        while (rows.Read()) result.Add(materialize(rows));
        return new(total, result);
    }

    public StoredRelease? ReadStoredRelease(Guid root, string fileId)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        BindReleaseLocation(command, root, fileId);
        return ReadStoredRelease(command);
    }

    public bool SaveReleaseTags(Guid root, string fileId, string contentId, ReleaseTags tags, string? sourceType,
        ReleaseObservation[]? evidence = null)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        BindReleaseLocation(command, root, fileId);
        if (ReadStoredRelease(command) is not { } current || current.ContentId != contentId || current.Tags.Revision != tags.Revision)
            return false;

        var updated = tags with { SourceType = sourceType ?? current.Tags.SourceType };
        if (!StageReleaseTags(command, contentId, updated, evidence ?? current.SourceEvidence))
            WriteReleaseTags(database, transaction, contentId, updated, evidence);
        transaction.Commit();
        return true;
    }

    public IReadOnlyList<ReleaseTags> ReadPublishedLayoutTags(IReadOnlyList<string> contentIds)
    {
        if (contentIds.Count == 0) return [];
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT " + ReleaseTagColumns + """
             FROM release_tag tag JOIN json_each($contents) content ON content.value = tag.content_id;
            """;
        command.Parameters.AddWithValue("$contents", JsonSerializer.Serialize(contentIds));
        var tags = new List<ReleaseTags>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) tags.Add(ReadTags(rows, 0));
        return tags;
    }

    public bool IsReviewedReleaseGroup(Guid root, string name)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM release_tag WHERE group_name = $name COLLATE NOCASE)
                OR EXISTS (
                    SELECT 1 FROM import_release_draft draft JOIN library_file f ON f.id = draft.file_id AND f.content_id = draft.content_id
                    WHERE f.root_id = $root AND (draft.tags ->> '$.Group') = $name COLLATE NOCASE
                );
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$name", name);
        return (long)command.ExecuteScalar()! != 0;
    }

    public IReadOnlyList<ReleaseFolder> ReadReleaseFolders(Guid root, string series, string? view, string? volume,
        SqliteTransaction? snapshot = null)
    {
        using var ownedDatabase = snapshot is null ? OpenCoverDatabase() : null;
        var database = snapshot?.Connection ?? ownedDatabase!;
        using var ownedTransaction = snapshot is null ? database.BeginTransaction(deferred: true) : null;
        var transaction = snapshot ?? ownedTransaction!;
        using var command = GroupCommand(database, transaction, root, series, published: view == "library");
        var scope = " WHERE f.root_id = $root AND " + GroupSeriesKeys + CatalogVisibility(view);
        var coverage = "";
        if (volume is not null)
        {
            AddWorkKey(command, root);
            command.Parameters.AddWithValue("$volume", volume);
            coverage = "WITH covered AS (" + ScopedGroupCoverage(view == "library") + ") ";
            scope += " AND " + GroupVolumeMatch;
        }
        command.CommandText = coverage + """
            SELECT f.relative_path, CASE WHEN f.content_id IS NOT NULL THEN f.id END
            FROM library_file_numbered f JOIN library_folder folder ON folder.root_id = f.root_id
            """ + scope + (view == "library" ? "" : " AND folder.kind IN ('import', 'both')") + " ORDER BY f.relative_path;";
        var folders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var directory = ReleaseDirectory(rows.GetString(0));
            if (!folders.TryGetValue(directory, out var ids))
                folders.Add(directory, ids = []);
            if (!rows.IsDBNull(1)) ids.Add(rows.GetString(1));
        }
        return folders.Select(folder => new ReleaseFolder(folder.Key, folder.Value)).ToArray();
    }

    private static string ReleaseDirectory(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];

    public IReadOnlyList<SelectedRelease>? ReadReleaseTagsBatch(Guid root, IReadOnlyList<string> fileIds)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        BindReleaseLocation(command, root, "");
        var files = new List<SelectedRelease>(fileIds.Count);
        foreach (var fileId in fileIds)
        {
            command.Parameters["$file"].Value = fileId;
            if (ReadStoredRelease(command) is not { } release)
                return null;
            files.Add(new(fileId, release.ContentId, release.RelativePath, release.Tags));
        }
        return files;
    }

    public bool SaveReleaseTagsBatch(Guid root, IReadOnlyList<ReleaseTagTarget> targets, IReadOnlyDictionary<string, string?> changes,
        IReadOnlyDictionary<string, ReleaseObservation[]>? evidence)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        BindReleaseLocation(command, root, "");
        var releases = new List<(string FileId, StoredRelease Release)>(targets.Count);
        foreach (var target in targets)
        {
            command.Parameters["$file"].Value = target.FileId;
            if (ReadStoredRelease(command) is not { } current || current.ContentId != target.ContentId || current.RelativePath != target.RelativePath
                || current.Tags.Revision != target.Revision)
                return false;
            releases.Add((target.FileId, current));
        }

        var committed = new HashSet<string>();
        foreach (var (fileId, release) in releases)
        {
            var contentId = release.ContentId;
            var updated = release.Tags;
            foreach (var (field, value) in changes)
            {
                updated = field switch
                {
                    "language" => updated with { Language = value?.ToLowerInvariant() },
                    "color" => updated with { Color = value ?? "unknown" },
                    "censorship" => updated with { Censorship = value ?? "unknown" },
                    "sourceType" => updated with { SourceType = value ?? "unknown" },
                    "edition" => updated with { Edition = value },
                    "group" => updated with { Group = value },
                    _ => throw new ArgumentOutOfRangeException(nameof(field)),
                };
            }
            var observed = evidence?.GetValueOrDefault(contentId);
            var reviewed = observed is { Length: > 0 }
                ? observed.Concat(release.SourceEvidence ?? []).Distinct().Take(180).ToArray() : null;
            command.Parameters["$file"].Value = fileId;
            if (!StageReleaseTags(command, contentId, updated, reviewed ?? release.SourceEvidence) && committed.Add(contentId))
                WriteReleaseTags(database, transaction, contentId, updated, reviewed);
        }
        transaction.Commit();
        return true;
    }

    private static void WriteReleaseTags(SqliteConnection database, SqliteTransaction transaction, string contentId, ReleaseTags tags,
        ReleaseObservation[]? evidence = null)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO release_tag(content_id, language, color, censorship, edition_name, group_name, revision, updated_at, source_evidence, source_type)
            VALUES ($content, $language, $color, $censorship, $edition, $group, 1, $now, $evidence, $sourceType)
            ON CONFLICT(content_id) DO UPDATE SET language = excluded.language, color = excluded.color, censorship = excluded.censorship,
                edition_name = excluded.edition_name, group_name = excluded.group_name,
                revision = release_tag.revision + 1, updated_at = excluded.updated_at,
                source_evidence = COALESCE(excluded.source_evidence, release_tag.source_evidence), source_type = excluded.source_type;
            """;
        BindTagValues(command, tags.Language, tags.Color, tags.Censorship, tags.Edition, tags.Group, tags.SourceType);
        command.Parameters.AddWithValue("$content", contentId);
        command.Parameters.AddWithValue("$evidence", evidence is null ? DBNull.Value : JsonSerializer.Serialize(evidence));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.ExecuteNonQuery();
    }

    private static StoredRelease? ReadStoredRelease(SqliteCommand command)
    {
        command.CommandText = "SELECT f.content_id, f.relative_path, " + ReleaseTagColumns + """
            , tag.source_evidence, draft.tags, draft.evidence
            FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            LEFT JOIN release_tag tag ON tag.content_id = f.content_id
            LEFT JOIN import_release_draft draft ON draft.file_id = f.id AND draft.content_id = f.content_id AND NOT (
            """ + ConfirmedSeries + """
            )
            WHERE f.root_id = $root AND f.id = $file AND f.content_id IS NOT NULL;
            """;
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var draft = ReadText(rows, 10);
        return new(rows.GetString(0), rows.GetString(1), draft is null ? ReadTags(rows, 2) : JsonSerializer.Deserialize<ReleaseTags>(draft)!,
            ReadText(rows, draft is null ? 9 : 11) is { } evidence ? JsonSerializer.Deserialize<ReleaseObservation[]>(evidence) : null);
    }

    private static bool StageReleaseTags(SqliteCommand location, string content, ReleaseTags tags, ReleaseObservation[]? evidence)
    {
        using var command = location.Connection!.CreateCommand();
        command.Transaction = location.Transaction;
        command.Parameters.AddWithValue("$root", location.Parameters["$root"].Value);
        command.Parameters.AddWithValue("$file", location.Parameters["$file"].Value);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(tags with { Revision = tags.Revision + 1 }));
        command.Parameters.AddWithValue("$evidence", evidence is null ? DBNull.Value : JsonSerializer.Serialize(evidence));
        command.CommandText = $$"""
            INSERT INTO import_release_draft(file_id, content_id, tags, evidence)
            SELECT f.id, f.content_id, $tags, $evidence FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND f.content_id = $content AND folder.kind IN ('import', 'both')
                AND EXISTS (
                    SELECT 1 FROM library_file picked WHERE picked.root_id = $root AND picked.id = $file
                        AND picked.content_id = $content AND NOT ({{ConfirmedSeriesFor("picked")}})
                )
                AND NOT ({{ConfirmedSeries}})
            ON CONFLICT(file_id, content_id) DO UPDATE SET tags = excluded.tags, evidence = excluded.evidence;
            """;
        return command.ExecuteNonQuery() > 0;
    }

    private static void BindReleaseLocation(SqliteCommand command, Guid root, string fileId)
    {
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$file", fileId);
    }

    private static void BindTagValues(SqliteCommand command, string? language, string? color, string? censorship, string? edition,
        string? group, string? sourceType)
    {
        command.Parameters.AddWithValue("$language", (object?)language ?? DBNull.Value);
        command.Parameters.AddWithValue("$color", (object?)color ?? DBNull.Value);
        command.Parameters.AddWithValue("$censorship", (object?)censorship ?? DBNull.Value);
        command.Parameters.AddWithValue("$edition", (object?)edition ?? DBNull.Value);
        command.Parameters.AddWithValue("$group", (object?)group ?? DBNull.Value);
        command.Parameters.AddWithValue("$sourceType", (object?)sourceType ?? DBNull.Value);
    }

    private static ReleaseTags ReadTags(SqliteDataReader row, int offset) => new(ReadText(row, offset), row.GetString(offset + 1),
        row.GetString(offset + 2), ReadText(row, offset + 3), ReadText(row, offset + 4), row.GetInt32(offset + 5), row.GetString(offset + 6));
}
