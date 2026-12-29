namespace MangaOrganizer.Server;

// A single host-selected operation. No URI, credentials or package identity
// can cross the pipe from the worker. The launch deadline covers both pipes.
internal sealed class DiscoveryReplySlot(Func<CancellationToken, Task<byte[]>> fetch)
{
    private int used;
    private readonly byte[] expected = [1, 0];

    internal DiscoveryReplySlot(DiscoverySource source, Uri target, Func<CancellationToken, Task<byte[]>> read)
        : this(read)
    {
        ExtensionDiscovery.Validate(source);
        if (!target.IsAbsoluteUri || target.Scheme != Uri.UriSchemeHttps ||
            target.UserInfo.Length != 0 || target.Fragment.Length != 0) throw new ArgumentException("Invalid GET plan");
        var binding = System.Text.Encoding.UTF8.GetBytes($"GET\n{source.SourceId}\n{target.AbsoluteUri}");
        expected = [2, 0, ..System.Security.Cryptography.SHA256.HashData(binding)];
    }

    internal async Task ExchangeAsync(Stream output, Stream input, CancellationToken token)
    {
        if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException();
        byte[] request = new byte[expected.Length];
        await output.ReadExactlyAsync(request, token);
        if (!request.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("Unexpected source operation.");
        token.ThrowIfCancellationRequested();
        var body = await fetch(token);
        if (body.Length is < 1 or > 128 * 1024) throw new InvalidDataException("Invalid source reply size.");
        await input.WriteAsync(body, token);
        await input.FlushAsync(token);
    }
}
