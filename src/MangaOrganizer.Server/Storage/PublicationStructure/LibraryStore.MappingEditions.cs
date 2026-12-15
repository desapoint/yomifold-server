using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record MappingEdition(string? Edition, string? Language, string? ReviewedEditions, string? Releases)
{
    public bool Matches(MappingEdition other) => string.Equals(Edition, other.Edition, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Language, other.Language, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ReviewedEditions, other.ReviewedEditions, StringComparison.Ordinal) &&
        string.Equals(Releases, other.Releases, StringComparison.Ordinal);
}

internal sealed partial class LibraryStore
{
    internal static void CreateMappingEditionTriggers(Microsoft.Data.Sqlite.SqliteCommand command)
    {
        string[] tables = ["release_tag", "edition_volume_release", "edition_volume_manifest"];
        command.CommandText = string.Join('\n', tables.SelectMany(table => new[] { "INSERT", "UPDATE", "DELETE" }.Select(action =>
        {
            var key = table == "edition_volume_manifest" ? "id" : "content_id";
            var changes = action switch { "INSERT" => $"NEW.{key}", "DELETE" => $"OLD.{key}", _ => $"OLD.{key}, NEW.{key}" };
            var affected = key == "id" ? $"SELECT content_id FROM edition_volume_release WHERE manifest_id IN ({changes})" : changes;
            return $"""
                CREATE TRIGGER simple_chapter_mapping_{table}_edition_{action.ToLowerInvariant()} AFTER {action} ON {table}
                BEGIN
                    UPDATE yomi_catalog_epoch SET generation = generation + 1 WHERE id = 1;
                    UPDATE simple_chapter_mapping SET dirty = 1 WHERE NOT dirty AND EXISTS (
                        SELECT 1 FROM library_file file WHERE file.content_id IN ({affected}) AND file.root_id = simple_chapter_mapping.root_id
                            AND (file.series_key = simple_chapter_mapping.series_key OR
                                EXISTS (SELECT 1 FROM json_each(plan, '$.files') source WHERE source.value = file.id)));
                END;
                """;
        })));
        command.ExecuteNonQuery();
    }

    public Dictionary<string, MappingEdition> ReadMappingEditions(Guid root, string series, IEnumerable<string> contents)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$contents", JsonSerializer.Serialize(contents.Distinct(StringComparer.Ordinal)));
        command.Parameters.AddWithValue("$includeDefault", true);
        command.CommandText = ScopedPublicationAssignments + $$"""
            SELECT source.value, NULLIF(TRIM(tag.edition_name), ''), NULLIF(TRIM(tag.language), ''), (
                SELECT group_concat(edition, char(31)) FROM (
                    SELECT DISTINCT lower(trim(manifest.edition)) AS edition
                    FROM edition_volume_release membership JOIN edition_volume_manifest manifest ON manifest.id = membership.manifest_id
                    WHERE membership.content_id = source.value AND manifest.work_key IN ({{GroupWorkKeys}})
                    ORDER BY edition)),
                (SELECT group_concat(release_id, char(31)) FROM (
                    SELECT DISTINCT release_id FROM scoped WHERE content_id = source.value ORDER BY release_id))
            FROM json_each($contents) source LEFT JOIN release_tag tag ON tag.content_id = source.value;
            """;
        using var rows = command.ExecuteReader();
        var result = new Dictionary<string, MappingEdition>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0), new(ReadText(rows, 1), ReadText(rows, 2), ReadText(rows, 3), ReadText(rows, 4)));
        return result;
    }
}
