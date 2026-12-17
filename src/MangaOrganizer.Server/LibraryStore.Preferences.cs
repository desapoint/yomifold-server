namespace MangaOrganizer.Server;

internal sealed record LibraryPreferences(int CoverColumns, int PageSize);
internal sealed record LibraryPreferenceChange(int? CoverColumns, int? PageSize);
internal sealed record ServerAppearance(string Theme, string Accent)
{
    public static ServerAppearance Default { get; } = new("yomi", "default");
}
internal sealed record AppearanceChange(string? Theme, string? Accent);

internal sealed partial class LibraryStore
{
    private string appearanceRevision = Guid.NewGuid().ToString("N");

    public string AppearanceRevision => Volatile.Read(ref appearanceRevision);

    public ServerAppearance ReadAppearance()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT theme, accent FROM library_settings WHERE singleton = 1;";
        using var row = command.ExecuteReader();
        row.Read();
        return new(row.GetString(0), row.GetString(1));
    }

    public ServerAppearance SaveAppearance(AppearanceChange change)
    {
        using var database = OpenDatabase();
        // Acquire the writer lock before the update. In an implicit
        // UPDATE ... RETURNING transaction, a reader being disposed can
        // also have to commit the write while another reader holds a lock.
        // Use the normal command/transaction busy handling at explicit
        // commit, not an implicit commit during reader disposal.
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE library_settings SET theme = COALESCE($theme, theme), accent = COALESCE($accent, accent)
            WHERE singleton = 1;
            """;
        command.Parameters.AddWithValue("$theme", (object?)change.Theme ?? DBNull.Value);
        command.Parameters.AddWithValue("$accent", (object?)change.Accent ?? DBNull.Value);
        command.ExecuteNonQuery();

        command.Parameters.Clear();
        command.CommandText = "SELECT theme, accent FROM library_settings WHERE singleton = 1;";
        ServerAppearance saved;
        using (var row = command.ExecuteReader())
        {
            row.Read();
            saved = new(row.GetString(0), row.GetString(1));
        }
        transaction.Commit();
        Volatile.Write(ref appearanceRevision, Guid.NewGuid().ToString("N"));
        return saved;
    }

    internal string ReadUpdateChannel()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT update_channel FROM library_settings WHERE singleton = 1;";
        return (string)command.ExecuteScalar()!;
    }

    internal void SaveUpdateChannel(string channel)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "UPDATE library_settings SET update_channel = $channel WHERE singleton = 1;";
        command.Parameters.AddWithValue("$channel", channel);
        command.ExecuteNonQuery();
    }

    public LibraryPreferences ReadLibraryPreferences()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT cover_columns, page_size FROM library_settings WHERE singleton = 1;";
        using var row = command.ExecuteReader();
        row.Read();
        return new(row.GetInt32(0), row.GetInt32(1));
    }

    public void SaveLibraryPreferences(LibraryPreferenceChange preferences)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            UPDATE library_settings SET cover_columns = COALESCE($columns, cover_columns),
                page_size = COALESCE($pageSize, page_size) WHERE singleton = 1;
            """;
        command.Parameters.AddWithValue("$columns", (object?)preferences.CoverColumns ?? DBNull.Value);
        command.Parameters.AddWithValue("$pageSize", (object?)preferences.PageSize ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}
