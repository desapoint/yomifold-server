using System.Text.Json;
using MangaOrganizer.Server;
using Microsoft.AspNetCore.Builder;

internal static class FactoryMetadataSmoke
{
    // Only this host-selected title is approved. Never relay worker headers or URLs.
    internal static async Task Fetch()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var bytes = await Approved(new NativeExtensionTransport(builder.Configuration, builder.Environment), CancellationToken.None);
        await Console.OpenStandardOutput().WriteAsync(bytes);
    }

    internal static async Task<byte[]> Approved(NativeExtensionTransport transport, CancellationToken token)
    {
        var origin = new Uri("https://api.mangadex.org/");
        var target = new Uri(origin, "manga?limit=20&offset=0&includes%5B%5D=cover_art&title=Ubunchu" +
            "&contentRating%5B%5D=safe&order%5Brelevance%5D=desc&includedTagsMode=AND&excludedTagsMode=OR");
        var identity = new DiscoverySource(MangaDexDiscovery.Package, MangaDexDiscovery.Signer,
            "2499283573021220255", "2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        using var broker = new DiscoveryRequestBroker(transport, identity, origin, [target], budget.Token);
        var bytes = await broker.ReadAsync(identity, 0);
        Validate(bytes);
        return bytes;
    }

    internal static async Task<byte[]> Read(Stream input, CancellationToken token)
    {
        var buffer = new byte[8193];
        int count = await input.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        var bytes = buffer[..count];
        Validate(bytes);
        return bytes;
    }

    internal static async Task Controls()
    {
        const string sample = """
            {"total":1,"offset":0,"data":[{"id":"a6bfedbc-9846-4a97-9fcb-77a426d978e6","attributes":{"contentRating":"safe"}}]}
            """;
        Validate(System.Text.Encoding.UTF8.GetBytes(sample));
        foreach (var invalid in new[] { sample.Replace("safe", "unknown"), sample.Replace("a6bf", "1111"),
            sample.Replace(":0", ":20"), sample.Replace(":1", ":2"), sample.PadRight(8193), sample[..^1], "" })
        {
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(invalid));
            try { await Read(input, CancellationToken.None); }
            catch (Exception error) when (error is JsonException or InvalidDataException) { continue; }
            throw new Exception("Accepted an invalid factory response");
        }
    }

    private static void Validate(byte[] bytes)
    {
        if (bytes.Length is < 1 or > 8192) throw new InvalidDataException("Unexpected metadata size");
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var data = root.GetProperty("data");
        if (root.GetProperty("total").GetInt32() != 1 || root.GetProperty("offset").GetInt32() != 0 ||
            data.GetArrayLength() != 1 || data[0].GetProperty("id").GetString() != "a6bfedbc-9846-4a97-9fcb-77a426d978e6" ||
            data[0].GetProperty("attributes").GetProperty("contentRating").GetString() != "safe")
            throw new InvalidDataException("Unexpected search result");
    }
}
