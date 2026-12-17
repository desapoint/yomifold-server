using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private const int YomiCatalogVersion = 4;

    internal static void CreateYomiCatalogTriggers(SqliteCommand command)
    {
        string[] tables = ["file_association_review", "content_metadata", "series_metadata_binding", "content_chapter",
            "inferred_volume_chapters", "edition_volume_manifest", "edition_volume_release", "chapter_volume_link",
            "catalog_work_alias", "catalog_work_redirect", "canonical_chapter", "canonical_chapter_mapping",
            "chapter_automatic_mapping", "chapter_mapping_exclusion", "reader_chapter_alignment", "reader_chapter_starts",
            "reader_page_manifest", "structure_archive_extraction"];
        var triggers = tables.SelectMany(table => new[] { "INSERT", "UPDATE", "DELETE" }
            .Select(action => Trigger(table, action, action)));
        command.CommandText = string.Join('\n', triggers.Concat([
            Trigger("library_file", "INSERT", "INSERT"), Trigger("library_file", "DELETE", "DELETE"),
            Trigger("library_file", "UPDATE", "UPDATE OF root_id, relative_path, extension, content_id, series_key, chapter_hint, volume_hint, scan_chapters"),
            Trigger("library_folder", "UPDATE", "UPDATE OF kind, path"),
            Trigger("library_root", "UPDATE", "UPDATE OF state", "WHEN (NEW.state = 'unavailable') IS NOT (OLD.state = 'unavailable')"),
            Trigger("library_content", "UPDATE", "UPDATE OF archive_page_count, manual_volume"),
            Trigger("series_metadata", "UPDATE", "UPDATE OF status, total_chapters"),
        ]));
        command.ExecuteNonQuery();

        static string Trigger(string table, string name, string action, string condition = "") =>
            $"CREATE TRIGGER yomi_catalog_epoch_{table}_{name.ToLowerInvariant()} AFTER {action} ON {table} {condition} " +
            "BEGIN UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1; END;";
    }

    public YomiCatalogSnapshot ReadYomiCatalogSnapshot(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", series);
        return ReadYomiCatalogSnapshot(command);
    }

    public long ReadChapterMappingGeneration()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT generation FROM yomi_catalog_epoch WHERE id = 1;";
        return (long)command.ExecuteScalar()!;
    }

    private static YomiCatalogSnapshot ReadYomiCatalogSnapshot(SqliteCommand command)
    {
        if (!command.Parameters.Contains("$policy")) command.Parameters.AddWithValue("$policy", BookReader.PageRevision);
        if (!command.Parameters.Contains("$catalogVersion")) command.Parameters.AddWithValue("$catalogVersion", YomiCatalogVersion);
        command.CommandText = """
            SELECT epoch.generation, projection.chapters, mapping.revision FROM yomi_catalog_epoch epoch
            LEFT JOIN yomi_catalog_projection projection ON projection.root_id = $root AND projection.series_key = $series
                AND projection.generation = epoch.generation - epoch.review_generation AND projection.page_policy = $policy
                AND projection.catalog_version = $catalogVersion
            LEFT JOIN simple_chapter_mapping mapping ON mapping.root_id = $root AND mapping.series_key = $series AND NOT mapping.dirty
            WHERE epoch.id = 1;
            """;
        using var row = command.ExecuteReader();
        row.Read();
        return new(row.GetInt64(0), row.IsDBNull(1) ? null : JsonSerializer.Deserialize<MihonReleaseEntry[]>(row.GetString(1)),
            row.IsDBNull(2) ? null : row.GetInt64(2));
    }

    public bool YomiCatalogIsCurrent(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", series);
        command.Parameters.AddWithValue("$policy", BookReader.PageRevision);
        command.Parameters.AddWithValue("$catalogVersion", YomiCatalogVersion);
        command.CommandText = """
            SELECT 1 FROM yomi_catalog_projection projection JOIN yomi_catalog_epoch epoch ON epoch.id = 1
                AND projection.generation = epoch.generation - epoch.review_generation
            WHERE projection.root_id = $root AND projection.series_key = $series AND projection.page_policy = $policy
                AND projection.catalog_version = $catalogVersion;
            """;
        return command.ExecuteScalar() is not null;
    }

    public bool IsYomiPublishedRoot(Guid root)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.CommandText = """
            SELECT 1 FROM library_root root JOIN library_folder folder ON folder.root_id = root.id
            WHERE root.id = $root AND root.state <> 'unavailable' AND folder.kind IN ('library', 'both');
            """;
        return command.ExecuteScalar() is not null;
    }

    public bool CanReadYomiSpan(Guid root, YomiVirtualChapter chapter)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, chapter.Series, published: true);
        command.Parameters.AddWithValue("$content", chapter.Span.Content);
        command.Parameters.AddWithValue("$manifest", chapter.Span.Manifest);
        command.Parameters.AddWithValue("$policy", chapter.PagePolicy);
        command.CommandText = """
            SELECT 1 FROM reader_page_manifest manifest WHERE manifest.content_id = $content AND manifest.page_revision = $policy
                AND manifest.fingerprint = $manifest
                AND EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.content_id = $content AND
            """ + " " + GroupSeriesKeys + LibraryVisibility + ");";
        return command.ExecuteScalar() is not null;
    }

    public MihonReleaseEntry[]? SaveYomiCatalog(Guid root, string series, YomiCatalogSnapshot expected, IReadOnlyList<YomiCatalogRow> rows)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        var snapshot = ReadYomiCatalogSnapshot(command);
        if (snapshot.Generation != expected.Generation || snapshot.MappingRevision != expected.MappingRevision ||
            ReleaseLayoutWork(command, root) is not { } work) return null;
        if (snapshot.Chapters is { } ready) return ready;

        var spans = rows.Select(row => row.Span).OfType<YomiSpan>().Distinct().ToArray();
        var previous = ReadWorkVirtualChapters(command);
        var oldLinks = ReadLegacyChapterLinks(command, spans.Select(span => span.Content));
        var assigned = MatchVirtualChapters(work, series, spans, previous, oldLinks);

        command.Parameters.AddWithValue("$assigned", JsonSerializer.Serialize(assigned.Values));
        var chapters = YomiCatalogOrder.Sort(rows, assigned);
        command.Parameters.AddWithValue("$chapters", JsonSerializer.Serialize(chapters));
        command.CommandText = """
            UPDATE yomi_virtual_chapter SET active = 0 WHERE root_id = $root AND active AND
                (work_id = $workId OR work_id IN (SELECT previous_id FROM catalog_work_redirect WHERE work_id = $workId))
                AND id NOT IN (SELECT value ->> 'Id' FROM json_each($assigned));
            INSERT INTO yomi_virtual_chapter(root_id, id, work_id, series_key, content_id, canonical_id, manifest, page_policy,
                first_page, page_count, page_revision, legacy_unversioned, active, sequence_revision)
            SELECT $root, value ->> 'Id', $workId, $series, value ->> '$.Span.Content', value ->> '$.Span.Canonical',
                value ->> '$.Span.Manifest', $policy, value ->> '$.Span.First', value ->> '$.Span.Count',
                value ->> 'Revision', value ->> 'LegacyUnversioned', 1, value ->> '$.Span.Sequence' FROM json_each($assigned) WHERE TRUE
            ON CONFLICT(root_id, id) DO UPDATE SET work_id = excluded.work_id, series_key = excluded.series_key,
                canonical_id = excluded.canonical_id, first_page = excluded.first_page, page_count = excluded.page_count,
                page_revision = excluded.page_revision, legacy_unversioned = excluded.legacy_unversioned, active = 1,
                sequence_revision = excluded.sequence_revision;
            INSERT INTO yomi_catalog_projection(root_id, series_key, generation, page_policy, chapters, catalog_version)
            SELECT $root, $series, generation - review_generation, $policy, $chapters, $catalogVersion
                FROM yomi_catalog_epoch WHERE id = 1
            ON CONFLICT(root_id, series_key) DO UPDATE SET generation = excluded.generation,
                page_policy = excluded.page_policy, chapters = excluded.chapters, catalog_version = excluded.catalog_version;
            DELETE FROM yomi_catalog_projection_content WHERE root_id = $root AND series_key = $series;
            INSERT INTO yomi_catalog_projection_content(root_id, series_key, content_id)
            SELECT DISTINCT $root, $series, f.content_id FROM library_file f
                WHERE f.root_id = $root AND f.content_id IS NOT NULL AND
            """ + " " + GroupSeriesKeys + LibraryVisibility + ";";
        command.ExecuteNonQuery();
        transaction.Commit();
        return chapters;
    }

    public YomiVirtualChapter? ReadYomiVirtualChapter(Guid root, string id)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$id", id);
        command.CommandText = "SELECT " + VirtualChapterColumns + " FROM yomi_virtual_chapter WHERE root_id = $root AND id = $id;";
        using var row = command.ExecuteReader();
        return row.Read() ? ReadVirtualChapter(row) : null;
    }

    public YomiVirtualChapter? ReadYomiExactLegacyRange(Guid root, YomiChapterSlice legacy)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$content", legacy.ContentId);
        command.Parameters.AddWithValue("$policy", legacy.PageRevision);
        command.Parameters.AddWithValue("$first", legacy.FirstPage);
        command.Parameters.AddWithValue("$count", legacy.PageCount);
        command.CommandText = "SELECT " + VirtualChapterColumns + """
             FROM yomi_virtual_chapter WHERE root_id = $root AND active AND content_id = $content AND page_policy = $policy
                AND first_page = $first AND page_count = $count AND sequence_revision IS NULL;
            """;
        var matches = new List<YomiVirtualChapter>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var entry = ReadVirtualChapter(rows);
            if (legacy.Manifest == entry.Span.Manifest || legacy.Manifest is null && legacy.Id == entry.Span.LegacyId)
                matches.Add(entry);
        }
        return matches is [var exact] ? exact with { Id = legacy.Id, Revision = legacy.PageRevision, LegacyUnversioned = true } : null;
    }

    public bool IsYomiWork(Guid root, string series, string previousWork)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is not { } work) return false;
        if (work == previousWork) return true;
        command.Parameters.AddWithValue("$previous", previousWork);
        command.CommandText = "SELECT 1 FROM catalog_work_redirect WHERE previous_id = $previous AND work_id = $workId;";
        return command.ExecuteScalar() is not null;
    }

    public IReadOnlyList<YomiRegistryAudit> ReadYomiRegistryAudit(Guid root, int offset, int limit)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$offset", offset);
        command.Parameters.AddWithValue("$limit", limit);
        command.CommandText = """
            SELECT entry.id, entry.content_id, CASE WHEN entry.active AND EXISTS (
                SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.content_id = entry.content_id
            """ + LibraryVisibility + """
            ) THEN 'active' ELSE 'retired' END AS state
            FROM yomi_virtual_chapter entry WHERE entry.root_id = $root
            UNION ALL
            SELECT legacy.id, legacy.content_id, CASE WHEN (
                SELECT COUNT(*) FROM yomi_virtual_chapter equivalent
                WHERE equivalent.root_id = $root AND equivalent.active AND equivalent.content_id = legacy.content_id
                    AND equivalent.page_policy = legacy.page_revision AND equivalent.manifest = legacy.manifest
                    AND equivalent.first_page = legacy.first_page AND equivalent.page_count = legacy.page_count
            ) = 1 THEN 'alias' ELSE 'unverified' END FROM yomi_chapter_slice legacy
            WHERE legacy.root_id = $root AND NOT EXISTS (SELECT 1 FROM yomi_virtual_chapter chapter
                WHERE chapter.root_id = legacy.root_id AND chapter.id = legacy.id)
            ORDER BY state DESC, id LIMIT $limit OFFSET $offset;
            """;
        var result = new List<YomiRegistryAudit>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        return result;
    }

    private const string VirtualChapterColumns =
        "id, work_id, series_key, content_id, canonical_id, manifest, first_page, page_count, page_policy, page_revision, legacy_unversioned, active, sequence_revision";

    private static YomiVirtualChapter ReadVirtualChapter(SqliteDataReader row) =>
        new(row.GetString(0), row.GetString(1), row.GetString(2),
            new(row.GetString(3), row.GetString(4), row.GetString(5), row.GetInt32(6), row.GetInt32(7), ReadText(row, 12)),
            row.GetInt32(8), row.GetInt32(9), row.GetBoolean(10), row.GetBoolean(11));

    private static YomiVirtualChapter[] ReadWorkVirtualChapters(SqliteCommand command)
    {
        command.CommandText = "SELECT " + VirtualChapterColumns + """
             FROM yomi_virtual_chapter WHERE root_id = $root
                AND (work_id = $workId OR work_id IN (SELECT previous_id FROM catalog_work_redirect WHERE work_id = $workId));
            """;
        var result = new List<YomiVirtualChapter>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) result.Add(ReadVirtualChapter(rows));
        return [.. result];
    }

    private static YomiChapterSlice[] ReadLegacyChapterLinks(SqliteCommand command, IEnumerable<string> contents)
    {
        command.Parameters.AddWithValue("$contents", JsonSerializer.Serialize(contents.Distinct(StringComparer.Ordinal)));
        command.CommandText = """
            SELECT legacy.id, legacy.content_id, legacy.first_page, legacy.page_count, legacy.page_revision, legacy.manifest
            FROM json_each($contents) content JOIN yomi_chapter_slice legacy ON legacy.root_id = $root AND legacy.content_id = content.value
            WHERE NOT EXISTS (SELECT 1 FROM yomi_virtual_chapter current WHERE current.root_id = $root AND current.id = legacy.id)
            ORDER BY legacy.id;
            """;
        var result = new List<YomiChapterSlice>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2), rows.GetInt32(3), rows.GetInt32(4), ReadText(rows, 5)));
        return [.. result];
    }

    private static Dictionary<YomiSpan, YomiVirtualChapter> MatchVirtualChapters(string work, string series, YomiSpan[] spans,
        YomiVirtualChapter[] previous, YomiChapterSlice[] legacyLinks)
    {
        var assigned = new Dictionary<YomiSpan, YomiVirtualChapter>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var prior = previous.ToLookup(entry => (entry.Span.Content, entry.Span.Manifest));
        var legacy = legacyLinks.ToLookup(entry => (entry.ContentId, entry.FirstPage, entry.PageCount));
        var current = spans.ToLookup(span => span.Content, span => span.Canonical);
        foreach (var span in spans)
        {
            var candidates = prior[(span.Content, span.Manifest)]
                .Where(entry => entry.PagePolicy == BookReader.PageRevision && entry.Revision < int.MaxValue && !used.Contains(entry.Id)).ToArray();
            var exact = candidates.Where(entry => entry.Span.First == span.First && entry.Span.Count == span.Count &&
                (entry.Span.Canonical == span.Canonical || !current[span.Content].Contains(entry.Span.Canonical))).ToArray();
            var sameChapter = candidates.Where(entry => entry.Span.Canonical == span.Canonical &&
                (entry.Active || entry.Span.First == span.First && entry.Span.Count == span.Count)).ToArray();
            var existing = exact is [var scope] ? scope : sameChapter is [var chapter] ? chapter : null;
            if (existing is not null)
            {
                var boundsChanged = existing.Span.First != span.First || existing.Span.Count != span.Count || existing.Span.Sequence != span.Sequence;
                used.Add(existing.Id);
                assigned.Add(span, existing with { Span = span, Revision = existing.Revision + (boundsChanged ? 1 : 0),
                    LegacyUnversioned = existing.LegacyUnversioned && !boundsChanged });
                continue;
            }
            var links = legacy[(span.Content, span.First, span.Count)].Where(entry => span.Sequence is null && entry.PageRevision == BookReader.PageRevision &&
                (entry.Manifest == span.Manifest || entry.Manifest is null && entry.Id == span.LegacyId) && !used.Contains(entry.Id)).ToArray();
            var old = links.FirstOrDefault(entry => entry.Id == span.LegacyId) ?? (links is [var unique] ? unique : null);
            var id = old?.Id ?? Guid.NewGuid().ToString("N");
            used.Add(id);
            assigned.Add(span, new(id, work, series, span, BookReader.PageRevision, BookReader.PageRevision, old is not null, true));
        }
        return assigned;
    }
}
