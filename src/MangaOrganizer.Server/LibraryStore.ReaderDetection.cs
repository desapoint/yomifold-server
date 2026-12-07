using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ReaderDetectionSource(string RootPath, string RelativePath, long Size, DateTimeOffset ModifiedAt);
internal sealed record ReaderDetectionWork(string WorkKey, int Generation, string? ProviderDetails, IReadOnlyList<ReaderDetectionSource> Sources);

internal sealed partial class LibraryStore
{
    private static string ReaderDetectionLibrary => $$"""
        library_file f JOIN content_metadata link ON link.content_id = f.content_id
        JOIN series_metadata metadata ON metadata.id = link.metadata_id
        JOIN library_folder folder ON folder.root_id = f.root_id AND folder.kind IN ('library', 'both')
        JOIN library_addition addition ON addition.file_id = f.id AND addition.content_id = f.content_id
        WHERE {{LinkedSeriesScope("f", "metadata")}} AND {{ReviewedLocation("f", "link")}}
            AND f.extension IN ('cbz', 'zip', 'cbr', 'rar', 'cb7', '7z', 'pdf', 'epub', 'images')
        """;

    internal static void InitializeReaderDetections(SqliteCommand command) => QueueReaderDetections(command, "1", reconsider: false);

    private static void QueueReaderDetections(SqliteCommand command, string scope, bool reconsider)
    {
        command.CommandText = $$"""
            INSERT INTO reader_profile_detection(work_key)
            SELECT DISTINCT metadata.id FROM {{ReaderDetectionLibrary}} AND ({{scope}})
            ON CONFLICT(work_key) {{(reconsider ? "DO UPDATE SET generation = generation + 1, completed = 0, queued_at = unixepoch('subsec') WHERE profile IS NULL" : "DO NOTHING")}};
            """;
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<string> PendingReaderDetections()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT work_key FROM reader_profile_detection WHERE completed = 0 ORDER BY queued_at DESC, work_key LIMIT 8;";
        using var rows = command.ExecuteReader();
        var work = new List<string>();
        while (rows.Read()) work.Add(rows.GetString(0));
        return work;
    }

    public string? PublishedReaderDetectionKey(ReaderSource source)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$file", source.FileId);
        command.CommandText = $"SELECT metadata.id FROM {ReaderDetectionLibrary} AND f.id = $file;";
        return command.ExecuteScalar() as string;
    }

    public ReaderDetectionWork? ReadReaderDetection(string workKey)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$detectionWork", workKey);
        command.CommandText = """
            SELECT detection.generation, metadata.provider_details FROM reader_profile_detection detection
            LEFT JOIN series_metadata metadata ON metadata.id = detection.work_key
            WHERE detection.work_key = $detectionWork AND detection.completed = 0;
            """;
        int generation;
        string? details;
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read()) return null;
            generation = rows.GetInt32(0);
            details = ReadText(rows, 1);
        }
        command.CommandText = $$"""
            WITH candidates AS (
                SELECT folder.path, f.relative_path, f.size, f.modified_at, f.content_id,
                    ROW_NUMBER() OVER (PARTITION BY f.content_id ORDER BY f.id) AS location
                FROM {{ReaderDetectionLibrary}} AND metadata.id = $detectionWork
                    AND EXISTS (SELECT 1 FROM library_root root WHERE root.id = f.root_id AND root.state <> 'unavailable')
            )
            SELECT path, relative_path, size, modified_at FROM candidates WHERE location = 1
            ORDER BY relative_path, content_id LIMIT 3;
            """;
        var sources = new List<ReaderDetectionSource>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read()) sources.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetDateTimeOffset(3)));
        }
        return new(workKey, generation, details, sources);
    }

    public void FinishReaderDetection(ReaderDetectionWork work, string? profile)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$work", work.WorkKey);
        command.Parameters.AddWithValue("$generation", work.Generation);
        command.Parameters.AddWithValue("$profile", (object?)profile ?? DBNull.Value);
        command.CommandText = """
            UPDATE reader_profile_detection SET completed = 1, profile = $profile
            WHERE work_key = $work AND generation = $generation AND completed = 0;
            """;
        command.ExecuteNonQuery();
    }

    private static string? ReadDetectedProfile(SqliteCommand command)
    {
        command.CommandText = "SELECT profile FROM reader_profile_detection WHERE work_key = $work AND completed = 1;";
        return command.ExecuteScalar() as string;
    }
}
