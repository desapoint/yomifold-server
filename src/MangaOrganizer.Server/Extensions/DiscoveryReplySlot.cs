namespace MangaOrganizer.Server;

// A single host-selected operation. No URI, credentials or package identity
// can cross the pipe from the worker. The launch deadline covers both pipes.
internal sealed class DiscoveryReplySlot(Func<CancellationToken, Task<byte[]>> fetch)
{
    private int used;

    internal async Task ExchangeAsync(Stream output, Stream input, CancellationToken token)
    {
        if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException();
        byte[] request = new byte[2];
        await output.ReadExactlyAsync(request, token);
        if (request[0] != 1 || request[1] != 0) throw new InvalidDataException("Expected protocol 1, slot 0.");
        token.ThrowIfCancellationRequested();
        var body = await fetch(token);
        if (body.Length is < 1 or > 128 * 1024) throw new InvalidDataException("Invalid source reply size.");
        await input.WriteAsync(body, token);
    }
}
