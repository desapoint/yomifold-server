using System.Buffers;
using System.Net;
using System.Text.RegularExpressions;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MangaOrganizer.Server;

internal sealed class NativeExtensionFailure(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

internal sealed class NativeExtensionTransport
{
    private readonly Uri? fixture;
    private readonly string? fixtureCertificate;
    internal NativeExtensionTransport(IConfiguration config, IWebHostEnvironment environment)
    {
        // No production bypass. The only special test destination is an exact loopback
        // origin and a pinned disposable certificate, explicitly configured in Development.
        if (environment.IsDevelopment() &&
            Uri.TryCreate(config["YOMIFOLD_EXTENSION_FIXTURE_ORIGIN"], UriKind.Absolute, out var origin) &&
            origin.Scheme == "https" && origin.Host == "127.0.0.1" && origin.AbsolutePath == "/" &&
            origin.UserInfo.Length == 0 && origin.Query.Length == 0 && origin.Fragment.Length == 0 &&
            NativeExtensionCatalog.TrySigner(config["YOMIFOLD_EXTENSION_FIXTURE_CA_SHA256"], out var signer))
        {
            fixture = origin;
            fixtureCertificate = signer;
        }
    }

    internal static Uri ParseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath.EndsWith('/') || uri.OriginalString.Contains('\\'))
            throw new NativeExtensionFailure(400, "Use an HTTPS repository or APK URL without credentials, queries, or fragments.");
        return uri;
    }

    internal static bool SameOrigin(Uri first, Uri second) =>
        first.Scheme == second.Scheme && first.IdnHost.Equals(second.IdnHost, StringComparison.OrdinalIgnoreCase) && first.Port == second.Port;

    internal static bool GitHubRelease(Uri index, Uri asset)
    {
        if (index.Scheme != "https" || asset.Scheme != "https" || !index.IsDefaultPort || !asset.IsDefaultPort ||
            index.Host != "raw.githubusercontent.com" || asset.Host != "github.com" ||
            asset.UserInfo.Length != 0 || asset.Query.Length != 0 || asset.Fragment.Length != 0)
            return false;
        var source = index.AbsolutePath.Split('/');
        var target = asset.AbsolutePath.Split('/');
        return source.Length >= 5 && target.Length == 7 &&
            Regex.IsMatch(source[1], "^[A-Za-z0-9-]+$") && Regex.IsMatch(source[2], "^[A-Za-z0-9_.-]+$") &&
            source[1].Equals(target[1], StringComparison.OrdinalIgnoreCase) &&
            source[2].Equals(target[2], StringComparison.OrdinalIgnoreCase) &&
            target[3] == "releases" && target[4] == "download" &&
            Regex.IsMatch(target[5], "^[A-Za-z0-9_.+-]+$") &&
            Regex.IsMatch(target[6], @"^[A-Za-z0-9_.+-]+\.apk$");
    }

    internal static Uri ReleaseRedirect(Uri? location)
    {
        if (location is not { IsAbsoluteUri: true } || location.Scheme != "https" || !location.IsDefaultPort ||
            location.Host != "release-assets.githubusercontent.com" || location.UserInfo.Length != 0 ||
            location.Fragment.Length != 0 || location.OriginalString.Length > 8192 ||
            !Regex.IsMatch(location.AbsolutePath, @"^/github-production-release-asset/[0-9]+/[A-Fa-f0-9-]+$"))
            throw new NativeExtensionFailure(502, "Unexpected GitHub release asset destination.");
        return location;
    }

    internal static Uri SameOriginUrl(Uri origin, string value)
    {
        var uri = ParseUrl(value);
        if (!SameOrigin(origin, uri))
            throw new NativeExtensionFailure(400, "Repository resources must stay on the explicitly trusted HTTPS origin.");
        return uri;
    }

    // Deny rather than guess on reserved, private, loopback, link-local, transition,
    // shared, benchmarking, multicast and documentation addresses. Use DNS once
    // per connection and connect only to the checked IP (not the hostname).
    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224 ||
                b[0] == 100 && b[1] is >= 64 and <= 127 ||
                b[0] == 169 && b[1] == 254 ||
                b[0] == 172 && b[1] is >= 16 and <= 31 ||
                b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2 || b[1] == 88 && b[2] == 99) ||
                b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) ||
                b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || (b[0] & 0xe0) != 0x20 || address.ScopeId != 0)
            return false;
        return !(b[0] == 0x20 && (b[1] == 1 && (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8) || b[1] == 2) ||
            b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0);
    }

    private bool IsFixture(Uri uri) => fixture is not null && SameOrigin(fixture, uri);
    private HttpClient CreateClient(Uri uri) => CreateClient(uri, IsFixture(uri) ? fixtureCertificate : null);

    internal static HttpClient PublicArtworkClient(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || uri.UserInfo.Length != 0 ||
            MangaDexPolicies.ValidateCover(uri.AbsoluteUri) != uri.AbsoluteUri)
            throw new HttpRequestException("Unapproved source artwork.");
        return CreateClient(uri, null);
    }

    private static HttpClient CreateClient(Uri uri, string? fixtureCertificate)
    {
        var isFixture = fixtureCertificate != null;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            MaxResponseHeadersLength = 32,
            ConnectCallback = async (context, token) =>
            {
                var host = context.DnsEndPoint.Host;
                if (!host.Equals(uri.IdnHost, StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port != uri.Port)
                    throw new HttpRequestException("Unexpected repository destination.");
                var addresses = await Dns.GetHostAddressesAsync(host, token);
                if (addresses.Length == 0 || addresses.Any(a => isFixture ? !a.Equals(IPAddress.Loopback) : !IsPublicAddress(a)))
                    throw new HttpRequestException("Repository destination is not a permitted public address.");
                Exception? last = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, uri.Port), token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException e) { socket.Dispose(); last = e; }
                    catch { socket.Dispose(); throw; }
                }
                throw new HttpRequestException("Repository connection failed.", last);
            }
        };
        if (isFixture)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            {
                if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
                    return false;
                using var cert = new X509Certificate2(certificate);
                return cert.NotBefore.ToUniversalTime() <= DateTime.UtcNow && cert.NotAfter.ToUniversalTime() >= DateTime.UtcNow &&
                    Convert.ToHexString(SHA256.HashData(cert.RawData)).Equals(fixtureCertificate, StringComparison.OrdinalIgnoreCase);
            };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("YomifoldServer/NativeExtensionRepository");
        return client;
    }

    internal async Task<byte[]> ReadJsonAsync(Uri uri, CancellationToken cancellation)
    {
        using var stream = new MemoryStream();
        await FetchAsync(uri, stream, 16 * 1024 * 1024, TimeSpan.FromSeconds(25), cancellation);
        return stream.ToArray();
    }

    internal async Task FetchAsync(Uri uri, Stream output, long maximum, TimeSpan timeout, CancellationToken cancellation, Uri? apkIndex = null,
        string? requiredMediaType = null)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timer.CancelAfter(timeout);
#if OFFLINE_CATALOGUE_FIXTURE
        using var client = new HttpClient(new CatalogueResponses());
#elif GENERATED_EPISODE_RESPONSES
        using var client = new HttpClient(new GeneratedEpisodeResponses());
#else
        using var client = CreateClient(uri);
#endif
        try
        {
            var github = apkIndex != null && GitHubRelease(apkIndex, uri);
            if (apkIndex != null && !github && !SameOrigin(apkIndex, uri))
                throw new NativeExtensionFailure(400, "APK destination is outside this repository.");
            using var first = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timer.Token);
            var redirect = github && first.StatusCode == HttpStatusCode.Found
                ? ReleaseRedirect(first.Headers.Location) : null;
            // One pinned hop, sharing the original timeout. Never persist the signed query.
            using var assetClient = redirect == null ? null : CreateClient(redirect);
            using var asset = assetClient == null ? null :
                await assetClient.GetAsync(redirect!, HttpCompletionOption.ResponseHeadersRead, timer.Token);
            var response = asset ?? first;
            if (response.StatusCode != HttpStatusCode.OK)
                throw new NativeExtensionFailure(502, "Repository returned an unavailable or redirected response.");
            if (requiredMediaType != null && (!string.Equals(requiredMediaType,
                response.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentRange != null))
                throw new NativeExtensionFailure(502, "Unexpected transfer content type or range.");
            if (response.Content.Headers.ContentLength is long declared && (declared < 1 || declared > maximum))
                throw new NativeExtensionFailure(400, "Repository response exceeds the allowed size.");
            // The qualified subset intentionally rejects compressed encodings to avoid
            // decompression amplification; file-level gzip is bounded separately for .pb indexes.
            if (response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new NativeExtensionFailure(400, "Compressed repository responses are not yet supported.");
            await using var stream = await response.Content.ReadAsStreamAsync(timer.Token);
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            long length = 0;
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), timer.Token);
                    if (read == 0) break;
                    length += read;
                    if (length > maximum) throw new NativeExtensionFailure(400, "Repository response exceeds the allowed size.");
                    await output.WriteAsync(buffer.AsMemory(0, read), timer.Token);
                }
                if (length == 0 || response.Content.Headers.ContentLength is long expected && expected != length)
                    throw new NativeExtensionFailure(502, "Incomplete repository response.");
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (HttpRequestException) { throw new NativeExtensionFailure(502, "Repository connection, destination or TLS validation failed."); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new NativeExtensionFailure(502, "Repository request timed out."); }
    }
}
