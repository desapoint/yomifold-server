using System.Text.Json;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record MihonReleaseExport(string ReleaseId, string Order, string Numbering)
{
    public bool IsValid() => ReleaseLayout.IsId(ReleaseId, 32) &&
        Order is "layout" or "number" && Numbering is "release" or "sequential";
}

internal sealed record MihonReleaseEntry(string ContentId, string Title, string? Chapter);
internal sealed record MihonLayoutIdentity(string ReleaseId, string Node, string SeriesKey, long Revision)
{
    public int? PageRevision => Revision <= (int.MaxValue - BookReader.PageRevision) / 1000
        ? (int)(Revision * 1000) + BookReader.PageRevision : null;
}

internal sealed partial class LibraryStore
{
    public MihonReleaseExport? ReadMihonReleaseExport(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        return ReleaseLayoutWork(command, root) is null ? null : ReadMihonReleaseExport(command);
    }

    private static MihonReleaseExport? ReadMihonReleaseExport(SqliteCommand command)
    {
        command.CommandText = """
            SELECT export.release_id, export.sort_order, export.numbering
            FROM mihon_release_export export JOIN publication_release release ON release.id = export.release_id
            WHERE export.root_id = $root AND export.work_id = $workId AND NOT release.retired;
            """;
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(rows.GetString(0), rows.GetString(1), rows.GetString(2)) : null;
    }

    public bool SaveMihonReleaseExport(Guid root, string series, MihonReleaseExport? export)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction();
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is not { } work) return false;
        if (export is null)
        {
            command.CommandText = "DELETE FROM mihon_release_export WHERE root_id = $root AND work_id = $workId;";
        }
        else
        {
            var layout = ReadReleaseLayout(command, work, export.ReleaseId, null);
            if (layout is null || layout.Layout.Items.All(item => item.Page is null || item.Extra)) return false;
            command.Parameters.AddWithValue("$sort", export.Order);
            command.Parameters.AddWithValue("$numbering", export.Numbering);
            var entries = layout.Layout.Items.Where(item => item.Kind == "chapter").Select(item => item.Id).Append(ReleaseLayout.OtherPages)
                .Select(node => new { Id = MihonLayoutId(layout.Id, node), Node = node });
            command.Parameters.AddWithValue("$exportEntries", JsonSerializer.Serialize(entries));
            var otherPages = layout.Layout.PageSequences().FirstOrDefault(sequence => sequence.Node == ReleaseLayout.OtherPages)?.Pages;
            command.Parameters.AddWithValue("$otherPages", JsonSerializer.Serialize(otherPages ?? []));
            command.CommandText = """
                INSERT OR IGNORE INTO mihon_release_entry(id, release_id, node)
                SELECT value ->> 'Id', $release, value ->> 'Node' FROM json_each($exportEntries);
                INSERT OR IGNORE INTO publication_release_page(release_id, node, extra, ordinal, content_id, manifest, page_index, occurrence_id)
                SELECT $release, 'other-pages', 0, key, value ->> 'ContentId', value ->> 'Manifest', value ->> 'Index', value ->> 'Occurrence'
                FROM json_each($otherPages);
                INSERT INTO mihon_release_export(root_id, work_id, release_id, series_key, sort_order, numbering)
                VALUES ($root, $workId, $release, $series, $sort, $numbering)
                ON CONFLICT(root_id, work_id) DO UPDATE SET release_id = excluded.release_id,
                    series_key = excluded.series_key, sort_order = excluded.sort_order, numbering = excluded.numbering;
                """;
        }
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public IReadOnlyList<MihonReleaseEntry>? ReadMihonReleaseEntries(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (ReleaseLayoutWork(command, root) is not { } work || ReadMihonReleaseExport(command) is not { } export) return null;
        if (ReadReleaseLayout(command, work, export.ReleaseId, null) is not { Revision: > 0 } release) return [];
        command.Parameters.AddWithValue("$pageRevision", BookReader.PageRevision);
        command.CommandText = """
            WITH sources AS (
                SELECT page.node, page.content_id, page.manifest, MAX(page.page_index) AS last_page
                FROM publication_release_page page JOIN mihon_release_entry entry
                    ON entry.release_id = page.release_id AND entry.node = page.node
                WHERE page.release_id = $release AND page.extra = 0
                GROUP BY page.node, page.content_id, page.manifest
            )
            SELECT sources.node FROM sources GROUP BY sources.node HAVING MIN(
            """ + " " + ValidReleaseSource + ");";
        var available = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
            while (rows.Read()) available.Add(rows.GetString(0));
        var nodes = release.Layout.Items.Where(item => item.Kind != "page").ToLookup(item => item.ParentId, StringComparer.Ordinal);
        var readable = release.Layout.Items.Where(item => item.Page is not null && !item.Extra)
            .Select(item => item.ParentId).ToHashSet(StringComparer.Ordinal);
        var chapters = nodes[null].SelectMany(item => item.Kind == "volume"
                ? nodes[item.Id].Select(chapter => (Chapter: chapter, Volume: item.Label))
                : [(Chapter: item, Volume: (string?)null)])
            .Where(item => readable.Contains(item.Chapter.Id));
        if (export.Order == "number")
            chapters = chapters.OrderBy(item => item.Volume is { } volume ? BookNumbers.SortKey(volume) : "", StringComparer.Ordinal)
                .ThenBy(item => BookNumbers.SortKey(item.Chapter.Label!), StringComparer.Ordinal);

        var result = new List<MihonReleaseEntry>();
        if (available.Contains(ReleaseLayout.OtherPages))
            result.Add(new(MihonLayoutId(release.Id, ReleaseLayout.OtherPages), "Other mapped pages", null));
        var ordinal = 1;
        foreach (var (chapter, volume) in chapters)
        {
            var heading = volume is null ? $"Chapter {chapter.Label}" : $"Vol. {volume} · Chapter {chapter.Label}";
            if (available.Contains(chapter.Id))
                result.Add(new(MihonLayoutId(release.Id, chapter.Id), chapter.Title is { Length: > 0 } title ? $"{heading} · {title}" : heading,
                    export.Numbering == "sequential" ? ordinal.ToString(CultureInfo.InvariantCulture) : chapter.Label));
            ordinal++;
        }
        result.Reverse();
        return result;
    }

    public MihonLayoutIdentity? ReadMihonLayoutIdentity(Guid root, string content, bool includeExport)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$entry", content);
        if (includeExport)
        {
            command.CommandText = """
                SELECT release.id, entry.node, export.series_key, release.revision
                FROM mihon_release_entry entry JOIN publication_release release ON release.id = entry.release_id
                JOIN mihon_release_export export ON export.release_id = release.id
                WHERE export.root_id = $root AND entry.id = $entry AND NOT release.retired;
                """;
            using var explicitRows = command.ExecuteReader();
            if (explicitRows.Read()) return new(explicitRows.GetString(0), explicitRows.GetString(1), explicitRows.GetString(2), explicitRows.GetInt64(3));
        }

        command.CommandText = """
            SELECT DISTINCT release.id, entry.node, f.series_key, release.revision
            FROM mihon_release_entry entry JOIN publication_release release ON release.id = entry.release_id
            JOIN publication_release_page page ON page.release_id = entry.release_id AND page.node = entry.node AND NOT page.extra
            JOIN library_file f ON f.root_id = $root AND f.content_id = page.content_id
            WHERE entry.id = $entry AND release.id = release.work_id AND NOT release.retired AND f.series_key IS NOT NULL
            """ + LibraryVisibility + " ORDER BY f.series_key;";
        var candidates = new List<MihonLayoutIdentity>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) candidates.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3)));
        using var transaction = database.BeginTransaction(deferred: true);
        foreach (var candidate in candidates)
        {
            using var scope = GroupCommand(database, transaction, root, candidate.SeriesKey, published: true);
            if (ReleaseLayoutWork(scope, root) == candidate.ReleaseId) return candidate;
        }
        return null;
    }

    internal static string MihonLayoutId(string release, string node) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"yomi-layout:{release}:{node}")).AsSpan(0, 16));
}
