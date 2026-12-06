using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record CachedProviderArtwork(string SourceSha256, EncodedCoverFingerprint Fingerprint);

internal sealed partial class LibraryStore
{
    private static readonly TimeSpan ProviderMetadataFreshness = TimeSpan.FromHours(8);
    private sealed record CachedReading(SeriesMetadata Metadata, MetadataFieldOrigin Origin, ReviewedProviderCover? Cover,
        SeriesStaffCredit[] Staff, SeriesTag[]? ManualTags);
    private const string ListingField = "Listing";
    private const string ArtworkFingerprintField = "ArtworkFingerprint";

    internal MetadataSourceReading? ReadRecentProviderMetadata(string seriesId, ProviderIdentity identity, DateTimeOffset now)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT value FROM provider_metadata_cache
            WHERE series_id = $series AND provider = $provider AND external_id = $external AND field = $field
                AND fetched_at > $cutoff AND fetched_at <= $now;
            """;
        BindProviderCache(command, seriesId, identity, now, ListingField);
        command.Parameters.AddWithValue("$cutoff", (now - ProviderMetadataFreshness).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        if (command.ExecuteScalar() is not string value || JsonSerializer.Deserialize<CachedReading>(value) is not { } cached) return null;
        return new(cached.Metadata with { SavedStaff = cached.Staff, ManualTags = cached.ManualTags }, cached.Origin, cached.Cover);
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
                SELECT $series, $provider, $field, $external, $at, $value FROM provider_metadata_cache
                WHERE series_id = $series AND provider = $provider AND field = $listing AND external_id = $external AND fetched_at = $at
            ON CONFLICT(series_id, provider, field) DO UPDATE SET value = excluded.value;
            """;
        BindProviderCache(command, seriesId, identity, fetchedAt, ArtworkFingerprintField);
        command.Parameters.AddWithValue("$listing", ListingField);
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

    internal void CacheProviderMetadata(string seriesId, ProviderIdentity identity, MetadataSourceReading reading, DateTimeOffset fetchedAt)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        BindProviderCache(command, seriesId, identity, fetchedAt, ListingField);
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(new CachedReading(reading.Metadata, reading.Origin,
            reading.Cover, reading.Metadata.Staff, reading.Metadata.ManualTags)));
        command.CommandText = """
            INSERT INTO provider_metadata_cache (series_id, provider, field, external_id, fetched_at, value)
                SELECT $series, $provider, $field, $external, $at, $value
                WHERE EXISTS(SELECT 1 FROM series_metadata WHERE id = $series)
            ON CONFLICT(series_id, provider, field) DO UPDATE SET external_id = excluded.external_id,
                fetched_at = excluded.fetched_at, value = excluded.value
                WHERE provider_metadata_cache.fetched_at <= excluded.fetched_at;
            """;
        command.ExecuteNonQuery();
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
