using System.Security.Cryptography;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    public SeriesMetadata? ReadPublishedMetadata(Guid root, string seriesKey)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, seriesKey, published: true);
        return GroupExists(command, published: true) ? ReadMetadata(command) : null;
    }

    public bool HasYomiReaderToken() => ReadYomiReaderTokenDigest() is not null;

    public string? CreateYomiReaderToken()
    {
        var token = RandomNumberGenerator.GetBytes(32);
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO yomi_reader_token(singleton, digest) VALUES (1, $digest);";
        command.Parameters.AddWithValue("$digest", SHA256.HashData(token));
        return command.ExecuteNonQuery() == 1 ? Convert.ToHexStringLower(token) : null;
    }

    public void RevokeYomiReaderToken()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "DELETE FROM yomi_reader_token WHERE singleton = 1;";
        command.ExecuteNonQuery();
    }

    internal bool IsYomiReaderToken(string token) => token.Length == 64 && token.All(char.IsAsciiHexDigit) &&
        ReadYomiReaderTokenDigest() is { } digest &&
        CryptographicOperations.FixedTimeEquals(digest, SHA256.HashData(Convert.FromHexString(token)));

    private byte[]? ReadYomiReaderTokenDigest()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT digest FROM yomi_reader_token WHERE singleton = 1;";
        return command.ExecuteScalar() as byte[];
    }
}
