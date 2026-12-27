namespace MangaOrganizer.Server;

// One instance per host-authorized discovery operation. Never deserialize the
// origin, plan, source identity or lifetime from a worker message.
internal sealed class DiscoveryRequestBroker : IDisposable
{
    private readonly NativeExtensionTransport transport;
    private readonly DiscoverySource source;
    private readonly Uri[] requests;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationToken token;
    private int next;
    private int active;

    internal DiscoveryRequestBroker(NativeExtensionTransport transport, DiscoverySource source,
        Uri origin, IReadOnlyList<Uri> approved, CancellationToken cancellation)
    {
        ExtensionDiscovery.Validate(source);
        if (!origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttps ||
            origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" || origin.Fragment.Length != 0 ||
            origin.OriginalString.Contains('\\') || approved.Count is < 1 or > 4)
            throw new ArgumentException("Invalid source request plan.");
        requests = approved.ToArray();
        foreach (var uri in requests)
        {
            if (!uri.IsAbsoluteUri || !NativeExtensionTransport.SameOrigin(origin, uri) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.OriginalString.Length > 2048 ||
                uri.OriginalString.Contains('\\') || uri.OriginalString.Any(char.IsControl))
                throw new ArgumentException("Invalid source destination.");
        }
        this.transport = transport;
        this.source = source;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        token = lifetime.Token;
        lifetime.CancelAfter(TimeSpan.FromSeconds(8));
    }

    // The worker can only request the next slot. Its caller supplies the
    // session identity from the verified launch, never from the response body.
    internal async Task<byte[]> ReadAsync(DiscoverySource session, int slot)
    {
        if (session != source || Interlocked.CompareExchange(ref active, 1, 0) != 0)
            throw new InvalidOperationException("Source request denied.");
        try
        {
            token.ThrowIfCancellationRequested();
            if (slot != next || next >= requests.Length)
                throw new InvalidOperationException("Source request denied.");
            var destination = requests[next++];
            using var output = new MemoryStream();
            try
            {
                // No APK index parameter, so even the GitHub asset exception is unavailable.
                await transport.FetchAsync(destination, output, 128 * 1024, TimeSpan.FromSeconds(4), token);
                token.ThrowIfCancellationRequested();
                return output.ToArray();
            }
            catch (Exception e) when (e is NativeExtensionFailure or IOException or HttpRequestException)
            {
                throw new NativeExtensionFailure(502, "Source request failed.");
            }
        }
        finally { Volatile.Write(ref active, 0); }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
