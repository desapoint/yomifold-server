using System.Globalization;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record CachedProviderArtwork(string SourceSha256, EncodedCoverFingerprint Fingerprint);

internal sealed partial class LibraryStore
{
    private static readonly TimeSpan ProviderMetadataFreshness = TimeSpan.FromHours(8);
    private const string ProviderDetailPrefix = "ProviderDetails.";
    private const string ArtworkFingerprintField = "ArtworkFingerprint";

    public (MetadataMatch Match, DateTimeOffset FetchedAt)? ReadRecentAniListMetadata(string seriesId, int id, DateTimeOffset now)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT field, value, fetched_at FROM provider_metadata_cache
                WHERE series_id = $series AND provider = 'anilist' AND external_id = $id AND fetched_at > $cutoff
                    AND fetched_at <= $now AND field <> $artwork;
            """;
        command.Parameters.AddWithValue("$series", seriesId);
        command.Parameters.AddWithValue("$id", id.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$cutoff", (now - ProviderMetadataFreshness).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$artwork", ArtworkFingerprintField);
        var metadata = new Dictionary<string, JsonElement>();
        var details = new Dictionary<string, JsonElement>();
        long? fetchedAt = null;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var time = rows.GetInt64(2);
            if (fetchedAt.HasValue && fetchedAt != time) return null;
            fetchedAt = time;
            var field = rows.GetString(0);
            var value = JsonSerializer.Deserialize<JsonElement>(rows.GetString(1));
            if (field.StartsWith(ProviderDetailPrefix, StringComparison.Ordinal)) details[field[ProviderDetailPrefix.Length..]] = value;
            else metadata[field] = value;
        }
        if (fetchedAt is not { } observed || !metadata.ContainsKey(nameof(MetadataMatch.Title))) return null;
        metadata[nameof(MetadataMatch.ProviderId)] = JsonSerializer.SerializeToElement(id);
        metadata[nameof(MetadataMatch.ProviderDetails)] = JsonSerializer.SerializeToElement(details);
        return JsonSerializer.SerializeToElement(metadata).Deserialize<MetadataMatch>() is { } match
            ? (match, DateTimeOffset.FromUnixTimeMilliseconds(observed)) : null;
    }

    public CachedProviderArtwork? ReadCachedProviderArtwork(string seriesId, ProviderIdentity identity, DateTimeOffset fetchedAt)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT value FROM provider_metadata_cache WHERE series_id = $series AND provider = $provider AND field = $field
                AND external_id = $external AND fetched_at = $at;
            """;
        BindArtworkCache(command, seriesId, identity, fetchedAt);
        return command.ExecuteScalar() is string value ? JsonSerializer.Deserialize<CachedProviderArtwork>(value) : null;
    }

    public void CacheProviderArtwork(string seriesId, ProviderIdentity identity, DateTimeOffset fetchedAt, CachedProviderArtwork artwork)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            INSERT INTO provider_metadata_cache (series_id, provider, field, external_id, fetched_at, value)
                SELECT $series, $provider, $field, $external, $at, $value FROM provider_metadata_cache
                WHERE series_id = $series AND provider = $provider AND field = 'Title' AND external_id = $external AND fetched_at = $at
            ON CONFLICT(series_id, provider, field) DO UPDATE SET value = excluded.value;
            """;
        BindArtworkCache(command, seriesId, identity, fetchedAt);
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(artwork));
        command.ExecuteNonQuery();
    }

    private static void BindArtworkCache(Microsoft.Data.Sqlite.SqliteCommand command, string seriesId, ProviderIdentity identity, DateTimeOffset fetchedAt)
    {
        command.Parameters.AddWithValue("$series", seriesId);
        command.Parameters.AddWithValue("$provider", identity.Provider);
        command.Parameters.AddWithValue("$external", identity.Id);
        command.Parameters.AddWithValue("$field", ArtworkFingerprintField);
        command.Parameters.AddWithValue("$at", fetchedAt.ToUnixTimeMilliseconds());
    }

    public DateTimeOffset CacheAniListMetadata(string seriesId, MetadataMatch match, DateTimeOffset now)
    {
        var timestamp = now.ToUnixTimeMilliseconds();
        var fields = new Dictionary<string, JsonElement>();
        foreach (var property in JsonSerializer.SerializeToElement(match).EnumerateObject())
        {
            if (property.Name == nameof(MetadataMatch.ProviderDetails))
            {
                foreach (var detail in property.Value.EnumerateObject()) fields[ProviderDetailPrefix + detail.Name] = detail.Value;
            }
            else if (property.Name is not (nameof(MetadataMatch.ProviderId) or nameof(MetadataMatch.ProviderUrl)))
                fields[property.Name] = property.Value;
        }

        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$series", seriesId);
        command.Parameters.AddWithValue("$id", match.ProviderId.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$at", timestamp);
        command.Parameters.AddWithValue("$fields", JsonSerializer.Serialize(fields));
        command.CommandText = """
            DELETE FROM provider_metadata_cache WHERE series_id = $series AND provider = 'anilist' AND fetched_at <= $at;
            INSERT INTO provider_metadata_cache (series_id, provider, field, external_id, fetched_at, value)
                SELECT $series, 'anilist', field.key, $id, $at, $fields -> field.fullkey FROM json_each($fields) field
                WHERE EXISTS(SELECT 1 FROM series_metadata WHERE id = $series)
                AND NOT EXISTS(SELECT 1 FROM provider_metadata_cache WHERE series_id = $series AND provider = 'anilist' AND fetched_at > $at);
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return DateTimeOffset.FromUnixTimeMilliseconds(timestamp);
    }

    public void RemoveExpiredProviderMetadata(DateTimeOffset now)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$cutoff", (now - ProviderMetadataFreshness).ToUnixTimeMilliseconds());
        command.CommandText = "DELETE FROM provider_metadata_cache WHERE fetched_at <= $cutoff;";
        command.ExecuteNonQuery();
    }
}
