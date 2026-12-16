using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record ReaderWindowState(long Generation, string Manifest, long? SimpleRevision, string? EvidencePath);

internal sealed partial class LibraryStore
{
    public ReaderWindowState? ReadReaderWindowState(Guid root, string file, string content, bool chapter)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$file", file);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$pageRevision", BookReader.PageRevision);
        command.Parameters.AddWithValue("$chapter", chapter);
        command.CommandText = """
            SELECT epoch.generation, manifest.fingerprint,
                CASE WHEN $chapter THEN (SELECT mapping.revision FROM simple_chapter_mapping mapping
                    WHERE mapping.root_id = f.root_id AND mapping.series_key = f.series_key AND NOT mapping.dirty) END,
                CASE WHEN $chapter THEN (SELECT source.id FROM structure_current_path_snapshot source
                    WHERE source.root_id = f.root_id AND source.location_id = f.id AND source.path_state = 'indexed') END
            FROM library_file f
            JOIN reader_page_manifest manifest ON manifest.content_id = f.content_id AND manifest.page_revision = $pageRevision
            CROSS JOIN yomi_catalog_epoch epoch
            WHERE f.id = $file AND f.root_id = $root AND f.content_id = $content
                AND epoch.id = 1 AND manifest.fingerprint IS NOT NULL
            """ + LibraryVisibility + ";";
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetInt64(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetInt64(2), ReadText(row, 3)) : null;
    }

    public ReaderLayoutChoice[] ReadReaderLayoutChoices(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is null) return [];
        command.CommandText = """
            SELECT release.id, revision.layout ->> 'Name', (
                SELECT COUNT(*) FROM publication_release_page page WHERE page.release_id = release.id AND page.node = '' AND NOT page.extra
            ) AS pages
            FROM publication_release release JOIN publication_release_revision revision
                ON revision.release_id = release.id AND revision.revision = release.revision
            WHERE pages > 0 AND
            """ + " " + ReleaseLayoutScope + " ORDER BY release.id <> $workId, revision.layout ->> 'Name', release.id;";
        var choices = new List<ReaderLayoutChoice>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) choices.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt32(2)));
        return [.. choices];
    }

    public long? ReadActiveReaderLayoutRevision(Guid root, string series, string release)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        return ActiveReaderLayoutRevision(command, root, release);
    }

    private static long? ActiveReaderLayoutRevision(SqliteCommand command, Guid root, string release)
    {
        if (ReleaseLayoutWork(command, root) is null) return null;
        command.Parameters.AddWithValue("$release", release);
        command.CommandText = "SELECT revision FROM publication_release release WHERE id = $release AND " + ReleaseLayoutScope;
        return command.ExecuteScalar() as long?;
    }

    public MappedReading? ReadMappedReading(Guid owner, string window)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$window", window);
        return ReadMappedReading(command, "window_id = $window");
    }

    public MappedReading? ReadLegacyReleasePosition(Guid owner, ReaderWindow window)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$root", window.Source.RootId);
        command.Parameters.AddWithValue("$series", window.Source.SeriesKey);
        command.Parameters.AddWithValue("$pages", JsonSerializer.Serialize(window.Pages.Select(page => page.Physical)));
        return ReadMappedReading(command, """
            root_id = $root AND series_key = $series AND release_id IS NULL AND EXISTS (
                SELECT 1 FROM json_each($pages) page WHERE (page.value ->> 'ContentId') = source_content_id
                    AND (page.value ->> 'Manifest') = source_manifest AND (page.value ->> 'Index') = source_index)
            """);
    }

    public MappedReading? ReadPreviousMappedAnchor(Guid owner, ReaderSource source, string content, ReaderWindowRequest? request, string? window)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$root", source.RootId);
        command.Parameters.AddWithValue("$series", source.SeriesKey);
        command.Parameters.AddWithValue("$anchor", content);
        command.Parameters.AddWithValue("$window", (object?)window ?? DBNull.Value);
        command.Parameters.AddWithValue("$release", (object?)request?.Release ?? DBNull.Value);
        command.Parameters.AddWithValue("$node", (object?)request?.Node ?? DBNull.Value);
        command.Parameters.AddWithValue("$chapter", request?.Chapter is { } chapter ? BookNumbers.ChapterLabel(chapter) : DBNull.Value);
        command.Parameters.AddWithValue("$volume", request?.Volume is { } volume ? BookNumbers.Canonical(volume) : DBNull.Value);
        return ReadMappedReading(command, """
            root_id = $root AND series_key = $series AND anchor_content_id = $anchor AND
            CASE WHEN $window IS NOT NULL THEN window_id = $window
                WHEN $release IS NOT NULL THEN release_id = $release AND ($node IS NULL OR node = $node)
                ELSE release_id IS NULL AND chapter = $chapter AND ($volume IS NULL OR volume = $volume) END
            """);
    }

    public ReadingProgress ReadVerifiedPhysicalProgress(Guid owner, string content, string manifest)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$content", content);
        var position = ReadProgress(command, out var previous);
        return previous == manifest ? position : new(0, 0, false);
    }

    public ReadingResult SaveMappedReading(Guid owner, ReaderWindow window, ReadingChange change, ReadingProgress baseline,
        IReadOnlyCollection<string> canonicalChapters)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$window", window.Id);
        var stored = ReadMappedReading(command, "window_id = $window");
        var current = stored?.Progress ?? baseline;
        var position = stored is null ? baseline.PageIndex : window.FindPosition(stored.Page);
        if (position < 0) return new(current with { PageIndex = 0, Completed = false }, true);
        current = current with
        {
            PageIndex = position,
            Completed = current.Completed && (stored is null || stored.MappingRevision == window.Revision),
            ScrollOffset = stored is null || window.Pages[position].Physical == stored.Page.Physical ? current.ScrollOffset : null,
        };

        using var group = GroupCommand(database, transaction, window.Source.RootId, window.Source.SeriesKey, published: true);
        if (window.Sequence is { } key && ActiveReaderLayoutRevision(group, key.Root, key.Release) != key.Revision)
            return new(current, true);
        command.Parameters.AddWithValue("$update", change.UpdateId);
        command.CommandText = "SELECT 1 FROM reader_mapped_progress_event WHERE owner_id = $owner AND window_id = $window AND update_id = $update;";
        if (command.ExecuteScalar() is not null) return new(current, false);
        if (current.Revision != change.BaseRevision) return new(current, true);

        if (change.Completed == true && canonicalChapters.Count > 0)
        {
            if (!group.Parameters.Contains("$workId")) AddWorkKey(group, window.Source.RootId);
            group.Parameters.AddWithValue("$owner", owner);
            group.Parameters.AddWithValue("$completed", true);
            if (!SaveCanonicalChapterCompletions(group, canonicalChapters)) return new(current, true);
        }

        var page = window.Pages[change.PageIndex];
        var offset = change.ScrollOffset ?? (current.PageIndex == change.PageIndex ? current.ScrollOffset : null);
        var next = new ReadingProgress(change.PageIndex, checked(current.Revision + 1), change.Completed ?? current.Completed, offset);
        command.Parameters.AddWithValue("$root", window.Source.RootId);
        command.Parameters.AddWithValue("$series", window.Source.SeriesKey);
        command.Parameters.AddWithValue("$anchor", window.Anchor);
        command.Parameters.AddWithValue("$chapter", (object?)window.Route.Chapter ?? DBNull.Value);
        command.Parameters.AddWithValue("$volume", (object?)window.Route.Volume ?? DBNull.Value);
        command.Parameters.AddWithValue("$release", (object?)window.Route.Release ?? DBNull.Value);
        command.Parameters.AddWithValue("$node", (object?)window.Route.Node ?? DBNull.Value);
        command.Parameters.AddWithValue("$mapping", window.Revision);
        command.Parameters.AddWithValue("$index", next.PageIndex);
        command.Parameters.AddWithValue("$count", window.Pages.Length);
        command.Parameters.AddWithValue("$content", page.Physical.ContentId);
        command.Parameters.AddWithValue("$manifest", page.Physical.Manifest);
        command.Parameters.AddWithValue("$physical", page.Physical.Index);
        command.Parameters.AddWithValue("$occurrence", (object?)page.Occurrence ?? DBNull.Value);
        command.Parameters.AddWithValue("$offset", (object?)offset ?? DBNull.Value);
        command.Parameters.AddWithValue("$revision", next.Revision);
        command.Parameters.AddWithValue("$completed", next.Completed);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.CommandText = """
            INSERT INTO reader_mapped_progress(owner_id, window_id, root_id, series_key, anchor_content_id, chapter, volume, release_id,
                node, mapping_revision, page_index, page_count, source_content_id, source_manifest, source_index, occurrence_id,
                scroll_offset, revision, completed, updated_at)
            VALUES ($owner, $window, $root, $series, $anchor, $chapter, $volume, $release, $node, $mapping, $index, $count,
                $content, $manifest, $physical, $occurrence, $offset, $revision, $completed, $now)
            ON CONFLICT(owner_id, window_id) DO UPDATE SET root_id = excluded.root_id, series_key = excluded.series_key,
                anchor_content_id = excluded.anchor_content_id, chapter = excluded.chapter, volume = excluded.volume,
                release_id = excluded.release_id, node = excluded.node, mapping_revision = excluded.mapping_revision,
                page_index = excluded.page_index, page_count = excluded.page_count, source_content_id = excluded.source_content_id,
                source_manifest = excluded.source_manifest, source_index = excluded.source_index, occurrence_id = excluded.occurrence_id,
                scroll_offset = excluded.scroll_offset, revision = excluded.revision, completed = excluded.completed, updated_at = excluded.updated_at;
            INSERT INTO reader_mapped_progress_event VALUES ($owner, $window, $update);
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return new(next, false);
    }

    private static MappedReading? ReadMappedReading(SqliteCommand command, string predicate)
    {
        command.CommandText = """
            SELECT page_index, revision, completed, scroll_offset, occurrence_id, source_content_id, source_manifest, source_index, mapping_revision
            FROM reader_mapped_progress WHERE owner_id = $owner AND
            """ + " " + predicate + " ORDER BY updated_at DESC LIMIT 1;";
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(new(rows.GetInt32(0), rows.GetInt32(1), rows.GetBoolean(2), ReadInt(rows, 3)),
            new(ReadText(rows, 4), new(rows.GetString(5), rows.GetString(6), rows.GetInt32(7))), rows.GetString(8)) : null;
    }
}
