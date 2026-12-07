using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ChapterVolume(string Chapter, string Volume);
internal sealed record SeriesChapterMapRequest(string? SeriesKey, string? ProviderId, ChapterVolume?[]? Entries);
internal sealed record SeriesChapterMapEdit(string SeriesKey, string ProviderId, ChapterVolume[]? Entries);
internal sealed record SavedSeriesChapterMap(string? ProviderId, ChapterVolume[] Entries, ChapterVolume[] Reviewed);

internal sealed partial class LibraryStore
{
    private static bool HasFilelessSeriesMap(SqliteCommand command)
    {
        if (GroupExists(command)) return false;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM active_series_provider_chapter_volume WHERE series_id = (" + MetadataIdForGroup + "));";
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    internal SavedSeriesChapterMap? ReadSeriesChapterMap(Guid root, string key, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, key, published);
        if (!GroupExists(command, published) && GroupExists(command)) return null;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var metadataId = command.ExecuteScalar() as string;
        var reviewed = ReadChapterVolumes(command, "SELECT DISTINCT chapter, volume FROM chapter_volume_link f WHERE f.root_id = $root AND " + GroupSeriesKeys);
        if (metadataId is null) return new(null, [], reviewed);

        command.Parameters.AddWithValue("$metadataId", metadataId);
        command.CommandText = "SELECT external_id FROM series_metadata_provider WHERE series_id = $metadataId AND provider = 'mangadex';";
        return new(command.ExecuteScalar() as string,
            ReadChapterVolumes(command, "SELECT chapter, volume FROM active_series_provider_chapter_volume WHERE series_id = $metadataId AND provider = 'mangadex'"),
            reviewed);
    }

    private static ChapterVolume[] ReadChapterVolumes(SqliteCommand command, string query)
    {
        command.CommandText = query;
        using var rows = command.ExecuteReader();
        var result = new List<ChapterVolume>();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1)));
        return result.ToArray();
    }

    private static string? WriteSeriesChapterMap(SqliteCommand group, SeriesChapterMapEdit edit, bool published)
    {
        if (!GroupExists(group, published) && GroupExists(group)) return null;
        group.Parameters.AddWithValue("$providerId", edit.ProviderId);
        group.CommandText = "SELECT series_id FROM series_metadata_provider WHERE provider = 'mangadex' AND external_id = $providerId"
            + " AND series_id = (" + MetadataIdForGroup + ");";
        if (group.ExecuteScalar() is not string metadataId) return null;
        if (edit.Entries is null) return metadataId;

        group.Parameters.AddWithValue("$metadataId", metadataId);
        group.Parameters.AddWithValue("$entries", JsonSerializer.Serialize(edit.Entries));
        group.CommandText = """
            DELETE FROM series_provider_chapter_volume
            WHERE series_id = $metadataId AND provider = 'mangadex';
            INSERT INTO series_provider_chapter_volume(series_id, provider, external_id, chapter, volume)
            SELECT $metadataId, 'mangadex', $providerId, value ->> 'Chapter', value ->> 'Volume' FROM json_each($entries);
            INSERT INTO cover_reading_invalidate VALUES ($metadataId, NULL);
            """;
        group.ExecuteNonQuery();
        return metadataId;
    }
}
