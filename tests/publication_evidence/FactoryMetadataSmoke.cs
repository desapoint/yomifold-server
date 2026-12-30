using System.Text.Json;
using MangaOrganizer.Server;
using Microsoft.AspNetCore.Builder;

internal static class FactoryMetadataSmoke
{
#if !STOCK_SEARCH_ONLY
    // Only this host-selected title is approved. Never relay worker headers or URLs.
    internal static async Task Fetch()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var bytes = await Approved(new NativeExtensionTransport(builder.Configuration, builder.Environment), CancellationToken.None);
        await Console.OpenStandardOutput().WriteAsync(bytes);
    }

#endif
    private static readonly Uri Origin = new("https://api.mangadex.org/");
    private static readonly DiscoverySource English = new(MangaDexDiscovery.Package, MangaDexDiscovery.Signer,
        "2499283573021220255", "2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04");

#if STOCK_PAGING_AUDIT
    internal static void Audit(byte[] body, int number)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(body, documentOptions:
            new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false })!;
        var rows = root["data"]!.AsArray();
        int total = root["total"]!.GetValue<int>(), offset = (number - 1) * 20;
        if (root["result"]!.GetValue<string>() != "ok" || root["response"]!.GetValue<string>() != "collection" ||
            root["limit"]!.GetValue<int>() != 20 || root["offset"]!.GetValue<int>() != offset ||
            total <= 20 || rows.Count != Math.Min(20, total - offset)) throw new InvalidDataException();
        var ids = new List<Guid>();
        int missing = 0;
        foreach (var row in rows)
        {
            var attr = row!["attributes"]!;
            if (row["type"]!.GetValue<string>() != "manga" || attr["contentRating"]!.GetValue<string>() != "safe" ||
                attr["status"]!.GetValue<string>() != "ongoing" ||
                !Guid.TryParseExact(row["id"]!.GetValue<string>(), "D", out var id) ||
                id == Guid.Empty || ids.Contains(id)) throw new InvalidDataException();
            ids.Add(id);
            if (attr["title"]!["en"] == null) missing++;
            if (attr["description"] is System.Text.Json.Nodes.JsonObject map)
            {
                if (map.Any(pair => pair.Value?.GetValueKind() != JsonValueKind.String)) throw new InvalidDataException();
                map.Clear();
            }
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(root);
        Console.Error.WriteLine($"Stock paging offset={offset} count={ids.Count} total={total} missingEnglish={missing} projected={bytes.Length}");
        var fingerprints = ids.Select(id => Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(id.ToByteArray())));
        Console.Error.WriteLine("Stock order " + string.Join(",", fingerprints));
    }

    internal static Uri PagingPlan(int number)
    {
        if (number is not (1 or 2)) throw new InvalidDataException();
        return new Uri(Plan("ongoing").AbsoluteUri.Replace("title=Ubunchu", "title=School")
            .Replace("offset=0", number == 1 ? "offset=0" : "offset=20"));
    }

    internal static async Task<StockSearchPage> Paging(NativeExtensionTransport transport,
        DiscoverySource source, int number, Stream output, CancellationToken token)
    {
        if (source != English) throw new InvalidDataException();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        using var broker = new DiscoveryRequestBroker(transport, source, Origin, [PagingPlan(number)], budget.Token);
        var body = await broker.ReadAsync(source, 0);
        Console.Error.WriteLine($"Stock metadata page {number}: {body.Length} bytes");
        var result = StockSearchPage.Project(body, number, output);
        Console.Error.WriteLine($"Stock paired payload {number}: {output.Length - 40} bytes");
        Audit(body, number);
        return result;
    }
#endif

    internal static Uri Plan(string? status) => new(Origin,
        "manga?limit=20&offset=0&includes%5B%5D=cover_art&title=Ubunchu&contentRating%5B%5D=safe" +
        (status switch
        {
            null => "&order%5Brelevance%5D=desc",
            "completed" => "&status%5B%5D=completed&order%5Brelevance%5D=desc",
            "ongoing" => "&status%5B%5D=ongoing&order%5BlatestUploadedChapter%5D=asc",
            _ => throw new InvalidDataException()
        }) + "&includedTagsMode=AND&excludedTagsMode=OR");

#if !STOCK_SEARCH_ONLY
    internal static Task<byte[]> Approved(NativeExtensionTransport transport, CancellationToken token)
        => Approved(transport, English, null, token);

#endif
    internal static async Task<byte[]> Approved(NativeExtensionTransport transport, DiscoverySource identity,
        string? status, CancellationToken token)
    {
        if (identity != English && identity != (English with { SourceId = "4505830566611664829" }))
            throw new InvalidDataException("Unexpected search source");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        using var broker = new DiscoveryRequestBroker(transport, identity, Origin, [Plan(status)], budget.Token);
        var bytes = await broker.ReadAsync(identity, 0);
        if (status == "ongoing") _ = StockSearchPage.BindEmpty(bytes);
        else Validate(bytes);
        return bytes;
    }

#if !STOCK_SEARCH_ONLY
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
        PageControls();
        const string empty = """{"result":"ok","response":"collection","limit":20,"offset":0,"total":0,"data":[]}""";
        static StockSearchPage Empty(string value) => StockSearchPage.BindEmpty(System.Text.Encoding.UTF8.GetBytes(value));
        var page = Empty(empty);
        if (page.Accept("\u0001empty\tfactory=62") is not { Items.Count: 0, HasNext: false })
            throw new Exception("Unexpected empty result");
        foreach (var text in new[] { "", "\u0001factory=62", "\u0001empty\tfactory=62x" })
        {
            try { page.Accept(text); }
            catch (InvalidDataException) { continue; }
            throw new Exception("Incomplete empty transcript");
        }
        foreach (var text in new[] { empty.Replace("ok", "error"), empty.Replace("[]", "[{}]"),
            empty.Replace("total\":0", "total\":1"), empty.Replace("offset\":0", "offset\":20"),
            empty.Replace("20", "20,\"limit\":20"), empty.PadRight(8193) })
        {
            try { Empty(text); }
            catch (Exception e) when (e is InvalidDataException or JsonException) { continue; }
            throw new Exception("Unbound empty result");
        }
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

    internal static void ProjectionControls()
    {
        using var emptyPacket = new MemoryStream();
        var empty = StockSearchPage.Project(
            """{"result":"ok","response":"collection","limit":20,"offset":0,"total":0,"data":[]}"""u8.ToArray(),
            1, emptyPacket, allowShort: true).Accept("\u0001empty\tfactory=62");
        if (empty.HasNext || empty.Items.Count != 0) throw new InvalidDataException();
        var expected = new HashSet<string>();
        for (int page = 1; page <= 2; page++)
        {
            var rows = Enumerable.Range((page - 1) * 20, 20).Select(i => new
            {
                type = "manga", id = Guid.NewGuid().ToString("D"),
                attributes = new
                {
                    title = new Dictionary<string, string> { [i % 5 == 0 ? "ja" : "en"] = $"本 {i}" },
                    status = "ongoing", contentRating = "safe", description = new { en = new string('x', 2400) }
                }
            }).ToArray();
            string json = JsonSerializer.Serialize(new { result = "ok", response = "collection", limit = 20,
                offset = (page - 1) * 20, total = 176, data = rows });
            using var output = new MemoryStream();
            var result = StockSearchPage.Project(System.Text.Encoding.UTF8.GetBytes(json), page, output);
            var transcript = "\u0001" + string.Concat(rows.Select(row => "/manga/" + row.id + "\t" +
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(row.attributes.title.Values.Single())) + "\t1\t")) + "factory=62";
            var accepted = result.Accept(transcript);
            if (output.Length > 16392 || !accepted.HasNext || accepted.Items.Count != 20 ||
                accepted.Items.Any(item => !expected.Add(item.RemoteId))) throw new InvalidDataException();
            foreach (var bad in new[] { json.Replace("safe", "unknown"), json.Replace(rows[0].id, rows[1].id),
                json.Replace("ongoing", "completed"), json.Replace("\"total\":176", "\"total\":19"),
                json.Replace("manga", "invalid"), json.PadRight(131073) })
            {
                using var rejected = new MemoryStream();
                try { StockSearchPage.Project(System.Text.Encoding.UTF8.GetBytes(bad), page, rejected); }
                catch (InvalidDataException) when (rejected.Length == 0) { continue; }
                throw new Exception("Invalid paging input reached worker");
            }
        }
        Console.WriteLine("40 ordered generated IDs, localized titles and paired frame guards passed.");
    }

    private static void PageControls()
    {
        const string id = "11111111-1111-4111-8111-111111111111";
        const string other = "22222222-2222-4222-8222-222222222222";
        const string first = """
            {"id":"11111111-1111-4111-8111-111111111111","type":"manga","attributes":{"title":{"en":"A"},"status":"ongoing","contentRating":"safe"}}
            """;
        string second = first.Replace(id, other).Replace("\"A\"", "\"B\"");
        string sample = "{\"result\":\"ok\",\"response\":\"collection\",\"limit\":20,\"offset\":0,\"total\":2,\"data\":["
            + first + "," + second + "]}";
        static StockSearchPage Bind(string text) => StockSearchPage.Bind(System.Text.Encoding.UTF8.GetBytes(text), 1, true);
        var page = Bind(sample);
        foreach (int length in new[] { 8193, 16352 })
        {
            byte[] input = System.Text.Encoding.UTF8.GetBytes(sample.PadRight(length));
            using var output = new MemoryStream();
            _ = StockSearchPage.WritePairedPreview(input, output);
            byte[] wire = output.ToArray();
            if (wire.Length != length + 40 ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(wire) != 8192 ||
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(wire.AsSpan(8196)) != length - 8160 ||
                !wire.AsSpan(4, 32).SequenceEqual(System.Security.Cryptography.SHA256.HashData(input)) ||
                !wire.AsSpan(36, 8160).SequenceEqual(input.AsSpan(0, 8160)) ||
                !wire.AsSpan(8200).SequenceEqual(input.AsSpan(8160)))
                throw new Exception("Page framing changed broker bytes");
        }
        foreach (var bad in new[] { sample.PadRight(8192), sample.PadRight(16353),
            sample.Replace("safe", "unknown").PadRight(9000) })
        {
            using var output = new MemoryStream();
            try { StockSearchPage.WritePairedPreview(System.Text.Encoding.UTF8.GetBytes(bad), output); }
            catch (InvalidDataException) when (output.Length == 0) { continue; }
            throw new Exception("Invalid page emitted to worker");
        }
        const string a = "/manga/" + id + "\tQQ==\t0\t";
        const string b = "/manga/" + other + "\tQg==\t0\t";
        const string valid = "\u0001" + a + b + "factory=62";
        string verbose = sample.Replace("\"title\":", "\"description\":{\"en\":\"" + new string('x', 16000) + "\"},\"title\":");
        using (var packet = new MemoryStream())
        {
            var bound = StockSearchPage.WriteSearchPage(System.Text.Encoding.UTF8.GetBytes(verbose.PadRight(131072)), packet);
            if (bound.Accept(valid).Items.Count != 2 || packet.Length is <= 8232 or > 16392)
                throw new Exception("Projected page changed result or exceeded frame cap");
        }
        foreach (var bad in new[] { verbose.PadRight(131073), verbose.Replace("safe", "unknown"),
            verbose.Replace(other, id), verbose.Replace("\"description\"", "\"unrelated\""),
            verbose.Replace("\"en\":\"xxx", "\"en\":null,\"extra\":\"xxx"),
            verbose.Replace("\"title\":", "\"description\":{},\"title\":") })
        {
            using var target = new MemoryStream();
            try { StockSearchPage.WriteSearchPage(System.Text.Encoding.UTF8.GetBytes(bad), target); }
            catch (Exception error) when ((error is JsonException or InvalidDataException) && target.Length == 0) { continue; }
            throw new Exception("Unsafe verbose response reached worker");
        }
        if (page.Accept(valid).Items.Count != 2) throw new Exception("Invalid search count");
        foreach (string bad in new[] { valid.Replace(a, ""), valid.Replace(a, a + b), valid.Replace(a + b, b + a),
            valid.Replace(b, a), valid.Replace("QQ==", "Qw=="), valid.Replace("\t0", "\t1"), valid[1..], valid + "x" })
        {
            try { page.Accept(bad); }
            catch (InvalidDataException) { continue; }
            throw new Exception("Accepted altered stock output");
        }
        foreach (string bad in new[] { sample.Replace(other, id), sample.Replace("safe", "unknown"),
            sample.Replace("ongoing", "completed"), sample.Replace("offset\":0", "offset\":20"),
            sample.Replace("total\":2", "total\":21"), sample.Replace("limit\":20", "limit\":1"),
            sample.Replace("\"A\"", "\"\\n\""), sample.Replace("\"en\":\"A\"", "\"en\":\"A\",\"en\":\"B\""),
            sample.PadRight(8193) })
        {
            try { Bind(bad); }
            catch (Exception e) when (e is InvalidDataException or JsonException) { continue; }
            throw new Exception("Accepted unbound search metadata");
        }
    }

#endif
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
