using System.Security.Cryptography;

namespace MangaOrganizer.Server;

internal sealed record ProviderCoverDownload(byte[] Encoded, byte[] SourceSha256);

internal sealed partial class MetadataAgent
{
    private const int MaxProviderCoverBytes = 8 * 1024 * 1024;

    public async Task<ProviderCoverDownload?> DownloadCover(string? large, string thumbnail, CancellationToken cancellationToken,
        string? intermediate, string provider)
    {
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (variant, source) in new[] { ("largest", large), ("intermediate", intermediate), ("thumbnail", thumbnail) })
        {
            if (source is null || !attempted.Add(source)) continue;
            if (ReviewedArtworkUrl(provider, source) is not { } validated)
            {
                logger.LogDebug("Skipped {Provider} cover {Variant} with an invalid URL.", provider, variant);
                continue;
            }
            var asset = new Uri(validated);
            var url = endpoint.IsLoopback ? new Uri(endpoint, asset.PathAndQuery) : asset;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogDebug("{Provider} cover {Variant} {Path} returned HTTP {StatusCode}.", provider, variant, asset.AbsolutePath, (int)response.StatusCode);
                    continue;
                }
                if (response.Content.Headers.ContentLength is > MaxProviderCoverBytes)
                {
                    logger.LogDebug("{Provider} cover {Variant} {Path} exceeds the download limit.", provider, variant, asset.AbsolutePath);
                    continue;
                }
                using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var data = new MemoryStream();
                var buffer = new byte[64 * 1024];
                while (data.Length <= MaxProviderCoverBytes)
                {
                    var read = await stream.ReadAsync(buffer, deadline.Token);
                    if (read == 0) break;
                    data.Write(buffer, 0, read);
                }
                data.Position = 0;
                if (RasterImage.Read(data, data.Length, MaxProviderCoverBytes) is not { } image)
                {
                    logger.LogDebug("{Provider} cover {Variant} {Path} failed image validation ({Bytes} bytes).", provider, variant, asset.AbsolutePath, data.Length);
                    continue;
                }
                if (CoverCache.Encode(image) is not { } encoded)
                {
                    logger.LogDebug("{Provider} cover {Variant} {Path} failed encoding.", provider, variant, asset.AbsolutePath);
                    continue;
                }
                var saved = RasterImage.Inspect(encoded) ?? image;
                logger.LogDebug("Prepared {Provider} cover {Variant} {Path}, {Width} by {Height} pixels.", provider, variant, asset.AbsolutePath, saved.Width, saved.Height);
                return new(encoded, SHA256.HashData(image.Bytes));
            }
            catch (Exception error) when (error is HttpRequestException or IOException ||
                error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug("{Provider} cover {Variant} {Path} request failed ({Failure}).", provider, variant, asset.AbsolutePath,
                    error is OperationCanceledException ? "timeout" : error.GetType().Name);
            }
        }
        return null;
    }
    internal static (string Provider, string Url)? ResolveSavedArtwork(string? address)
    {
        foreach (var provider in MetadataProviderSettings.Providers)
            if (ReviewedArtworkUrl(provider.Id, address) is { } url) return (provider.Id, url);
        return null;
    }

    internal static string? ReviewedArtworkUrl(string provider, string? value)
    {
        if (provider == "anilist") return CoverUrl(value);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != "https" || !url.IsDefaultPort ||
            url.UserInfo.Length != 0 || url.Fragment.Length != 0) return null;
        var allowed = provider switch
        {
            "mangadex" => url.Host == "uploads.mangadex.org" && url.AbsolutePath.StartsWith("/covers/", StringComparison.Ordinal),
            "mangaupdates" => url.Host == "cdn.mangaupdates.com",
            "mangabaka" => url.Host is "cdn.mangabaka.dev" or "images.mangabaka.dev",
            _ => false,
        };
        return allowed ? url.AbsoluteUri : null;
    }
}
