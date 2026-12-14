using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static readonly JsonSerializerOptions SimpleMappingJson = new(JsonSerializerDefaults.Web);

    internal static void CreateSimpleChapterMappingTriggers(SqliteCommand command)
    {
        string[] tables = ["content_chapter", "file_association_review", "reader_chapter_starts", "publication_release_assignment"];
        var statements = tables.SelectMany(table => new[] { "INSERT", "UPDATE", "DELETE" }.Select(action =>
        {
            var contents = action switch { "INSERT" => "NEW.content_id", "DELETE" => "OLD.content_id", _ => "OLD.content_id, NEW.content_id" };
            return $"""
                CREATE TRIGGER simple_chapter_mapping_{table}_{action.ToLowerInvariant()} AFTER {action} ON {table}
                BEGIN
                    UPDATE simple_chapter_mapping SET dirty = 1 WHERE NOT dirty AND EXISTS (
                        SELECT 1 FROM library_file file WHERE file.content_id IN ({contents}) AND file.root_id = simple_chapter_mapping.root_id
                            AND (file.series_key = simple_chapter_mapping.series_key OR
                                EXISTS (SELECT 1 FROM json_each(plan, '$.files') source WHERE source.value = file.id)));
                END;
                """;
        }));
        command.CommandText = string.Join('\n', statements);
        command.ExecuteNonQuery();
    }

    private static void MarkSimpleChapterMappingDirty(SqliteCommand command)
    {
        command.CommandText = """
            INSERT INTO simple_chapter_mapping(root_id, series_key, dirty) VALUES ($root, $series, 1)
            ON CONFLICT(root_id, series_key) DO UPDATE SET dirty = 1;
            UPDATE simple_chapter_mapping SET dirty = 1 WHERE (root_id <> $root OR series_key <> $series)
                AND EXISTS (SELECT 1 FROM library_file file JOIN json_each(plan, '$.files') source ON source.value = file.id
                    WHERE file.root_id = simple_chapter_mapping.root_id AND file.content_id = $content);
            """;
        command.ExecuteNonQuery();
    }

    public SimpleChapterMapping? ReadSimpleChapterMapping(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", series);
        command.CommandText = "SELECT plan FROM simple_chapter_mapping WHERE root_id = $root AND series_key = $series AND NOT dirty;";
        return command.ExecuteScalar() is string raw ? JsonSerializer.Deserialize<SimpleChapterMapping>(raw, SimpleMappingJson) : null;
    }

    public long? ReadSimpleChapterMappingRevision(Guid root, string series)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", series);
        command.CommandText = "SELECT revision FROM simple_chapter_mapping WHERE root_id = $root AND series_key = $series AND NOT dirty;";
        return command.ExecuteScalar() as long?;
    }

    public (Guid Root, string Series)[] ReadPendingSimpleChapterMappings()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT mapping.root_id, mapping.series_key FROM simple_chapter_mapping mapping
            JOIN library_root root ON root.id = mapping.root_id
            WHERE mapping.dirty = 1 AND root.state NOT IN ('queued', 'scanning', 'unavailable')
            ORDER BY mapping.root_id, mapping.series_key LIMIT 16;
            """;
        using var rows = command.ExecuteReader();
        var pending = new List<(Guid, string)>();
        while (rows.Read()) pending.Add((rows.GetGuid(0), rows.GetString(1)));
        return [.. pending];
    }

    public bool SaveSimpleChapterMapping(Guid root, string series, long generation, SimpleChapterMapping plan)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", series);
        command.Parameters.AddWithValue("$generation", generation);
        command.Parameters.AddWithValue("$plan", JsonSerializer.Serialize(plan, SimpleMappingJson));
        command.CommandText = """
            UPDATE simple_chapter_mapping SET dirty = 0, revision = revision + 1, plan = $plan
            WHERE root_id = $root AND series_key = $series AND dirty AND
                (SELECT generation FROM yomi_catalog_epoch WHERE id = 1) = $generation;
            """;
        if (command.ExecuteNonQuery() == 0) return false;
        command.CommandText = "DELETE FROM yomi_catalog_projection WHERE root_id = $root AND series_key = $series;";
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }
}
