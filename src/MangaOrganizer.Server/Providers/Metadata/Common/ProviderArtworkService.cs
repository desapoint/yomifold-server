using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record ProviderCoverDownload(byte[] Encoded, byte[] SourceSha256, string Url);
internal sealed record ProviderArtworkResult(ProviderCoverDownload? Image, MetadataLookupException? Failure = null);

internal sealed class ProviderArtworkService : IDisposable
{
    private const int MaxProviderCoverBytes = 8 * 1024 * 1024;
    private readonly MemoryCache providerArtwork = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });
    // CDN traffic has its own per-host policies, independent of metadata APIs.
    private readonly ConcurrentDictionary<string, Lazy<ProviderRequestScheduler>> artworkRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly IConfiguration? configuration;
    // One prioritized image-processing slot globally, even across different CDNs.
    // Downloads remain independently scheduled per allowed host.
    private readonly ProviderRequestScheduler processing = new("Artwork processing", new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
    private readonly object cacheMutation = new();
    private long cacheGeneration;
    private int disposed;

    private ProviderRequestScheduler Scheduler(string host) => artworkRequests.GetOrAdd(host,
        key => new Lazy<ProviderRequestScheduler>(() => new(key, ArtworkPolicy(key)))).Value;

    private ProviderRequestPolicy ArtworkPolicy(string host)
    {
        // Local operator policy, not a claim about the host's published limits.
        var section = configuration?.GetSection("ProviderArtwork:Hosts:" + host);
        var spacing = Math.Clamp(section?.GetValue<int?>("MinimumSpacingMs") ?? 0, 0, 60000);
        var cooldown = Math.Clamp(section?.GetValue<int?>("DefaultCooldownSeconds") ?? 30, 1, 3600);
        return new(TimeSpan.FromMilliseconds(spacing), TimeSpan.FromSeconds(cooldown), TimeSpan.FromSeconds(3),
            ExecutionBudget: ProviderRequestTimeouts.ArtworkExecution);
    }
    private readonly HttpClient client;
    private readonly Uri? localEndpoint;
    private readonly ILogger<ProviderArtworkService> logger;

    public ProviderArtworkService(string? localOverride, ILogger<ProviderArtworkService> logger, IConfiguration? configuration = null)
    {
        this.logger = logger;
        this.configuration = configuration;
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
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        client.Dispose();
        providerArtwork.Dispose();
        processing.Dispose();
        foreach (var scheduler in artworkRequests.Values)
            if (scheduler.IsValueCreated) scheduler.Value.Dispose();
    }

    // Compatibility for callers that only need the existing nullable image.
    public async Task<ProviderCoverDownload?> DownloadCover(string? large, string thumbnail, CancellationToken cancellationToken,
        string? intermediate, string provider, bool refresh = false, bool retryUnavailable = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        (await DownloadCoverDetailed(large, thumbnail, cancellationToken, intermediate, provider, refresh, retryUnavailable, priority)).Image;

    public async Task<ProviderArtworkResult> DownloadCoverDetailed(string? large, string thumbnail, CancellationToken cancellationToken,
        string? intermediate, string provider, bool refresh = false, bool retryUnavailable = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var variants = new[] { (Name: "largest", Url: large), (Name: "intermediate", Url: intermediate), (Name: "thumbnail", Url: thumbnail) }
            .Select(item => (item.Name, Url: ProviderArtworkUrls.Validate(provider, item.Url))).Where(item => item.Url is not null)
            .DistinctBy(item => item.Url, StringComparer.Ordinal).ToArray();
        if (variants.Length == 0) return new(null);
        // Invalidate all requested renditions atomically. An older in-flight
        // download cannot repopulate an invalidated entry after a refresh.
        if (refresh)
        {
            lock (cacheMutation)
            {
                cacheGeneration++;
                foreach (var item in variants) providerArtwork.Remove((provider, item.Url!));
            }
        }
        try
        {
            return await ProviderRequestTimeouts.RunAsync<ProviderArtworkResult>(provider,
                ProviderRequestTimeouts.OperationBudget(priority), "overall-timeout", cancellationToken, async overall =>
                {
                    MetadataLookupException? failure = null;
                    foreach (var (name, address) in variants)
                    {
                        var key = (provider, address!);
                        ProviderCoverDownload? cached = null;
                        bool TryCached() => !refresh && providerArtwork.TryGetValue<ProviderCoverDownload>(key, out cached) &&
                            !(retryUnavailable && cached is null);
                        if (TryCached())
                        {
                            if (cached is not null) return new(cached);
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
                                if (cached is not null) return new(cached);
                                continue;
                            }
                            long generation;
                            lock (cacheMutation) generation = cacheGeneration;
                            var bytes = await scheduler.ExecuteAsync(overall,
                                network => DownloadBytes(provider, name, address!, scheduler, network));
                            ProviderCoverDownload? image = null;
                            if (bytes is not null)
                            {
                                // Waiting for the decoder is not network execution time.
                                using var decode = await processing.EnterRequestAsync(priority, overall);
                                image = await processing.ExecuteAsync(overall, token =>
                                    Task.Run(() => EncodeRendition(provider, name, address!, bytes, token), token));
                            }
                            lock (cacheMutation)
                            {
                                if (generation == cacheGeneration)
                                    providerArtwork.Set(key, image, new MemoryCacheEntryOptions
                                    {
                                        Size = (image?.Encoded.Length ?? 0) + 512,
                                        AbsoluteExpirationRelativeToNow = image is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(15),
                                    });
                            }
                            if (image is not null) return new(image);
                        }
                        catch (MetadataLookupException error)
                        {
                            // Transient failures never become negative cache entries.
                            failure ??= error;
                            logger.LogDebug("{Provider} artwork unavailable ({Kind}).", provider, error.Kind);
                        }
                        // ProviderRequestDeferredException deliberately escapes for
                        // durable background work; its owner must persist RetryAt.
                    }
                    return new(null, failure);
                });
        }
        catch (MetadataLookupException error) when (error.Kind == "overall-timeout")
        {
            return new(null, error);
        }
    }

    private async Task<byte[]?> DownloadBytes(string provider, string variant, string validated,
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
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
            if (!response.IsSuccessStatusCode)
                throw new MetadataLookupException($"{provider} rejected the artwork request.");
            if (response.Content.Headers.ContentLength is > MaxProviderCoverBytes) return null;
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var data = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                if (data.Length + read > MaxProviderCoverBytes) return null;
                data.Write(buffer, 0, read);
            }
            return data.ToArray();
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            logger.LogDebug("{Provider} cover {Variant} {Path} request failed ({Failure}).", provider, variant, asset.AbsolutePath, error.GetType().Name);
            throw new MetadataLookupException($"{provider} artwork could not be reached.");
        }
    }

    private ProviderCoverDownload? EncodeRendition(string provider, string variant, string validated, byte[] bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var data = new MemoryStream(bytes, writable: false);
        var asset = new Uri(validated);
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
        cancellationToken.ThrowIfCancellationRequested();
        var saved = RasterImage.Inspect(encoded) ?? image;
        logger.LogDebug("Prepared {Provider} cover {Variant} {Path}, {Width} by {Height} pixels.", provider, variant, asset.AbsolutePath, saved.Width, saved.Height);
        return new(encoded, SHA256.HashData(image.Bytes), validated);
    }
}
