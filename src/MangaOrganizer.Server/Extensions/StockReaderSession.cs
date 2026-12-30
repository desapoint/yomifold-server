using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record ReaderReply(Uri Destination, int Status, string MediaType, byte[] Body)
{
    internal byte[] Accept(Uri requested, string expected, int limit)
    {
        if (requested.Scheme != Uri.UriSchemeHttps || requested.OriginalString != Destination.OriginalString ||
            Status != 200 || MediaType != expected || Body.Length == 0 || Body.Length > limit)
            throw new InvalidDataException("Reader response did not match the authorized request.");
        return Body;
    }
}

// Transport implementations must reject redirects before following them. Only
// generated responses are registered until the production reader is qualified.
internal delegate Task<ReaderReply> ReaderTransport(Uri destination, string type, int limit, CancellationToken token);

// Session-local approval. A replacement grant cannot revive an older session.
internal sealed class ReaderConsent(Guid owner, ReaderRelease release,
    IEnumerable<ReaderPermission> approved, Action<ReaderPermission> revalidate)
{
    private readonly HashSet<ReaderPermission> grants = approved.ToHashSet();
    private readonly long expires = Environment.TickCount64 + 15 * 60_000;
    private volatile bool revoked;
    internal ReaderRelease Release => release;
    internal void Revoke() => revoked = true;

    internal void Require(Guid caller, ReaderPermission permission)
    {
        void Current()
        {
            if (caller == Guid.Empty || owner != caller || release != permission.Release ||
                revoked || Environment.TickCount64 >= expires)
                throw new NativeExtensionFailure(403, "Reader approval expired or changed.");
        }
        void Check(ReaderOperation operation)
        {
            var scope = new ReaderPermission(release, operation);
            if (!grants.Contains(scope)) throw new NativeExtensionFailure(403, "Reader permission unavailable.");
            revalidate(scope);
        }
        Current();
        Check(ReaderOperation.Feed);
        if (permission.Operation is ReaderOperation.Manifest or ReaderOperation.Image)
            Check(ReaderOperation.Manifest);
        if (permission.Operation == ReaderOperation.Image) Check(ReaderOperation.Image);
        if (!Enum.IsDefined(permission.Operation)) throw new InvalidDataException();
        Current();
    }
}

internal sealed partial class NativeExtensionStore
{
    // Deliberately distinct from linked OpenPages. Reading grants never authorize Import.
    private sealed record StockPages(ReaderConsent Consent, byte[][] Images);

    internal async Task<DirectResponse> OpenGrantedReader(Guid owner, ReaderBridge bridge, InstalledSourceWorker worker,
        ReaderTransport images, CancellationToken token)
    {
        RequireEnabled();
        var report = await worker.RunGrantedReader(owner, bridge, token);
        return await OpenStockSession(owner, bridge, report, images, token);
    }

    internal async Task<DirectResponse> OpenStockSession(Guid owner, ReaderBridge bridge, string report,
        ReaderTransport transport, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        if (!await directSlot.WaitAsync(0, ct)) throw new NativeExtensionFailure(429, "Reader busy.");
        try
        {
            RequireEnabled();
            var release = bridge.Release;
            var grant = new ReaderPermission(release, ReaderOperation.Image);
            bridge.Consent.Require(owner, grant);
            if (report.Length > 16352) throw new InvalidDataException();
            var fields = report.Split('\t');
            if (fields.Length != release.Pages + 6 || fields[0] != "\u0001\u0002\u0003R2" ||
                fields[1] != release.Language || fields[2] != $"/manga/{release.Work:D}" ||
                fields[3] != $"/chapter/{release.Chapter:D}" ||
                fields[4] != release.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) || fields[^1] != "factory=62")
                throw new InvalidDataException();
            var paths = fields[5..^1];
            var images = new byte[release.Pages][];
            var sizes = new DirectSize[release.Pages];
            int remaining = ReviewedPageTransfer.ChapterLimit;
            async Task<byte[]> Fetch(Uri uri, string type, int limit, CancellationToken cancel)
            {
                if (remaining <= 0 || type != "image/jpeg") throw new InvalidDataException();
                using var request = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                request.CancelAfter(TimeSpan.FromSeconds(8));
                int budget = Math.Min(limit, remaining);
                var reply = await transport(uri, type, budget, request.Token);
                request.Token.ThrowIfCancellationRequested();
                var bytes = reply.Accept(uri, type, budget);
                remaining -= bytes.Length;
                return bytes;
            }
            for (int i = 0; i < images.Length; i++)
            {
                var page = await bridge.Read(owner, paths, i, Fetch, ct);
                images[i] = page.Bytes;
                var size = RasterImage.Inspect(page.Bytes) ?? throw new InvalidDataException();
                sizes[i] = new(size.Width, size.Height);
            }
            bridge.Consent.Require(owner, grant);
            ct.ThrowIfCancellationRequested();
            RequireEnabled();
            var session = Guid.NewGuid();
            directPages.Clear();
            directPages.Set(session, new StockPages(bridge.Consent, images), new MemoryCacheEntryOptions()
                .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
            return new(null, session, sizes);
        }
        finally { directSlot.Release(); }
    }
}

internal sealed partial class InstalledSourceWorker
{
    internal async Task<string> RunGrantedReader(Guid owner, ReaderBridge bridge, CancellationToken token)
    {
        var release = bridge.Release;
        var grant = new ReaderPermission(release, ReaderOperation.Image);
        bridge.Consent.Require(owner, grant);
        if (FactoryLanguage(release.Source) != release.Language || !SupportedUser() ||
            !PrivateApkTool.Available || !File.Exists(Path.Combine(PrivateApkTool.Root, "FactoryReader.class")) ||
            !File.Exists(Path.Combine(PrivateApkTool.Root, "api", "fixture", "BrokerReader.class")) ||
            File.Exists(Path.Combine(PrivateApkTool.Root, "FactoryProbe.class")) ||
            !await Active.WaitAsync(0, token)) throw new InvalidOperationException();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var source = release.Source;
            using var frame = await VerifiedInput(source, 118194, "106009", "1.6.9", deadline.Token);
            frame.Write(bridge.Command(owner));
            frame.Position = 0;
            _ = artifact(source);
            var report = await Launch(frame, deadline.Token, "FactoryReader", "read", source.SourceId);
            deadline.Token.ThrowIfCancellationRequested();
            _ = artifact(source);
            bridge.Consent.Require(owner, grant);
            return report;
        }
        finally { Active.Release(); }
    }
}
