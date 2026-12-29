using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record SourceRelease(string Id, int Revision, string? Number, string? Volume, string Language,
    string? Title, int Pages)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EpisodePath { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LayoutDigest { get; init; }
}
internal sealed record SourceFeed(SourceRelease[] Releases, bool Partial);
internal interface IChapterFeed
{
    Task<SourceFeed> ReadAsync(DiscoverySource source, Guid series, CancellationToken token);
}

internal sealed partial class MangaDexDiscovery
{
    private const int Batch = 50;
    internal static Uri ChapterUrl(DiscoverySource source, Guid series, int slot)
    {
        var lang = Language(source) ?? throw new InvalidOperationException();
        if (series == Guid.Empty || slot is < 0 or > 3) throw new ArgumentException();
        string path = $"manga/{series:D}/feed?limit={Batch}&offset={slot * Batch}" +
            "&order%5BpublishAt%5D=desc&contentRating%5B%5D=safe&includeExternalUrl=0";
        if (lang != "all") path += "&translatedLanguage%5B%5D=" + lang;
        return new Uri(Origin, path);
    }

    public async Task<SourceFeed> ReadAsync(DiscoverySource source, Guid series, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        var plan = Enumerable.Range(0, 4).Select(i => ChapterUrl(source, series, i)).ToArray();
        using var broker = new DiscoveryRequestBroker(transport, source, Origin, plan, ct);
        var releases = new Dictionary<string, SourceRelease>();
        for (int slot = 0; slot < plan.Length; slot++)
        {
            await gate.WaitAsync(ct);
            byte[] bytes;
            try
            {
                long delay = nextRequest - Environment.TickCount64;
                if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), ct);
                nextRequest = Environment.TickCount64 + 400;
                bytes = await broker.ReadAsync(source, slot);
            }
            finally { gate.Release(); }
            var page = ChapterPage(bytes, source, series, slot);
            foreach (var item in page.Releases)
                if (!releases.TryAdd(item.Id, item)) throw new InvalidDataException("Feed changed during refresh.");
            if (!page.Partial) return new(releases.Values.ToArray(), false);
        }
        return new(releases.Values.ToArray(), true);
    }

    internal static SourceFeed ChapterPage(byte[] body, DiscoverySource source, Guid series, int slot)
    {
        var language = Language(source) ?? throw new InvalidOperationException();
        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 24 });
        var root = json.RootElement;
        var data = root.GetProperty("data");
        int count = data.GetArrayLength(), total = root.GetProperty("total").GetInt32();
        if (root.GetProperty("result").GetString() != "ok" || count > Batch || total < 0 ||
            root.GetProperty("offset").GetInt32() != slot * Batch ||
            count != Math.Min(Batch, Math.Max(0, total - slot * Batch))) throw new InvalidDataException();
        List<SourceRelease> releases = [];
        foreach (var row in data.EnumerateArray())
        {
            if (row.GetProperty("type").GetString() != "chapter" ||
                !row.GetProperty("id").TryGetGuid(out var id) || id == Guid.Empty ||
                row.GetProperty("relationships").EnumerateArray().Single(x =>
                    x.GetProperty("type").GetString() == "manga").GetProperty("id").GetGuid() != series)
                throw new InvalidDataException();
            var a = row.GetProperty("attributes");
            string? Field(string name, int limit)
            {
                var value = a.GetProperty(name).GetString();
                if (value?.Length > limit || value?.Any(char.IsControl) == true) throw new InvalidDataException();
                return value;
            }
            if (a.GetProperty("externalUrl").ValueKind != JsonValueKind.Null) continue;
            string lang = Field("translatedLanguage", 32) ?? throw new InvalidDataException();
            int revision = a.GetProperty("version").GetInt32(), pages = a.GetProperty("pages").GetInt32();
            if (revision < 1 || string.IsNullOrWhiteSpace(lang) || (language != "all" && lang != language))
                throw new InvalidDataException();
            if (pages < 1) continue;
            releases.Add(new(id.ToString("D"), revision, Field("chapter", 100), Field("volume", 100),
                lang, Field("title", 512), pages));
        }
        return new(releases.ToArray(), slot * Batch + count < total);
    }
}
