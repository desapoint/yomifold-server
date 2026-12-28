using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed partial class NativeExtensionStore
{
    // Only server-retained metadata is eligible. Never accept an artwork URL from a form.
    internal static async Task<ProviderCoverDownload?> DownloadSourceCover(ProviderArtworkService? artwork,
        ExtensionSelection selected, string? url, CancellationToken token)
    {
        if (artwork == null || selected.Source.Package != MangaDexDiscovery.Package ||
            selected.Source.Signer != MangaDexDiscovery.Signer ||
            MangaDexPolicies.ValidateCover(url) is not { } address ||
            !address.StartsWith($"https://uploads.mangadex.org/covers/{selected.RemoteId}/", StringComparison.Ordinal))
            return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try { return await artwork.DownloadCover(null, address, budget.Token, null, "mangadex"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (MetadataLookupException) { return null; }
    }

    internal static void SaveSourceCover(SqliteTransaction tx, string metadata, ProviderCoverDownload picture)
    {
        var thumbnail = picture.Thumbnail();
        Execute(tx.Connection!, tx, """
            INSERT INTO series_cover_preference(series_id, label, data, revision, source_sha256, etag, thumbnail_data, thumbnail_etag)
            VALUES ($id, 'Source cover', $image, lower(hex(randomblob(16))), $hash, $etag, $thumb, $tag)
            ON CONFLICT(series_id) DO NOTHING
            """, ("$id", metadata), ("$image", picture.Encoded), ("$hash", picture.SourceSha256),
            ("$etag", picture.ETag), ("$thumb", (object?)thumbnail.Data ?? DBNull.Value),
            ("$tag", (object?)thumbnail.ETag ?? DBNull.Value));
    }

    private static string? MissingSourceMetadata(SqliteConnection db, SqliteTransaction? tx, string work)
    {
        using var cmd = Command(db, tx, """
            SELECT m.id FROM catalog_work_alias a JOIN series_metadata m ON m.id=a.work_key
            WHERE a.work_id=$work AND m.series_key='extension/'||m.id
            AND NOT EXISTS (SELECT 1 FROM catalog_work_alias b
                LEFT JOIN content_metadata c ON c.metadata_id=b.work_key
                LEFT JOIN series_cover_preference p ON p.series_id=b.work_key
                WHERE b.work_id=$work AND (c.metadata_id IS NOT NULL OR p.series_id IS NOT NULL))
            ORDER BY m.id LIMIT 1
            """, ("$work", work));
        return cmd.ExecuteScalar() as string;
    }

    private async Task<ProviderCoverDownload?> MissingSourceCover(ProviderArtworkService? artwork, ChapterLink link,
        DiscoverySource source, CancellationToken token)
    {
        if (artwork == null || discovery?.Chapters is not MangaDexDiscovery adapter) return null;
        using (var db = Open())
            if (MissingSourceMetadata(db, null, link.WorkId) == null) return null;
        try
        {
            var url = await adapter.LookupCover(source, Guid.Parse(link.RemoteId), token);
            return await DownloadSourceCover(artwork, new(source, link.RemoteId), url, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or InvalidDataException
            or InvalidOperationException or JsonException or KeyNotFoundException or HttpRequestException
            or OperationCanceledException or NativeExtensionFailure)
        {
            // Optional artwork must not discard a valid chapter refresh.
            return null;
        }
    }
}
