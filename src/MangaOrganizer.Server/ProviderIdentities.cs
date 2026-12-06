using System.Globalization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ProviderIdentity(string Provider, string Id);
internal sealed record ProviderLinkConflict(string Provider, string Id);
internal sealed record ProviderLinkResult(ProviderIdentity[] Links, ProviderLinkConflict[] Conflicts);

internal static class ProviderIdentities
{
    internal static IEnumerable<ProviderIdentity> From(IReadOnlyDictionary<string, MetadataSourceIdentity>? sources) =>
        (sources ?? new Dictionary<string, MetadataSourceIdentity>())
        .Select(entry => Normalize(entry.Key, entry.Value.Id)).OfType<ProviderIdentity>().Distinct();

    internal static ProviderIdentity? Normalize(string provider, string id)
    {
        provider = provider.ToLowerInvariant().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
        if (provider is not { Length: > 0 and <= 64 } || !provider.All(char.IsAsciiLetterOrDigit) ||
            id is not { Length: > 0 and <= 2048 } || id.Any(char.IsControl)) return null;

        if (provider == "mangaupdates" && !id.All(char.IsAsciiDigit))
        {
            if (id.Length > 13 || !id.All(char.IsAsciiLetterOrDigit)) return null;
            long numeric = 0;
            foreach (var value in id.ToLowerInvariant())
            {
                var digit = value is >= '0' and <= '9' ? value - '0' : value - 'a' + 10;
                if (numeric > (long.MaxValue - digit) / 36) return null;
                numeric = numeric * 36 + digit;
            }
            id = numeric.ToString(CultureInfo.InvariantCulture);
        }
        if (provider is "anilist" or "mangaupdates" or "mangabaka" or "myanimelist")
        {
            if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) || numeric <= 0 ||
                provider == "anilist" && numeric > int.MaxValue) return null;
            id = numeric.ToString(CultureInfo.InvariantCulture);
        }
        if (provider == "mangadex")
        {
            if (!Guid.TryParseExact(id, "D", out var uuid) || uuid == Guid.Empty) return null;
            id = uuid.ToString("D");
        }
        return new(provider, id);
    }
}

internal sealed partial class LibraryStore
{
    internal (string SeriesId, ProviderIdentity[] Links)? ReadSeriesProviderLinks(Guid root, string key)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, key, published: true);
        if (!GroupExists(command, published: true)) return null;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        return command.ExecuteScalar() is string id ? (id, ReadProviderLinks(database, transaction, id)) : null;
    }

    private static ProviderIdentity[] ReadProviderLinks(SqliteConnection database,
        SqliteTransaction transaction, string seriesId)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT provider, external_id FROM series_metadata_provider WHERE series_id = $work ORDER BY provider;";
        command.Parameters.AddWithValue("$work", seriesId);
        using var rows = command.ExecuteReader();
        var result = new List<ProviderIdentity>();
        while (rows.Read()) result.Add(new(rows.GetString(0), rows.GetString(1)));
        return result.ToArray();
    }

    internal ProviderLinkResult? SaveSeriesProviderLinks(Guid root, string key, string expected,
        ProviderIdentity primary, IReadOnlyDictionary<string, MetadataSourceIdentity>? upstream)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, key, published: true);
        if (!GroupExists(command, published: true) || GroupHasActiveIntakeTransfer(command)) return null;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (command.ExecuteScalar() as string != expected) return null;
        using var insert = database.CreateCommand();
        insert.Transaction = transaction;
        if (!EnsureProviderLink(insert, expected, primary)) return null;
        var conflicts = WriteProviderLinks(insert, expected, ProviderIdentities.From(upstream));
        var result = new ProviderLinkResult(ReadProviderLinks(database, transaction, expected), conflicts);
        transaction.Commit();
        return result;
    }

    private static bool CanWriteReviewedProviderLinks(SqliteCommand command, IReadOnlyDictionary<string, MetadataSourceIdentity>? sources)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var work = command.ExecuteScalar() as string;
        using var lookup = command.Connection!.CreateCommand();
        lookup.Transaction = command.Transaction;
        lookup.CommandText = """
            SELECT 1 FROM series_metadata_provider WHERE provider = $provider AND
                ((external_id = $external AND series_id IS NOT $work) OR (series_id = $work AND external_id <> $external));
            """;
        lookup.Parameters.AddWithValue("$work", (object?)work ?? DBNull.Value);
        var provider = lookup.Parameters.Add("$provider", SqliteType.Text);
        var external = lookup.Parameters.Add("$external", SqliteType.Text);
        foreach (var link in ProviderIdentities.From(sources))
        {
            provider.Value = link.Provider;
            external.Value = link.Id;
            if (lookup.ExecuteScalar() is not null) return false;
        }
        return true;
    }

    private static void SaveDiscoveredProviderLinks(SqliteCommand command, string id,
        IReadOnlyDictionary<string, MetadataSourceIdentity>? sources)
    {
        if (sources is null) return;
        using var insert = command.Connection!.CreateCommand();
        insert.Transaction = command.Transaction;
        WriteProviderLinks(insert, id, ProviderIdentities.From(sources).Where(link => link.Provider != "anilist"));
    }

    private static ProviderLinkConflict[] WriteProviderLinks(SqliteCommand command, string id,
        IEnumerable<ProviderIdentity> links) => links.Where(link => !EnsureProviderLink(command, id, link))
        .Select(link => new ProviderLinkConflict(link.Provider, link.Id)).ToArray();

    private static bool EnsureProviderLink(SqliteCommand command, string id, ProviderIdentity link)
    {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$work", id);
        command.Parameters.AddWithValue("$service", link.Provider);
        command.Parameters.AddWithValue("$external", link.Id);
        command.Parameters.AddWithValue("$observed", DateTimeOffset.UtcNow);
        command.CommandText = """
            INSERT INTO series_metadata_provider(series_id, provider, external_id, linked_at)
            VALUES ($work, $service, $external, $observed) ON CONFLICT DO NOTHING;
            """;
        if (command.ExecuteNonQuery() == 1) return true;
        command.CommandText = """
            SELECT 1 FROM series_metadata_provider WHERE series_id = $work AND provider = $service AND external_id = $external;
            """;
        return command.ExecuteScalar() is not null;
    }
}
