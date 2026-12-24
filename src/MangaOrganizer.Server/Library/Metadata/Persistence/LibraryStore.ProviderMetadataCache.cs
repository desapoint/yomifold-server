using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record CachedProviderArtwork(string SourceSha256, EncodedCoverFingerprint Fingerprint);

internal sealed partial class LibraryStore
{
    private sealed record CachedReading(SeriesMetadata Metadata, MetadataFieldOrigin Origin, ReviewedProviderCover? Cover,
        SeriesStaffCredit[] Staff, SeriesTag[]? ManualTags, IReadOnlyDictionary<string, MetadataSourceIdentity>? Upstream = null);
    private const string ArtworkFingerprintField = "ArtworkFingerprint";

    internal MetadataSourceReading? ReadCachedProviderMetadata(ProviderIdentity identity)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT value FROM provider_listing_cache WHERE provider = $provider AND external_id = $external;
            """;
        command.Parameters.AddWithValue("$provider", identity.Provider);
        command.Parameters.AddWithValue("$external", identity.Id);
        return command.ExecuteScalar() is string value ? DecodeCachedReading(value) : null;
    }

    internal Dictionary<ProviderIdentity, MetadataSourceReading> ReadCachedProviderMetadata(ProviderIdentity[] identities)
    {
        var result = new Dictionary<ProviderIdentity, MetadataSourceReading>();
        if (identities.Length == 0) return result;
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT cached.provider, cached.external_id, cached.value
            FROM json_each($identities) requested
            JOIN provider_listing_cache cached ON cached.provider = json_extract(requested.value, '$.Provider')
                AND cached.external_id = json_extract(requested.value, '$.Id');
            """;
        command.Parameters.AddWithValue("$identities", JsonSerializer.Serialize(identities));
        using var rows = command.ExecuteReader();
        while (rows.Read())
            if (DecodeCachedReading(rows.GetString(2)) is { } reading)
                result.Add(new(rows.GetString(0), rows.GetString(1)), reading);
        return result;
    }

    private static MetadataSourceReading? DecodeCachedReading(string value)
    {
        if (JsonSerializer.Deserialize<CachedReading>(value) is not { Metadata: not null, Origin: not null } cached) return null;
        return new(cached.Metadata with { SavedStaff = cached.Staff, ManualTags = cached.ManualTags, ProviderIdentities = cached.Upstream }, cached.Origin, cached.Cover);
    }

    public CachedProviderArtwork? ReadCachedProviderArtwork(string seriesId, ProviderIdentity identity, DateTimeOffset fetchedAt)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT value FROM provider_metadata_cache WHERE series_id = $series AND provider = $provider AND field = $field
                AND external_id = $external AND fetched_at = $at;
            """;
        BindProviderCache(command, seriesId, identity, fetchedAt, ArtworkFingerprintField);
        return command.ExecuteScalar() is string value ? JsonSerializer.Deserialize<CachedProviderArtwork>(value) : null;
    }

    public void CacheProviderArtwork(string seriesId, ProviderIdentity identity, DateTimeOffset fetchedAt, CachedProviderArtwork artwork)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            INSERT INTO provider_metadata_cache (series_id, provider, field, external_id, fetched_at, value)
                SELECT $series, $provider, $field, $external, $at, $value FROM provider_listing_cache
                WHERE provider = $provider AND external_id = $external AND fetched_at = $at
                    AND EXISTS(SELECT 1 FROM series_metadata WHERE id = $series)
            ON CONFLICT(series_id, provider, field) DO UPDATE SET external_id = excluded.external_id,
                fetched_at = excluded.fetched_at, value = excluded.value;
            """;
        BindProviderCache(command, seriesId, identity, fetchedAt, ArtworkFingerprintField);
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(artwork));
        command.ExecuteNonQuery();
    }

    private static void BindProviderCache(Microsoft.Data.Sqlite.SqliteCommand command, string seriesId, ProviderIdentity identity, DateTimeOffset fetchedAt, string field)
    {
        command.Parameters.AddWithValue("$series", seriesId);
        command.Parameters.AddWithValue("$provider", identity.Provider);
        command.Parameters.AddWithValue("$external", identity.Id);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$at", fetchedAt.ToUnixTimeMilliseconds());
    }

    internal void CacheProviderMetadata(ProviderIdentity identity, MetadataSourceReading reading, DateTimeOffset fetchedAt)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$provider", identity.Provider);
        command.Parameters.AddWithValue("$external", identity.Id);
        command.Parameters.AddWithValue("$at", fetchedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(new CachedReading(reading.Metadata, reading.Origin,
            reading.Cover, reading.Metadata.Staff, reading.Metadata.ManualTags, reading.Metadata.ProviderIdentities)));
        command.CommandText = """
            INSERT INTO provider_listing_cache (provider, external_id, fetched_at, value)
                VALUES ($provider, $external, $at, $value)
            ON CONFLICT(provider, external_id) DO UPDATE SET fetched_at = excluded.fetched_at, value = excluded.value
                WHERE provider_listing_cache.fetched_at <= excluded.fetched_at;
            """;
        command.ExecuteNonQuery();
    }
}
