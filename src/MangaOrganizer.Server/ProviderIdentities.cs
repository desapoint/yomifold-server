using System.Globalization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ProviderIdentity(string Provider, string Id);
internal sealed record ProviderLinkEdit(string Provider, string? Expected, string? Id, string? Review = null);
internal sealed record ProviderLinkConflict(string Provider, string Id);
internal sealed record ProviderLinkStatus(string Provider, string Id, string Status, string Message,
    string? CurrentId = null, string? OwnerId = null, string? OwnerTitle = null, string? OwnerLocation = null);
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
        ProviderIdentity primary, IReadOnlyDictionary<string, MetadataSourceIdentity>? upstream, Action<string>? reportFailure = null)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, key, published: true);
        if (!GroupExists(command, published: true) || GroupHasActiveIntakeTransfer(command))
        {
            reportFailure?.Invoke("SERIES_UNAVAILABLE: The series is missing or has an active transfer. Refresh the Library after the transfer finishes.");
            return null;
        }
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (command.ExecuteScalar() as string != expected)
        {
            reportFailure?.Invoke("SERIES_ASSOCIATION_CHANGED: The series association changed. Reopen the editor and review the link again.");
            return null;
        }
        var status = InspectProviderLink(command, expected, primary);
        if (status.Status is "ownedElsewhere" or "replacement")
        {
            reportFailure?.Invoke(status.Message);
            return null;
        }
        using var insert = database.CreateCommand();
        insert.Transaction = transaction;
        if (!EnsureProviderLink(insert, expected, primary)) return null;
        var conflicts = WriteProviderLinks(insert, expected, ProviderIdentities.From(upstream));
        var result = new ProviderLinkResult(ReadProviderLinks(database, transaction, expected), conflicts);
        transaction.Commit();
        return result;
    }

    internal ProviderIdentity[]? SaveEditedProviderLinks(Guid root, string key, ProviderLinkEdit[] edits, Action<string>? reportFailure = null)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, key, published: true);
        if (!GroupExists(command, published: true) || GroupHasActiveIntakeTransfer(command) || GroupHasActiveDeletion(command))
        {
            reportFailure?.Invoke("SERIES_UNAVAILABLE: The series is missing or has an active file operation. Refresh the Library and try again.");
            return null;
        }
        if (!CanEditProviderLinks(command, edits, reportFailure)) return null;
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

    // The advisory preview and the transactional write use exactly the same ownership check.
    private static ProviderLinkStatus InspectProviderLink(SqliteCommand command, string? work, ProviderIdentity identity)
    {
        using var lookup = command.Connection!.CreateCommand();
        lookup.Transaction = command.Transaction;
        lookup.Parameters.AddWithValue("$work", (object?)work ?? DBNull.Value);
        lookup.Parameters.AddWithValue("$provider", identity.Provider);
        lookup.Parameters.AddWithValue("$external", identity.Id);
        lookup.CommandText = "SELECT external_id FROM series_metadata_provider WHERE series_id = $work AND provider = $provider;";
        var current = lookup.ExecuteScalar() as string;
        lookup.CommandText = """
            SELECT m.id, m.title FROM series_metadata_provider link JOIN series_metadata m ON m.id = link.series_id
            WHERE link.provider = $provider AND link.external_id = $external;
            """;
        string? owner = null, title = null;
        using (var rows = lookup.ExecuteReader())
            if (rows.Read()) { owner = rows.GetString(0); title = rows.GetString(1); }
        if (owner is not null && owner != work)
        {
            lookup.Parameters.AddWithValue("$owner", owner);
            lookup.CommandText = "SELECT EXISTS(SELECT 1 FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id WHERE cm.metadata_id = $owner" + LibraryVisibility + ");";
            var published = (long)lookup.ExecuteScalar()! != 0;
            lookup.CommandText = """
                SELECT DISTINCT COALESCE(NULLIF(folder.name, ''), folder.path)
                FROM library_folder folder WHERE EXISTS (
                    SELECT 1 FROM series_metadata_binding b WHERE b.root_id = folder.root_id AND b.metadata_id = $owner
                ) OR EXISTS (
                    SELECT 1 FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id
                    WHERE f.root_id = folder.root_id AND cm.metadata_id = $owner
                ) ORDER BY 1 LIMIT 5;
                """;
            var folders = new List<string>();
            using (var rows = lookup.ExecuteReader())
                while (rows.Read()) folders.Add(rows.GetString(0));
            var location = published ? "Library" : "Import or retained metadata (not published)";
            if (folders.Count > 0) location += " · " + string.Join(", ", folders);
            return new(identity.Provider, identity.Id, "ownedElsewhere",
                $"PROVIDER_ID_CONFLICT: {identity.Provider} ID {identity.Id} is already linked to '{title}' (work {owner}, {location}). If this is the same series, attach the reviewed files to the existing work; otherwise correct the provider link.",
                current, owner, title, location);
        }
        if (current == identity.Id)
            return new(identity.Provider, identity.Id, "linked", "Already linked to this series — safe to reuse.", current);
        if (current is not null)
            return new(identity.Provider, identity.Id, "replacement",
                $"PROVIDER_LINK_MISMATCH: This series currently has {identity.Provider} ID {current}; requested ID {identity.Id}. Review and explicitly replace the existing link if it is incorrect.", current);
        return new(identity.Provider, identity.Id, "available", "Available — not assigned elsewhere.");
    }

    internal ProviderLinkStatus[]? ReadProviderLinkStatuses(Guid root, string key, bool published, ProviderIdentity[] identities)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, key, published);
        if (!GroupExists(command, published)) return null;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var work = command.ExecuteScalar() as string;
        return identities.Select(identity => InspectProviderLink(command, work, identity)).ToArray();
    }

    private static bool CanEditProviderLinks(SqliteCommand command, ProviderLinkEdit[] edits, Action<string>? reportFailure = null)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var work = command.ExecuteScalar() as string;
        var existing = work is null ? [] : ReadProviderLinks(command.Connection!, command.Transaction!, work);
        var failures = new List<string>();
        foreach (var edit in edits)
        {
            var current = existing.FirstOrDefault(link => link.Provider == edit.Provider)?.Id;
            if (current != edit.Expected)
            {
                failures.Add($"PROVIDER_LINK_CHANGED: {edit.Provider} currently has ID {current ?? "(none)"}, but the review expected {edit.Expected ?? "(none)"}. Reload the metadata editor and review the link again.");
                continue;
            }
            if (edit.Id is { } id && InspectProviderLink(command, work, new(edit.Provider, id)) is { Status: "ownedElsewhere" } conflict)
                failures.Add(conflict.Message);
        }
        if (failures.Count > 0) reportFailure?.Invoke(string.Join(" ", failures));
        return failures.Count == 0;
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
        if (work is null || !IsPublishedAssociationWork(database, transaction, work) ||
            !MetadataCandidateGroups.Compatible(ReadProviderLinks(database, transaction, work).Concat(links))) return null;
        return work;
    }

    private static bool CanWriteReviewedProviderLinks(SqliteCommand command, IReadOnlyDictionary<string, MetadataSourceIdentity>? sources, Action<string>? reportFailure = null)
    {
        command.CommandText = "SELECT " + MetadataIdForGroup;
        var work = command.ExecuteScalar() as string;
        var conflicts = ProviderIdentities.From(sources).Select(link => InspectProviderLink(command, work, link))
            .Where(status => status.Status is "ownedElsewhere" or "replacement").ToArray();
        if (conflicts.Length > 0)
        {
            var owners = conflicts.Where(item => item.OwnerId is not null).Select(item => item.OwnerId).Distinct().Count();
            reportFailure?.Invoke((owners > 1 ? "MULTIPLE_SERIES_MATCH: Provider identities belong to different works. " : "") +
                string.Join(" ", conflicts.Select(conflict => conflict.Message)));
        }
        return conflicts.Length == 0;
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
