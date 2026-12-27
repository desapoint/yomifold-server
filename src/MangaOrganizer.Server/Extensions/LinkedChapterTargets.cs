using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ChapterTarget(string Id, string Label, string Volume, string Edition, bool Local);

internal sealed partial class LibraryStore
{
    internal static ChapterTarget[] LinkedChapterTargets(SqliteTransaction tx, string work, Guid owner)
    {
        var db = tx.Connection!;
        var targets = new Dictionary<string, ChapterTarget>();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$work", work);
        void Collect(SqliteCommand query)
        {
            using var rows = query.ExecuteReader();
            while (rows.Read())
            {
                var id = rows.GetString(0);
                if (targets.TryGetValue(id, out var existing) && existing.Local) continue;
                targets[id] = new(id, rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetBoolean(4));
                if (targets.Count > 4096) throw new NativeExtensionFailure(409, "Too many chapters to review together.");
            }
        }

        cmd.CommandText = """
            SELECT c.id,c.label,c.volume,c.source,0 FROM chapter_reference c
            JOIN chapter_publication_declaration d ON d.reference_id=c.id AND d.active
            WHERE c.work_id=$work AND c.canonical_id=c.id
            """;
        Collect(cmd);
        cmd.CommandText = """
            SELECT DISTINCT f.root_id,f.series_key FROM chapter_location_work f
            JOIN catalog_work_alias a ON a.work_key=f.work_key WHERE a.work_id=$work LIMIT 17
            """;
        List<(Guid Root, string Series)> groups = [];
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) groups.Add((rows.GetGuid(0), rows.GetString(1)));
        if (groups.Count > 16) throw new NativeExtensionFailure(409, "Too many series groups to review together.");
        foreach (var (root, series) in groups)
        {
            using var group = GroupCommand(db, tx, root, series, true);
            if (!GroupExists(group, true)) continue;
            AddWorkKey(group, root);
            group.Parameters.AddWithValue("$owner", owner);
            group.Parameters.AddWithValue("$targetWork", work);
            group.CommandText = ChapterCatalog(true, progressOnly: true) + """
                SELECT DISTINCT c.canonical_id,t.label,t.volume,t.source,
                    EXISTS(SELECT 1 FROM chapter_assets a JOIN readable USING(content_id)
                        WHERE a.canonical_id=c.canonical_id)
                FROM chapter_refs c JOIN chapter_reference t ON t.id=c.canonical_id
                WHERE c.work_id=$targetWork AND t.work_id=c.work_id AND t.id=t.canonical_id
                    AND (EXISTS(SELECT 1 FROM catalog_logical l WHERE l.identity=c.canonical_id AND l.resolved)
                        OR EXISTS(SELECT 1 FROM chapter_publication_declaration d WHERE d.reference_id=t.id AND d.active))
                """;
            Collect(group);
        }
        return targets.Values.OrderBy(x => x.Volume).ThenBy(x => x.Label).ThenBy(x => x.Id).ToArray();
    }
}
