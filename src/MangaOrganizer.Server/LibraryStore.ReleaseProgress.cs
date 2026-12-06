namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    internal LinkedMetadata? ReadReleaseProgressWork(Guid root, string series, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        return GroupExists(command, published) ? ReadLinkedMetadata(command, false, false) : null;
    }

    internal bool SaveProviderReleaseProgress(Guid root, string series, bool published, LinkedMetadata expected,
        IReadOnlyDictionary<string, MetadataSourceReading> choices)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published);
        var current = GroupExists(command, published) ? ReadLinkedMetadata(command, false, false) : null;
        if (current is null || current.Id != expected.Id || current.Revision != expected.Revision ||
            !(current.ProviderLinks ?? []).SequenceEqual(expected.ProviderLinks ?? []) ||
            GroupHasActiveIntakeTransfer(command) || GroupHasActiveDeletion(command)) return false;
        var preferences = ReadMetadataProviderConfiguration(database, transaction).Providers;
        if (!MetadataProviderSettings.AllowsSources(preferences, choices.Values.Select(source => source.Origin))) return false;
        var updated = MetadataRefreshPlan.Apply(current.Metadata, choices);
        var origins = choices.Keys.ToDictionary(field => field, field => updated.FieldOrigins![field]);
        command.Parameters.AddWithValue("$status", (object?)updated.Status ?? DBNull.Value);
        command.Parameters.AddWithValue("$chapters", (object?)updated.TotalChapters ?? DBNull.Value);
        command.Parameters.AddWithValue("$volumes", (object?)updated.TotalVolumes ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        command.Parameters.AddWithValue("$origins", System.Text.Json.JsonSerializer.Serialize(origins));
        command.Parameters.AddWithValue("$progressWork", current.Id);
        command.CommandText = """
            UPDATE series_metadata SET status = $status, total_chapters = $chapters, total_volumes = $volumes,
                updated_at = $now, field_origins = json_patch(COALESCE(field_origins, '{}'), $origins)
            WHERE id = $progressWork;
            """;
        if (command.ExecuteNonQuery() != 1) return false;
        AddWorkKey(command, root);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return true;
    }

}
