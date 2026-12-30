using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace MangaOrganizer.Server;

// Validate the host response before dispatch. Compare the complete child transcript
// with that immutable page before returning any result to the shared browser.
internal sealed class StockSearchPage
{
    private readonly DiscoveryPage page;
    private readonly string transcript;

    private StockSearchPage(List<DiscoveryItem> items, bool next)
    {
        page = new(items.AsReadOnly(), next);
        var output = new StringBuilder("\u0001");
        if (items.Count == 0) output.Append("empty\t");
        foreach (var item in items)
        {
            output.Append("/manga/").Append(item.RemoteId).Append('\t')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(item.Title)))
                .Append(next ? "\t1\t" : "\t0\t");
        }
        transcript = output.Append("factory=62").ToString();
    }

    internal DiscoveryPage Accept(string result) => result == transcript ? page : throw new InvalidDataException();

    internal static StockSearchPage BindEmpty(ReadOnlyMemory<byte> body)
    {
        if (body.Length is < 1 or > 8192) throw new InvalidDataException();
        using var data = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false });
        var root = data.RootElement;
        if (root.GetProperty("result").GetString() != "ok" || root.GetProperty("response").GetString() != "collection" ||
            root.GetProperty("limit").GetInt32() != 20 || root.GetProperty("offset").GetInt32() != 0 ||
            root.GetProperty("total").GetInt32() != 0 || root.GetProperty("data").GetArrayLength() != 0)
            throw new InvalidDataException("Unexpected empty search response");
        return new([], false);
    }

    internal static StockSearchPage Bind(ReadOnlyMemory<byte> body, int number, bool ongoing)
    {
        if (body.Length is < 1 or > 8192) throw new InvalidDataException();
        return Validate(body, number, ongoing);
    }

    // Search only. Keep the original transcript authoritative. Never remove rows,
    // names, tags, relationships or pagination fields to satisfy the wire budget.
    internal static StockSearchPage WriteSearchPage(ReadOnlyMemory<byte> body, Stream output)
    {
        if (body.Length <= 16352) return WritePairedPreview(body.Span, output);
        if (body.Length > 128 * 1024) throw new InvalidDataException();
        var original = Validate(body, 1, true);
        var root = System.Text.Json.Nodes.JsonNode.Parse(body.Span, documentOptions:
            new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false })!;
        foreach (var row in root["data"]!.AsArray())
        {
            var attributes = row!["attributes"]!.AsObject();
            if (!attributes.TryGetPropertyValue("description", out var summary)) continue;
            if (summary is not System.Text.Json.Nodes.JsonObject languages ||
                languages.Any(pair => pair.Value?.GetValueKind() != JsonValueKind.String))
                throw new InvalidDataException();
            attributes["description"] = new System.Text.Json.Nodes.JsonObject();
        }
        using var compact = new MemoryStream();
        using (var writer = new Utf8JsonWriter(compact)) root.WriteTo(writer);
        if (compact.Length > 16352) throw new InvalidDataException();
        // Paired framing is selected before dispatch. JSON whitespace keeps
        // small projected pages on the same framing without adding records.
        while (compact.Length <= 8192) compact.WriteByte(32);
        using var packet = new MemoryStream();
        var reduced = WritePairedPreview(compact.ToArray(), packet);
        original.Accept(reduced.transcript);
        packet.WriteTo(output);
        return original;
    }

    internal static StockSearchPage WritePairedPreview(ReadOnlySpan<byte> body, Stream output)
    {
        const int limit = 8192;
        const int split = limit - SHA256.HashSizeInBytes;
        if (body.Length <= limit || body.Length > split + limit) throw new InvalidDataException();
        byte[] payload = body.ToArray();
        var page = Validate(payload, 1, true);
        WriteFrames(payload, output);
        return page;
    }

    private static void WriteFrames(byte[] payload, Stream output)
    {
        const int limit = 8192, split = limit - SHA256.HashSizeInBytes;
        if (payload.Length <= limit || payload.Length > split + limit) throw new InvalidDataException();
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, limit);
        output.Write(size);
        output.Write(SHA256.HashData(payload));
        output.Write(payload.AsSpan(0, split));
        BinaryPrimitives.WriteInt32BigEndian(size, payload.Length - split);
        output.Write(size);
        output.Write(payload.AsSpan(split));
    }

    // Only the two explicitly approved search offsets. No detail, artwork or link data.
    internal static StockSearchPage Project(ReadOnlyMemory<byte> body, int number, Stream output, bool allowShort = false)
    {
        if (body.Length is < 1 or > 131072) throw new InvalidDataException();
        var original = Validate(body, number, true, true, allowShort);
        var root = System.Text.Json.Nodes.JsonNode.Parse(body.Span, documentOptions:
            new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false })!;
        var rows = root["data"]!.AsArray();
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index]!;
            var attributes = row["attributes"]!;
            // Keep the original primary title map. The signed parser chooses the title.
            foreach (var field in new[] { "description", "links" })
                attributes[field] = new System.Text.Json.Nodes.JsonObject();
            foreach (var field in new[] { "tags", "altTitles", "availableTranslatedLanguages" })
                attributes[field] = new System.Text.Json.Nodes.JsonArray();
            row["relationships"] = new System.Text.Json.Nodes.JsonArray();
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(root, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        if (bytes.Length > 16352) throw new InvalidDataException("Search projection exceeds paired budget");
        original.Accept(Validate(bytes, number, true, true, allowShort).transcript);
        if (bytes.Length <= 8192)
        {
            int end = bytes.Length;
            Array.Resize(ref bytes, 8193);
            bytes.AsSpan(end).Fill(32);
        }
        WriteFrames(bytes, output);
        return original;
    }

    private static string PrimaryTitle(JsonElement titles)
    {
        // Prefer English, otherwise the first populated primary localization in source order.
        string? first = null, english = null;
        foreach (var property in titles.EnumerateObject())
        {
            var text = property.Value.GetString();
            if (string.IsNullOrWhiteSpace(text)) continue;
            first ??= text;
            if (property.NameEquals("en")) english = text;
        }
        return english ?? first ?? throw new InvalidDataException("Missing primary title");
    }

    private static StockSearchPage Validate(ReadOnlyMemory<byte> body, int number, bool ongoing, bool paging = false, bool allowShort = false)
    {
        if (number is < 1 or > 2) throw new InvalidDataException();
        using var data = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false });
        var root = data.RootElement;
        int offset = (number - 1) * 20;
        int total = root.GetProperty("total").GetInt32();
        var rows = root.GetProperty("data");
        if (root.GetProperty("result").GetString() != "ok" || root.GetProperty("response").GetString() != "collection" ||
            root.GetProperty("limit").GetInt32() != 20 || root.GetProperty("offset").GetInt32() != offset ||
            (total <= offset && !(allowShort && total == 0 && offset == 0)) ||
            (paging ? !allowShort && total <= 20 : total > 40) || rows.GetArrayLength() != Math.Min(total - offset, 20))
            throw new InvalidDataException("Unexpected stock page boundary");

        var seen = new HashSet<Guid>();
        var items = new List<DiscoveryItem>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = row.GetProperty("id").GetString();
            var attributes = row.GetProperty("attributes");
            var primary = attributes.GetProperty("title");
            string? title = paging ? PrimaryTitle(primary) : primary.GetProperty("en").GetString();
            if (row.GetProperty("type").GetString() != "manga" ||
                !Guid.TryParseExact(id, "D", out var key) || key == Guid.Empty || id != key.ToString("D") || !seen.Add(key) ||
                attributes.GetProperty("contentRating").GetString() != "safe" ||
                (ongoing && attributes.GetProperty("status").GetString() != "ongoing") ||
                string.IsNullOrWhiteSpace(title) || title.Any(char.IsControl) || Encoding.UTF8.GetByteCount(title) > 384)
                throw new InvalidDataException("Unexpected stock search item");
            items.Add(new(id, title));
        }
        return new(items, total > offset + items.Count);
    }
}

// A worker command identifies an operation, never an origin or a permission to fetch.
internal static class StockSearchCommand
{
    internal static void Write(Stream destination, DiscoveryQuery query, bool uploadedAscending, bool paired)
    {
        if (query.Mode != DiscoveryMode.Search || query.Page is < 1 or > 2 ||
            query.Text.Length is < 1 or > 256 || query.Text.Trim() != query.Text || query.Text.Any(char.IsControl) ||
            query.Filters?.Keys.Any(k => k != "status") == true)
            throw new InvalidDataException("Unsupported search parameters");
        byte status = query.Filters?.GetValueOrDefault("status") switch
        {
            null => 0, "ongoing" => 1, "completed" => 2, _ => throw new InvalidDataException("Unsupported status")
        };
        var title = new UTF8Encoding(false, true).GetBytes(query.Text);
        if (title.Length > 256) throw new InvalidDataException("Search title exceeds worker budget");
        Span<byte> header = stackalloc byte[7] { 1, (byte)query.Page, status, (byte)(uploadedAscending ? 1 : 0),
            (byte)(paired ? 1 : 0), 0, 0 };
        BinaryPrimitives.WriteUInt16BigEndian(header[5..], (ushort)title.Length);
        destination.Write(header);
        destination.Write(title);
    }
}
