using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record ProviderCoverDownload(byte[] Encoded, byte[] SourceSha256, string Url);

internal sealed class ProviderArtworkService : IDisposable
{
    private const int MaxProviderCoverBytes = 8 * 1024 * 1024;
    private readonly MemoryCache providerArtwork = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });
    // CDN traffic has its own per-host policies, independent of metadata APIs.
    private readonly ConcurrentDictionary<string, ProviderRequestScheduler> artworkRequests = new(StringComparer.OrdinalIgnoreCase);
    private ProviderRequestScheduler Scheduler(string host) => artworkRequests.GetOrAdd(host,
        static key => new(key, new(TimeSpan.Zero, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3),
            ExecutionBudget: ProviderRequestTimeouts.ArtworkExecution)));
    private readonly HttpClient client;
    private readonly Uri? localEndpoint;
    private readonly ILogger<ProviderArtworkService> logger;

    public ProviderArtworkService(string? localOverride, ILogger<ProviderArtworkService> logger)
    {
        this.logger = logger;
        if (!string.IsNullOrEmpty(localOverride))
        {
            if (!Uri.TryCreate(localOverride, UriKind.Absolute, out var local) || !local.IsLoopback ||
                local.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(local.UserInfo))
                throw new InvalidOperationException("The artwork service override must be a loopback HTTP(S) endpoint.");
            localEndpoint = local;
        }
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MangaOrganizer/0.1");
    }

    public void Dispose()
    {
        client.Dispose();
        providerArtwork.Dispose();
        foreach (var scheduler in artworkRequests.Values) scheduler.Dispose();
    }

    public async Task<ProviderCoverDownload?> DownloadCover(string? large, string thumbnail, CancellationToken cancellationToken,
        string? intermediate, string provider, bool refresh = false, bool retryUnavailable = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        var variants = new[] { (Name: "largest", Url: large), (Name: "intermediate", Url: intermediate), (Name: "thumbnail", Url: thumbnail) }
            .Select(item => (item.Name, Url: ProviderArtworkUrls.Validate(provider, item.Url))).Where(item => item.Url is not null)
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
        try
        {
            return await ProviderRequestTimeouts.RunAsync<ProviderCoverDownload?>(provider,
                ProviderRequestTimeouts.OperationBudget(priority), "overall-timeout", cancellationToken, async overall =>
                {
                    if (refresh)
                        foreach (var item in variants) providerArtwork.Remove((provider, item.Url!));
                    // One lease per rendition. Recheck cache under the gate
                    // before any cooldown check or network slot reservation.
                    foreach (var (name, address) in variants)
                    {
                        var key = (provider, address!);
                        ProviderCoverDownload? cached = null;
                        bool TryCached() => !refresh && providerArtwork.TryGetValue<ProviderCoverDownload>(key, out cached) &&
                            !(retryUnavailable && cached is null);
                        if (TryCached())
                        {
                            if (cached is not null) return cached;
                            continue;
                        }
                        var scheduler = Scheduler(new Uri(address!).IdnHost);
                        try
                        {
                            var cacheHit = false;
                            using var lease = await scheduler.EnterRequestAsync(priority, overall,
                                cacheReady: () => cacheHit = TryCached());
                            if (cacheHit)
                            {
                                if (cached is not null) return cached;
                                continue;
                            }
                            var image = await scheduler.ExecuteAsync(overall,
                                network => DownloadRendition(provider, name, address!, scheduler, network));
                            providerArtwork.Set(key, image, new MemoryCacheEntryOptions
                            {
                                Size = (image?.Encoded.Length ?? 0) + 512,
                                AbsoluteExpirationRelativeToNow = image is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(15),
                            });
                            if (image is not null) return image;
                        }
                        catch (MetadataLookupException error)
                        {
                            // Transient scheduling and execution failures are not negative cache entries.
                            logger.LogDebug("{Provider} artwork unavailable ({Kind}).", provider, error.Kind);
                        }
                    }
                    return null;
                });
        }
        catch (MetadataLookupException error) when (error.Kind == "overall-timeout")
        {
            // Preserve the existing nullable artwork contract.
            logger.LogDebug("{Provider} artwork unavailable ({Kind}).", provider, error.Kind);
            return null;
        }
    }

    private async Task<ProviderCoverDownload?> DownloadRendition(string provider, string variant, string validated,
        ProviderRequestScheduler scheduler, CancellationToken cancellationToken)
    {
        var asset = new Uri(validated);
        try
        {
            var url = localEndpoint is { } local
                ? new UriBuilder(local) { Path = asset.AbsolutePath, Query = asset.Query }.Uri : asset;
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                throw scheduler.RateLimited(response.Headers.RetryAfter);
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
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var data = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (data.Length <= MaxProviderCoverBytes)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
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
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            logger.LogDebug("{Provider} cover {Variant} {Path} request failed ({Failure}).", provider, variant, asset.AbsolutePath,
                error.GetType().Name);
        }
        return null;
    }
}
