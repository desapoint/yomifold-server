using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    public IReadOnlyList<ReleaseLayoutSummary>? ReadReleaseLayouts(Guid root, string series, SqliteTransaction? snapshot = null)
    {
        using var ownedDatabase = snapshot is null ? OpenDatabase() : null;
        var database = snapshot?.Connection ?? ownedDatabase!;
        using var ownedTransaction = snapshot is null ? database.BeginTransaction(deferred: true) : null;
        var transaction = snapshot ?? ownedTransaction!;
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is not { } work) return null;
        command.CommandText = """
            SELECT release.id, release.revision, revision.layout ->> 'Name', revision.layout ->> 'Language',
                (SELECT count(*) FROM json_each(revision.layout, '$.Items') WHERE value ->> 'Kind' = 'chapter'),
                (SELECT count(*) FROM json_each(revision.layout, '$.Items') WHERE value ->> 'Kind' = 'page')
            FROM publication_release release JOIN publication_release_revision revision
                ON revision.release_id = release.id AND revision.revision = release.revision
            WHERE
            """ + " " + ReleaseLayoutScope + " ORDER BY release.id = $workId DESC, revision.layout ->> 'Name', release.id;";
        var releases = new List<ReleaseLayoutSummary>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var id = rows.GetString(0);
                releases.Add(new(id, rows.GetInt64(1), id == work, rows.GetString(2), ReadText(rows, 3), rows.GetInt32(4), rows.GetInt32(5)));
            }
        }
        if (releases.Count == 0 || !releases[0].IsDefault) releases.Insert(0, new(work, 0, true, "Default", null, 0, 0));
        return releases;
    }

    public ReleaseLayoutEdition? ReadSavedDefaultRelease(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        return ReleaseLayoutWork(command, root) is { } work && ReadReleaseLayout(command, work, work, null) is { Revision: > 0 } release
            ? release : null;
    }

    public ReleaseLayoutEdition? ReadReleaseLayout(Guid root, string series, string id, long? revision)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        return ReleaseLayoutWork(command, root) is { } work ? ReadReleaseLayout(command, work, id, revision) : null;
    }

    public IReadOnlyList<ReleaseLayoutRevision>? ReadReleaseLayoutHistory(Guid root, string series, string id)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is not { } work || ReadReleaseLayout(command, work, id, null) is null) return null;
        command.CommandText = "SELECT revision, saved_at FROM publication_release_revision WHERE release_id = $release ORDER BY revision DESC;";
        using var rows = command.ExecuteReader();
        var history = new List<ReleaseLayoutRevision>();
        while (rows.Read()) history.Add(new(rows.GetInt64(0), rows.GetDateTimeOffset(1)));
        return history;
    }

    public IReadOnlyList<ReleaseSourceAssignment> ReadReleaseSourceAssignments(Guid root, string series, string content)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is null) return [];
        command.Parameters.AddWithValue("$content", content);
        command.CommandText = """
            SELECT release.id, json_extract(item.value, '$.Id'), json_extract(item.value, '$.ParentId'),
                COALESCE(json_extract(item.value, '$.Extra'), 0), json_extract(item.value, '$.Page.Manifest'), json_extract(item.value, '$.Page.Index')
            FROM publication_release release
            JOIN publication_release_source source ON source.release_id = release.id AND source.content_id = $content
            JOIN publication_release_revision revision ON revision.release_id = release.id AND revision.revision = release.revision
            JOIN json_each(revision.layout, '$.Items') item
            WHERE json_extract(item.value, '$.Page.ContentId') = $content AND
            """ + " " + ReleaseLayoutScope + ";";
        using var rows = command.ExecuteReader();
        var result = new List<ReleaseSourceAssignment>();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1), ReadText(rows, 2), rows.GetBoolean(3), rows.GetString(4), rows.GetInt32(5)));
        return result;
    }

    public Dictionary<string, string> ReadLayoutChapterTitles(IEnumerable<string> ids)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids.Distinct(StringComparer.Ordinal)));
        command.CommandText = """
            SELECT chapter_id, title FROM canonical_chapter_title
            JOIN json_each($ids) requested ON requested.value = chapter_id WHERE title IS NOT NULL;
            """;
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        using var rows = command.ExecuteReader();
        while (rows.Read()) titles.Add(rows.GetString(0), rows.GetString(1));
        return titles;
    }

    public IReadOnlyList<ReleaseLayoutEdition>? SaveReleaseLayouts(Guid root, string series, Guid owner,
        IReadOnlyList<ReleaseLayoutMutation> changes)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction();
        var saved = new List<ReleaseLayoutEdition>(changes.Count);
        foreach (var change in changes)
        {
            using var command = GroupCommand(database, transaction, root, series, published: true);
            if (ReleaseLayoutWork(command, root) is not { } work ||
                SaveReleaseLayout(command, work, change.Id, change.Revision, owner, change.Layout!) is not { } edition)
                return null;
            saved.Add(edition);
        }
        transaction.Commit();
        return saved;
    }

    private static ReleaseLayoutEdition? SaveReleaseLayout(SqliteCommand command, string work, string id,
        long revision, Guid owner, ReleaseLayout layout)
    {
        var existing = ReadReleaseLayout(command, work, id, null);
        if ((existing?.Revision ?? 0) != revision) return null;
        var sources = layout.ReferencedPages().GroupBy(page => page.ContentId, StringComparer.Ordinal).ToArray();
        if (!ValidateReleaseSources(command, sources)) return null;

        var payload = JsonSerializer.Serialize(layout);
        if (existing is { Revision: > 0 } && payload == JsonSerializer.Serialize(existing.Layout)) return existing;
        command.Parameters["$revision"].Value = revision + 1;
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$saved", DateTimeOffset.UtcNow);
        command.Parameters.AddWithValue("$layout", payload);
        command.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(sources.Select(source => source.Key)));
        command.Parameters.AddWithValue("$sequences", JsonSerializer.Serialize(layout.PageSequences()));
        var entries = layout.Items.Where(item => item.Kind == "chapter" && !item.Open).Select(item => item.Id).Append(ReleaseLayout.OtherPages)
            .Select(node => new { Id = MihonLayoutId(id, node), Node = node });
        command.Parameters.AddWithValue("$entries", JsonSerializer.Serialize(entries));
        command.CommandText = """
            INSERT INTO publication_release(id, work_id, revision)
            SELECT $release, $workId, $revision
            WHERE NOT EXISTS (SELECT 1 FROM catalog_work WHERE id = $release AND id <> $workId)
            ON CONFLICT(id) DO UPDATE SET revision = excluded.revision
            WHERE NOT publication_release.retired AND publication_release.revision = excluded.revision - 1 AND (publication_release.work_id = excluded.work_id OR EXISTS
                (SELECT 1 FROM catalog_work_redirect WHERE previous_id = publication_release.work_id AND work_id = excluded.work_id));
            """;
        if (command.ExecuteNonQuery() != 1) return null;
        command.CommandText = """
            INSERT INTO publication_release_revision(release_id, revision, owner_id, saved_at, layout)
            VALUES ($release, $revision, $owner, $saved, $layout);
            DELETE FROM publication_release_source WHERE release_id = $release;
            INSERT INTO publication_release_source(release_id, content_id)
            SELECT $release, value FROM json_each($sources);
            INSERT INTO publication_release_page(release_id, node, extra, ordinal, content_id, manifest, page_index, occurrence_id)
            SELECT $release, sequence.value ->> 'Node', sequence.value ->> 'Extra', page.key,
                page.value ->> 'ContentId', page.value ->> 'Manifest', page.value ->> 'Index', page.value ->> 'Occurrence'
            FROM json_each($sequences) sequence JOIN json_each(sequence.value, '$.Pages') page;
            DELETE FROM mihon_release_entry WHERE release_id = $release;
            INSERT INTO mihon_release_entry(id, release_id, node)
            SELECT value ->> 'Id', $release, value ->> 'Node' FROM json_each($entries);
            """;
        command.ExecuteNonQuery();
        return new(id, revision + 1, id == work, layout);
    }

    public bool RetireReleaseLayout(Guid root, string series, string id, long revision)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction();
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is not { } work || work == id) return false;
        command.Parameters.AddWithValue("$release", id);
        if (!RetireReleaseLayout(command, revision)) return false;
        transaction.Commit();
        return true;
    }

    private static bool RetireReleaseLayout(SqliteCommand command, long revision)
    {
        command.Parameters.AddWithValue("$revision", revision);
        command.CommandText = """
            UPDATE publication_release AS release SET retired = 1
            WHERE release.id = $release AND release.revision = $revision
                AND NOT EXISTS (SELECT 1 FROM mihon_release_export export WHERE export.release_id = release.id)
                AND
            """ + " " + ReleaseLayoutScope + ";";
        if (command.ExecuteNonQuery() != 1) return false;
        command.CommandText = """
            DELETE FROM publication_release_source WHERE release_id = $release;
            DELETE FROM publication_release_assignment WHERE release_id = $release;
            UPDATE reader_release_policy SET release_id = NULL WHERE release_id = $release;
            """;
        command.ExecuteNonQuery();
        return true;
    }

    public ReleaseSequenceIndex? ReadReleaseSequence(ReleaseSequenceKey key)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, key.Root, key.Series, published: true);
        if (!BindReleaseSequence(command, key)) return null;
        command.Parameters.AddWithValue("$pageRevision", BookReader.PageRevision);
        command.CommandText = """
            WITH sources AS (
                SELECT content_id, manifest, COUNT(*) AS pages, MAX(page_index) AS last_page
                FROM publication_release_page
                WHERE release_id = $release AND node = $node AND extra = $extra
                GROUP BY content_id, manifest
            )
            SELECT sources.content_id, sources.pages,
            """ + " " + ValidReleaseSource + " FROM sources;";
        var sources = new List<string>();
        var count = 0;
        var valid = true;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            count += rows.GetInt32(1);
            valid &= rows.GetBoolean(2);
            sources.Add(rows.GetString(0));
        }
        return new(count, valid, sources);
    }

    private static string ValidReleaseSource => """
        EXISTS (
            SELECT 1 FROM reader_page_manifest manifest
            WHERE manifest.content_id = sources.content_id AND manifest.page_revision = $pageRevision
                AND manifest.fingerprint = sources.manifest AND json_array_length(manifest.pages) > sources.last_page
                AND EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.content_id = sources.content_id AND
        """ + " " + GroupSeriesKeys + LibraryVisibility + "))";

    public ReleasePosition? ReadReleasePosition(ReleaseSequenceKey key, int? index, string? occurrence = null)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, key.Root, key.Series, published: true);
        if (!BindReleaseSequence(command, key)) return null;
        command.Parameters.AddWithValue("$pageRevision", BookReader.PageRevision);
        var positionFilter = occurrence is null ? "page.ordinal = $position" : "page.occurrence_id = $position";
        command.Parameters.AddWithValue("$position", (object?)occurrence ?? index!.Value);
        command.CommandText = """
            SELECT page.ordinal, page.occurrence_id, page.content_id, page.manifest, page.page_index
            FROM publication_release_page page JOIN reader_page_manifest manifest
                ON manifest.content_id = page.content_id AND manifest.page_revision = $pageRevision AND manifest.fingerprint = page.manifest
            WHERE page.release_id = $release AND page.node = $node AND page.extra = $extra AND
            """ + " " + positionFilter + """
                AND EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.content_id = page.content_id AND
            """ + " " + GroupSeriesKeys + LibraryVisibility + ");";
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(rows.GetInt32(0), ReadText(rows, 1), new(rows.GetString(2), rows.GetString(3), rows.GetInt32(4))) : null;
    }

    private static bool BindReleaseSequence(SqliteCommand command, ReleaseSequenceKey key)
    {
        if (ReleaseLayoutWork(command, key.Root) is null) return false;
        command.Parameters.AddWithValue("$release", key.Release);
        command.Parameters.AddWithValue("$revision", key.Revision);
        command.Parameters.AddWithValue("$node", key.Node ?? "");
        command.Parameters.AddWithValue("$extra", key.Extras);
        command.CommandText = """
            SELECT 1 FROM publication_release release
            WHERE release.id = $release AND release.revision = $revision AND
            """ + " " + ReleaseLayoutScope + ";";
        return command.ExecuteScalar() is not null;
    }

    public ILookup<string, ReaderSource> ReadReleaseAssets(Guid root, string series, IEnumerable<string> contents)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        command.Parameters.AddWithValue("$contents", JsonSerializer.Serialize(contents.Distinct(StringComparer.Ordinal)));
        command.CommandText = """
            SELECT f.id, f.root_id, f.series_key, folder.path, f.relative_path, f.size, f.modified_at, content.sha256,
                f.scan_stamp, f.extension, content.id
            FROM json_each($contents) selected JOIN library_file f ON f.content_id = selected.value AND f.root_id = $root
            JOIN library_content content ON content.id = f.content_id JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE
            """ + " " + GroupSeriesKeys + LibraryVisibility + " ORDER BY f.relative_path, f.id;";
        using var rows = command.ExecuteReader();
        var assets = new List<(string Content, ReaderSource Source)>();
        while (rows.Read())
            assets.Add((rows.GetString(10), new(rows.GetString(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3),
                rows.GetString(4), rows.GetInt64(5), rows.GetDateTimeOffset(6), rows.GetFieldValue<byte[]>(7),
                ReadText(rows, 8), rows.GetString(9))));
        return assets.ToLookup(asset => asset.Content, asset => asset.Source, StringComparer.Ordinal);
    }

    public Dictionary<string, int?> ReadReleaseAssignedPageCounts(Guid root, string series, string id)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is null) return [];
        command.Parameters.AddWithValue("$release", id);
        command.Parameters.AddWithValue("$includeDefault", false);
        command.CommandText = ScopedPublicationAssignments + """

            SELECT DISTINCT content.id, content.archive_page_count
            FROM scoped JOIN library_content content ON content.id = scoped.content_id
            WHERE scoped.release_id = $release;
            """;
        var counts = new Dictionary<string, int?>(StringComparer.Ordinal);
        using var rows = command.ExecuteReader();
        while (rows.Read()) counts.Add(rows.GetString(0), ReadInt(rows, 1));
        return counts;
    }

    public int ReadReleaseCanonicalCount(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", Guid.Empty);
        command.CommandText = "WITH " + ChapterStateQueries + " SELECT COUNT(DISTINCT canonical_id) FROM chapter_tuples;";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string PublicationReleaseReference(string content) => $$"""
        (EXISTS(SELECT 1 FROM publication_release_source used WHERE used.content_id = {{content}})
            OR EXISTS(SELECT 1 FROM publication_release_assignment used
                JOIN publication_release release ON release.id = used.release_id AND NOT release.retired
                JOIN library_file live ON live.id = used.file_id AND live.content_id = used.content_id
                WHERE used.content_id = {{content}}))
        """;

    public bool IsLayoutSource(Guid root, string series, string file, string content)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        command.Parameters.AddWithValue("$file", file);
        command.Parameters.AddWithValue("$content", content);
        command.CommandText = """
            SELECT 1 FROM library_file f
            WHERE f.root_id = $root AND f.id = $file AND f.content_id = $content AND
            """ + " " + GroupSeriesKeys + LibraryVisibility + ";";
        return command.ExecuteScalar() is not null;
    }

    private static bool ValidateReleaseSources(SqliteCommand command, IEnumerable<IGrouping<string, PhysicalReleasePage>> sources)
    {
        command.Parameters.AddWithValue("$pageRevision", BookReader.PageRevision);
        var content = command.Parameters.Add("$content", SqliteType.Text);
        command.CommandText = """
            SELECT manifest.fingerprint, json_array_length(manifest.pages)
            FROM reader_page_manifest manifest
            WHERE manifest.content_id = $content AND manifest.page_revision = $pageRevision AND manifest.fingerprint IS NOT NULL
                AND NOT EXISTS(SELECT 1 FROM file_operation operation WHERE operation.content_id = manifest.content_id
                    AND (operation.deletion_kind IS NOT NULL OR operation.quarantine_keep_file IS NOT NULL)
                    AND operation.state IN ('applying', 'restoring'))
                AND EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.content_id = manifest.content_id AND
            """ + " " + GroupSeriesKeys + LibraryVisibility + ");";
        foreach (var source in sources)
        {
            content.Value = source.Key;
            using var rows = command.ExecuteReader();
            if (!rows.Read()) return false;
            var fingerprint = rows.GetString(0);
            var count = rows.GetInt32(1);
            if (source.Any(page => page.Manifest != fingerprint || page.Index >= count)) return false;
        }
        return true;
    }

    private const string ReleaseLayoutScope = """
        (NOT release.retired AND (release.work_id = $workId OR EXISTS
            (SELECT 1 FROM catalog_work_redirect WHERE previous_id = release.work_id AND work_id = $workId)))
        """;

    private static string? ReleaseLayoutWork(SqliteCommand command, Guid root)
    {
        if (!GroupExists(command, published: true)) return null;
        AddWorkKey(command, root);
        return command.Parameters["$workId"].Value as string;
    }

    private static ReleaseLayoutEdition? ReadReleaseLayout(SqliteCommand command, string work, string id, long? revision)
    {
        command.Parameters.AddWithValue("$release", id);
        command.Parameters.AddWithValue("$revision", (object?)revision ?? DBNull.Value);
        command.CommandText = """
            SELECT revision.revision, revision.layout
            FROM publication_release release JOIN publication_release_revision revision ON revision.release_id = release.id
                AND revision.revision = COALESCE($revision, release.revision)
            WHERE release.id = $release AND
            """ + " " + ReleaseLayoutScope + ";";
        using var rows = command.ExecuteReader();
        if (rows.Read()) return new(id, rows.GetInt64(0), id == work, JsonSerializer.Deserialize<ReleaseLayout>(rows.GetString(1))!);
        return id == work && revision is null or 0 ? new(id, 0, true, new("Default", null, null, null, [])) : null;
    }
}
