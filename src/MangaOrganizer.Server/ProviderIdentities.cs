using System.Globalization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ProviderIdentity(string Provider, string Id);
internal sealed record ProviderLinkEdit(string Provider, string? Expected, string? Id, string? Review = null);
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
    internal (string SeriesId, ProviderIdentity[] Links)? ReadSeriesProviderLinks(Guid root, string key, bool published = true, bool allowEmpty = false)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, key, published);
        if (!GroupExists(command, published) && (!allowEmpty || GroupExists(command))) return null;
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

    internal ProviderIdentity[]? SaveEditedProviderLinks(Guid root, string key, ProviderLinkEdit[] edits)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, key, published: true);
        if (!GroupExists(command, published: true) || GroupHasActiveIntakeTransfer(command) ||
            GroupHasActiveDeletion(command) || !CanEditProviderLinks(command, edits)) return null;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (command.ExecuteScalar() is not string work) return null;
        ApplyProviderLinkEdits(command, work, edits);
        var links = ReadProviderLinks(database, transaction, work);
        transaction.Commit();
        return links;
    }

    internal bool IsProviderLinkOwnedByAnotherWork(string work, ProviderIdentity identity)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT series_id FROM series_metadata_provider WHERE provider = $provider AND external_id = $id;";
        command.Parameters.AddWithValue("$provider", identity.Provider);
        command.Parameters.AddWithValue("$id", identity.Id);
        return command.ExecuteScalar() is string owner && owner != work;
    }

    private static bool CanEditProviderLinks(SqliteCommand command, ProviderLinkEdit[] edits, Action<string>? reportFailure = null)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var work = command.ExecuteScalar() as string;
        var existing = work is null ? [] : ReadProviderLinks(command.Connection!, command.Transaction!, work);
        using var lookup = command.Connection!.CreateCommand();
        lookup.Transaction = command.Transaction;
        lookup.CommandText = "SELECT series_id FROM series_metadata_provider WHERE provider = $provider AND external_id = $id;";
        var provider = lookup.Parameters.Add("$provider", SqliteType.Text);
        var external = lookup.Parameters.Add("$id", SqliteType.Text);
        foreach (var edit in edits)
        {
            var current = existing.FirstOrDefault(link => link.Provider == edit.Provider)?.Id;
            if (current != edit.Expected)
            {
                reportFailure?.Invoke($"PROVIDER_LINK_CHANGED: {edit.Provider} currently has ID {current ?? "(none)"}, but the review expected {edit.Expected ?? "(none)"}. Reload the metadata editor and review the link again.");
                return false;
            }
            if (edit.Id is null) continue;
            provider.Value = edit.Provider;
            external.Value = edit.Id;
            if (lookup.ExecuteScalar() is string owner && owner != work)
            {
                reportFailure?.Invoke(ProviderOwnerConflict(command, edit.Provider, edit.Id, owner));
                return false;
            }
        }
        return true;
    }

    private static void ApplyProviderLinkEdits(SqliteCommand command, string work, ProviderLinkEdit[] edits)
    {
        using var change = command.Connection!.CreateCommand();
        change.Transaction = command.Transaction;
        change.Parameters.AddWithValue("$work", work);
        change.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
        var provider = change.Parameters.Add("$provider", SqliteType.Text);
        var id = change.Parameters.Add("$id", SqliteType.Text);
        foreach (var edit in edits)
        {
            provider.Value = edit.Provider;
            id.Value = (object?)edit.Id ?? DBNull.Value;
            change.CommandText = edit.Id is null
                ? "DELETE FROM series_metadata_provider WHERE series_id = $work AND provider = $provider;"
                : """
                  INSERT INTO series_metadata_provider(series_id, provider, external_id, linked_at)
                  VALUES ($work, $provider, $id, $now) ON CONFLICT(series_id, provider)
                  DO UPDATE SET external_id = excluded.external_id, linked_at = excluded.linked_at;
                  """;
            change.ExecuteNonQuery();
        }
    }

    private static string? FindCompatibleSuggestionWork(SqliteConnection database, SqliteTransaction transaction,
        IReadOnlyDictionary<string, MetadataSourceIdentity>? sources)
    {
        var links = ProviderIdentities.From(sources).ToArray();
        using var lookup = database.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = "SELECT series_id FROM series_metadata_provider WHERE provider = $provider AND external_id = $external;";
        var provider = lookup.Parameters.Add("$provider", SqliteType.Text);
        var external = lookup.Parameters.Add("$external", SqliteType.Text);
        string? work = null;
        foreach (var link in links)
        {
            provider.Value = link.Provider;
            external.Value = link.Id;
            if (lookup.ExecuteScalar() is not string linked) continue;
            if (work is not null && work != linked) return null;
            work = linked;
        }
        if (work is null || !MetadataCandidateGroups.Compatible(ReadProviderLinks(database, transaction, work).Concat(links))) return null;
        return work;
    }

    private static bool CanWriteReviewedProviderLinks(SqliteCommand command, IReadOnlyDictionary<string, MetadataSourceIdentity>? sources, Action<string>? reportFailure = null)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var work = command.ExecuteScalar() as string;
        using var lookup = command.Connection!.CreateCommand();
        lookup.Transaction = command.Transaction;
        lookup.CommandText = """
            SELECT series_id, external_id FROM series_metadata_provider WHERE provider = $provider AND
                ((external_id = $external AND series_id IS NOT $work) OR (series_id = $work AND external_id <> $external));
            """;
        lookup.Parameters.AddWithValue("$work", (object?)work ?? DBNull.Value);
        var provider = lookup.Parameters.Add("$provider", SqliteType.Text);
        var external = lookup.Parameters.Add("$external", SqliteType.Text);
        foreach (var link in ProviderIdentities.From(sources))
        {
            provider.Value = link.Provider;
            external.Value = link.Id;
            string? owner;
            string? currentId;
            using (var rows = lookup.ExecuteReader())
            {
                if (!rows.Read()) continue;
                owner = rows.GetString(0);
                currentId = rows.GetString(1);
            }
            if (reportFailure is not null)
                reportFailure(owner != work
                    ? ProviderOwnerConflict(command, link.Provider, link.Id, owner)
                    : $"PROVIDER_LINK_MISMATCH: This series already has {link.Provider} ID {currentId}; the review requests {link.Id}. Review and explicitly replace the existing link if it is incorrect.");
            return false;
        }
        return true;
    }

    private static string ProviderOwnerConflict(SqliteCommand command, string provider, string id, string owner)
    {
        using var lookup = command.Connection!.CreateCommand();
        lookup.Transaction = command.Transaction;
        lookup.Parameters.AddWithValue("$owner", owner);
        lookup.CommandText = "SELECT title FROM series_metadata WHERE id = $owner;";
        var title = lookup.ExecuteScalar() as string ?? "(unknown title)";
        lookup.CommandText = "SELECT EXISTS(SELECT 1 FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id WHERE cm.metadata_id = $owner" + LibraryVisibility + ");";
        var published = (long)lookup.ExecuteScalar()! != 0;
        var location = published ? "Library" : "not currently published in Library (Import or retained metadata)";
        return $"PROVIDER_ID_CONFLICT: {provider} ID {id} is already linked to '{title}' (work {owner}, {location}). If this is the same series, attach the reviewed files to the existing work; otherwise remove or correct the conflicting provider link.";
    }

    private static void SaveDiscoveredProviderLinks(SqliteCommand command, string id,
        IReadOnlyDictionary<string, MetadataSourceIdentity>? sources)
    {
        if (sources is null) return;
        using var insert = command.Connection!.CreateCommand();
        insert.Transaction = command.Transaction;
        WriteProviderLinks(insert, id, ProviderIdentities.From(sources));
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
