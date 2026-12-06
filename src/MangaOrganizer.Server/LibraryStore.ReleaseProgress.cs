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

    // Compatibility for clients using the original AniList-only endpoint.
    public int? ReadReleaseProgressProvider(Guid root, string series, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        return GroupExists(command, published) ? ReadMetadata(command)?.ProviderId : null;
    }

    public bool SaveReleaseProgress(Guid root, string series, bool published, AniListReleaseProgress progress)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction();
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published) || GroupHasActiveIntakeTransfer(command)) return false;
        command.Parameters.AddWithValue("$status", (object?)progress.Status ?? DBNull.Value);
        command.Parameters.AddWithValue("$chapters", (object?)progress.TotalChapters ?? DBNull.Value);
        command.Parameters.AddWithValue("$volumes", (object?)progress.TotalVolumes ?? DBNull.Value);
        command.Parameters.AddWithValue("$provider", progress.ProviderId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var now = DateTimeOffset.UtcNow;
        command.Parameters.AddWithValue("$now", now);
        var origin = MetadataRefreshPlan.AniList(progress.ProviderId, now);
        var origins = new Dictionary<string, MetadataFieldOrigin>();
        if (progress.Status is not null) origins["status"] = origin;
        if (progress.TotalChapters is not null) origins["chapters"] = origin;
        if (progress.TotalVolumes is not null) origins["volumes"] = origin;
        command.Parameters.AddWithValue("$origins", System.Text.Json.JsonSerializer.Serialize(origins));
        command.CommandText = $$"""
            UPDATE series_metadata SET status = COALESCE($status, status),
                total_chapters = COALESCE($chapters, total_chapters), total_volumes = COALESCE($volumes, total_volumes),
                updated_at = $now, field_origins = json_patch(COALESCE(field_origins, '{}'), $origins)
            WHERE id = ({{MetadataIdForGroup}}) AND EXISTS(SELECT 1 FROM series_metadata_provider link
                WHERE link.series_id = series_metadata.id AND link.provider = 'anilist' AND link.external_id = $provider);
            """;
        if (command.ExecuteNonQuery() == 0) return false;

        AddWorkKey(command, root);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return true;
    }
}
