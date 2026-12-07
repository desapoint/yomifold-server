using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ChapterVolume(string Chapter, string Volume);

internal sealed partial class LibraryStore
{
    // Keep saved publications accessible after the last local file is removed.
    // A still-present but unpublished group is not a published series.
    private static bool HasStoredSeriesMetadata(SqliteCommand command)
    {
        if (GroupExists(command)) return false;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM series_metadata WHERE id = (" + MetadataIdForGroup + "));";
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    internal ChapterVolume[]? ReadReviewedChapterVolumes(Guid root, string key, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, key, published);
        if (!GroupExists(command, published) && !HasStoredSeriesMetadata(command)) return null;
        return ReadChapterVolumes(command, "SELECT DISTINCT chapter, volume FROM chapter_volume_link f WHERE f.root_id = $root AND " + GroupSeriesKeys);
    }

    private static ChapterVolume[] ReadChapterVolumes(SqliteCommand command, string query)
    {
        command.CommandText = query;
        using var rows = command.ExecuteReader();
        var result = new List<ChapterVolume>();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1)));
        return result.ToArray();
    }
}
