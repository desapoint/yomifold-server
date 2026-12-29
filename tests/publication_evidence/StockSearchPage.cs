using System.Text;
using System.Text.Json;
using MangaOrganizer.Server;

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
        foreach (var item in items)
        {
            output.Append("/manga/").Append(item.RemoteId).Append('\t')
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(item.Title)))
                .Append(next ? "\t1\t" : "\t0\t");
        }
        transcript = output.Append("factory=62").ToString();
    }

    internal DiscoveryPage Accept(string result) => result == transcript ? page : throw new InvalidDataException();

    internal static StockSearchPage Bind(ReadOnlyMemory<byte> body, int number, bool ongoing)
    {
        if (body.Length is < 1 or > 8192 || number is < 1 or > 2) throw new InvalidDataException();
        using var data = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 24, AllowDuplicateProperties = false });
        var root = data.RootElement;
        int offset = (number - 1) * 20;
        int total = root.GetProperty("total").GetInt32();
        var rows = root.GetProperty("data");
        if (root.GetProperty("result").GetString() != "ok" || root.GetProperty("response").GetString() != "collection" ||
            root.GetProperty("limit").GetInt32() != 20 || root.GetProperty("offset").GetInt32() != offset ||
            total <= offset || total > 40 || rows.GetArrayLength() != Math.Min(total - offset, 20))
            throw new InvalidDataException("Unexpected stock page boundary");

        var seen = new HashSet<Guid>();
        var items = new List<DiscoveryItem>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = row.GetProperty("id").GetString();
            var attributes = row.GetProperty("attributes");
            string? title = attributes.GetProperty("title").GetProperty("en").GetString();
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
