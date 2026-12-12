using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static string IntakeNumbered => """
        (f.volume_hint IS NOT NULL OR f.chapter_hint IS NOT NULL
            OR EXISTS(SELECT 1 FROM library_content content WHERE content.id = f.content_id AND content.manual_volume IS NOT NULL)
            OR EXISTS(SELECT 1 FROM content_chapter chapter WHERE chapter.content_id = f.content_id)
            OR EXISTS(SELECT 1 FROM active_inferred_volume_chapters volume WHERE volume.content_id = f.content_id)
            OR (
        """ + " " + FinishedOneShot + "))";

    private const string IntakeRouteFolders = """
        library_folder source JOIN library_folder target ON target.root_id =
        """ + IntakeDestination + """

        JOIN library_root source_status ON source_status.id = source.root_id
        JOIN library_root target_status ON target_status.id = target.root_id
        """;

    private const string AvailableIntakeRoute = """
        source.kind IN ('import', 'both') AND target.kind IN ('library', 'both')
            AND source.managed = 1 AND target.managed = 1
            AND source_status.state NOT IN ('queued', 'scanning', 'unavailable')
            AND target_status.state NOT IN ('queued', 'scanning', 'unavailable')
        """;

    private static string IntakeTransferCandidates => """
        SELECT 1 FROM library_file_numbered f,
        """ + " " + IntakeRouteFolders + " WHERE source.root_id = f.root_id AND " + AvailableIntakeRoute + " AND " + ConfirmedSeries + " AND " + IntakeTransferCoverage
            + " AND NOT " + HasPublishedExactCopy;

    private static string IntakeTransferCoverage => "(" + IntakeNumbered + " OR " + ConfirmedPublicationRelease + ")";

    private static string ReadyIntakeTransfer => "(" + ConfirmedSeries + " AND " + IntakeTransferCoverage
        + " AND NOT " + HasPublishedExactCopy + """

        AND EXISTS (SELECT 1 FROM
        """ + " " + IntakeRouteFolders + " WHERE " + AvailableIntakeRoute + """

        AND source.root_id = f.root_id AND source.root_id <> target.root_id))
        """;

    public string? ReadIntakeNaming(Guid root)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        return ReadIntakeNaming(command);
    }

    private static string? ReadIntakeNaming(SqliteCommand command)
    {
        command.CommandText = """
            SELECT COALESCE(naming.pattern, $defaultPattern)
            FROM library_folder folder LEFT JOIN library_intake_naming naming USING (root_id)
            WHERE folder.root_id = $root AND folder.kind IN ('import', 'both');
            """;
        command.Parameters.AddWithValue("$defaultPattern", IntakeNaming.DefaultPattern);
        return command.ExecuteScalar() as string;
    }

    public bool SaveIntakeNaming(Guid root, string pattern)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        if (!CanChangeFolder(command, root)) return false;
        command.Parameters.AddWithValue("$pattern", pattern);
        command.CommandText = """
            INSERT INTO library_intake_naming(root_id, pattern)
            SELECT root_id, $pattern FROM library_folder WHERE root_id = $id AND kind IN ('import', 'both')
            ON CONFLICT(root_id) DO UPDATE SET pattern = excluded.pattern;
            """;
        if (command.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }

    public bool SetIntakeTarget(Guid source, Guid? target)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        if (!CanChangeFolder(command, source)) return false;

        command.CommandText = "SELECT 1 FROM library_folder WHERE root_id = $id AND kind IN ('import', 'both');";
        if (command.ExecuteScalar() is null)
            throw new ArgumentException("Choose a folder configured for Import intake.");

        if (target is { } destination)
        {
            command.Parameters.AddWithValue("$target", destination);
            command.CommandText = "SELECT 1 FROM library_folder WHERE root_id = $target AND kind IN ('library', 'both');";
            if (command.ExecuteScalar() is null)
                throw new ArgumentException("Choose a configured library folder as the intake target.");
            command.CommandText = """
                INSERT INTO library_intake_target(source_root, target_root) VALUES ($id, $target)
                ON CONFLICT(source_root) DO UPDATE SET target_root = excluded.target_root;
                """;
        }
        else
        {
            command.CommandText = "DELETE FROM library_intake_target WHERE source_root = $id;";
        }
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public bool CanPreviewIntakeTransfer(Guid source, Guid target, string fileId, string contentId)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = IntakeTransferCandidates + """

            AND f.root_id = $source AND target.root_id = $target AND f.id = $file AND f.content_id = $content;
            """;
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$target", target);
        command.Parameters.AddWithValue("$file", fileId);
        command.Parameters.AddWithValue("$content", contentId);
        return command.ExecuteScalar() is not null;
    }

    public bool RequiresIntakeTransfer(Guid source)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT 1 FROM library_folder WHERE root_id = $source AND kind = 'import';";
        command.Parameters.AddWithValue("$source", source);
        return command.ExecuteScalar() is not null;
    }

    public IReadOnlyList<string> ReadIndexedCopies(Guid root, string content)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT relative_path FROM library_file WHERE root_id = $root AND content_id = $content
            ORDER BY relative_path LIMIT 5;
            """;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$content", content);
        using var rows = command.ExecuteReader();
        var paths = new List<string>();
        while (rows.Read()) paths.Add(rows.GetString(0));
        return paths;
    }

    private static bool GroupHasActiveIntakeTransfer(SqliteCommand command)
    {
        command.CommandText = """
            SELECT 1 FROM library_file f JOIN file_operation op ON op.content_id = f.content_id
            WHERE f.root_id = $root AND f.series_key = $series AND op.intake_transfer = 1 AND op.state = 'applying' LIMIT 1;
            """;
        return command.ExecuteScalar() is not null;
    }
}
