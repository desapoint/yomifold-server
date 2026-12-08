using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    internal static void MigrateProviderSuggestions(SqliteCommand command)
    {
        command.CommandText = "SELECT series_key, candidates FROM metadata_suggestion WHERE candidates IS NOT NULL;";
        var updates = new List<(string Key, MetadataProposal[]? Candidates, bool Retry)>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                try
                {
                    using var document = JsonDocument.Parse(rows.GetString(1));
                    var ranked = new List<MetadataProposal>();
                    var retry = false;
                    foreach (var item in document.RootElement.EnumerateArray())
                    {
                        if (item.TryGetProperty("RankedMatch", out var value) && value.ValueKind == JsonValueKind.Object &&
                            item.Deserialize<MetadataProposal>() is { RankedMatch: not null } current)
                        {
                            ranked.Add(current);
                        }
                        else if (item.TryGetProperty("Match", out var old) && old.ValueKind == JsonValueKind.Object &&
                            old.TryGetProperty("ProviderDetails", out var details) && details.ValueKind == JsonValueKind.Object &&
                            (details.TryGetProperty("CoverIntermediateUrl", out _) || !details.TryGetProperty("CoverUrl", out var cover) ||
                                cover.ValueKind != JsonValueKind.String) && old.Deserialize<AniListMetadataMatch>() is { ProviderId: > 0 } match)
                        {
                            var candidate = AniListCatalogProvider.ToCandidate(match);
                            if (item.TryGetProperty("FetchedAt", out var fetched) && fetched.ValueKind == JsonValueKind.String &&
                                fetched.TryGetDateTimeOffset(out var observed))
                                candidate = candidate with { Origin = AniListCatalogProvider.Origin(match.ProviderId, observed) };
                            ranked.Add(MetadataProposal.FromCandidate(candidate, null));
                        }
                        else retry = true;
                    }
                    updates.Add((rows.GetString(0), ranked.ToArray(), retry));
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException)
                {
                    updates.Add((rows.GetString(0), null, true));
                }
            }
        }

        command.CommandText = """
            UPDATE metadata_suggestion SET candidates = $candidates,
                revision = CASE WHEN $retry THEN lower(hex(randomblob(16))) ELSE revision END,
                queued = CASE WHEN $retry THEN 1 ELSE queued END,
                lookup_state = CASE WHEN $retry THEN NULL ELSE lookup_state END,
                retry_at = CASE WHEN $retry THEN NULL ELSE retry_at END,
                message = CASE WHEN $retry THEN NULL ELSE message END,
                lookup_failed = CASE WHEN $retry THEN 0 ELSE lookup_failed END
            WHERE series_key = $key;
            """;
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var candidates = command.Parameters.Add("$candidates", SqliteType.Text);
        var needsRetry = command.Parameters.Add("$retry", SqliteType.Integer);
        foreach (var update in updates)
        {
            key.Value = update.Key;
            candidates.Value = update.Candidates is null ? DBNull.Value : JsonSerializer.Serialize(update.Candidates);
            needsRetry.Value = update.Retry;
            command.ExecuteNonQuery();
        }
    }
}
