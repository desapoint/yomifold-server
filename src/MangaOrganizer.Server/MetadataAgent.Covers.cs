using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record ProviderCoverDownload(byte[] Encoded, byte[] SourceSha256, string Url);

internal sealed partial class MetadataAgent
{
    private const int MaxProviderCoverBytes = 8 * 1024 * 1024;
    private readonly MemoryCache providerArtwork = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });
    private readonly SemaphoreSlim artworkRequests = new(1);

    public async Task<ProviderCoverDownload?> DownloadCover(string? large, string thumbnail, CancellationToken cancellationToken,
        string? intermediate, string provider, bool refresh = false, bool retryUnavailable = false)
    {
        var variants = new[] { (Name: "largest", Url: large), (Name: "intermediate", Url: intermediate), (Name: "thumbnail", Url: thumbnail) }
            .Select(item => (item.Name, Url: ReviewedArtworkUrl(provider, item.Url))).Where(item => item.Url is not null)
            .DistinctBy(item => item.Url, StringComparer.Ordinal).ToArray();
        if (variants.Length == 0) return null;
        if (!refresh)
        {
            // A cached rendition should be served even if another cover is downloading.
            foreach (var (_, address) in variants)
            {
                if (!providerArtwork.TryGetValue<ProviderCoverDownload>((provider, address!), out var image) ||
                    retryUnavailable && image is null) break;
                if (image is not null) return image;
            }
        }
        await artworkRequests.WaitAsync(cancellationToken);
        try
        {
            if (refresh)
                foreach (var item in variants) providerArtwork.Remove((provider, item.Url!));

            foreach (var (name, address) in variants)
            {
                var key = (provider, address!);
                if (!providerArtwork.TryGetValue<ProviderCoverDownload>(key, out var image) ||
                    retryUnavailable && image is null)
                {
                    image = await DownloadRendition(provider, name, address!, cancellationToken);
                    providerArtwork.Set(key, image, new MemoryCacheEntryOptions
                    {
                        Size = (image?.Encoded.Length ?? 0) + 512,
                        AbsoluteExpirationRelativeToNow = image is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(15),
                    });
                }
                if (image is not null) return image;
            }
            return null;
        }
        finally { artworkRequests.Release(); }
    }

    private async Task<ProviderCoverDownload?> DownloadRendition(string provider, string variant, string validated,
        CancellationToken cancellationToken)
    {
        var asset = new Uri(validated);
        var url = endpoint.IsLoopback
            ? new UriBuilder(endpoint) { Path = asset.AbsolutePath, Query = asset.Query }.Uri
            : asset;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("{Provider} cover {Variant} {Path} returned HTTP {StatusCode}.", provider, variant, asset.AbsolutePath, (int)response.StatusCode);
                return null;
            }
            if (response.Content.Headers.ContentLength is > MaxProviderCoverBytes)
            {
                logger.LogDebug("{Provider} cover {Variant} {Path} exceeds the download limit.", provider, variant, asset.AbsolutePath);
                return null;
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
                return null;
            }
            if (CoverCache.EncodeProviderCover(image) is not { } encoded)
            {
                logger.LogDebug("{Provider} cover {Variant} {Path} failed encoding.", provider, variant, asset.AbsolutePath);
                return null;
            }
            var saved = RasterImage.Inspect(encoded) ?? image;
            logger.LogDebug("Prepared {Provider} cover {Variant} {Path}, {Width} by {Height} pixels.", provider, variant, asset.AbsolutePath, saved.Width, saved.Height);
            return new(encoded, SHA256.HashData(image.Bytes), validated);
        }
        catch (Exception error) when (error is HttpRequestException or IOException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("{Provider} cover {Variant} {Path} request failed ({Failure}).", provider, variant, asset.AbsolutePath,
                error is OperationCanceledException ? "timeout" : error.GetType().Name);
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
            "mangadex" => url.Host == "uploads.mangadex.org" && url.Query.Length == 0 &&
                url.AbsolutePath.Split('/') is ["", "covers", var mangaId, var file] &&
                Guid.TryParseExact(mangaId, "D", out _) && MangaDexMetadataProvider.IsCoverFilename(file),
            "mangaupdates" => url.Host == "cdn.mangaupdates.com",
            "mangabaka" => url.Host is "cdn.mangabaka.dev" or "images.mangabaka.dev",
            _ => false,
        };
        return allowed ? url.AbsoluteUri : null;
    }
}
