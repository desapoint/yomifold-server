using System.Text;

namespace MangaOrganizer.Server;

internal sealed partial class InstalledSourceWorker
{
    internal static bool ValidOwnerTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) && title.Length <= 256 && title == title.Trim() &&
        !title.Any(char.IsControl) && Encoding.UTF8.GetByteCount(title) <= 256;

    internal static Uri OwnerTarget(DiscoveryQuery query)
    {
        if (query.Mode != DiscoveryMode.Search || query.Page is not (1 or 2) ||
            !ValidOwnerTitle(query.Text) || query.Filters?.Count != 1 ||
            query.Filters.GetValueOrDefault("status") != "ongoing") throw new InvalidDataException();
        return new Uri("https://api.mangadex.org/manga?limit=20&offset=" + (query.Page == 1 ? "0" : "20") +
            "&includes%5B%5D=cover_art&title=" + Uri.EscapeDataString(query.Text) +
            "&contentRating%5B%5D=safe&status%5B%5D=ongoing&order%5BlatestUploadedChapter%5D=asc" +
            "&includedTagsMode=AND&excludedTagsMode=OR");
    }

    private Task<DiscoveryPage> OwnerSearchAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
    {
        var target = OwnerTarget(query);
#if !STOCK_GENERATED_SEARCH
        if (FactoryLanguage(source) != "en") throw new InvalidDataException();
#endif
#if STOCK_PAGING_AUDIT
        if (query.Text != "School" || target.AbsoluteUri != FactoryMetadataSmoke.PagingPlan(query.Page).AbsoluteUri)
            throw new InvalidDataException();
#endif
        return RunFactorySearch(source, query, target, true, async ct =>
        {
#if STOCK_GENERATED_SEARCH
            // Generated builds cannot reach the live transport.
            var language = FactoryLanguage(source);
            var bytes = await Fixture(query.Page == 1
                ? language == "en" ? "factory-preview-full.bin" : "factory-preview-verbose.bin"
                : $"factory-{language}-3.bin", ct);
            var body = query.Page == 1 ? bytes : bytes[4..];
#else
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            using var broker = new DiscoveryRequestBroker(transport, source,
                new Uri("https://api.mangadex.org/"), [target], budget.Token);
            var body = await broker.ReadAsync(source, 0);
#endif
            using var packet = new MemoryStream();
#if STOCK_PAGING_AUDIT
            FactoryMetadataSmoke.Audit(body, query.Page);
            var page = StockSearchPage.Project(body, query.Page, packet);
#else
            var page = StockSearchPage.Project(body, query.Page, packet, allowShort: true);
#endif
            return (packet.ToArray(), page);
        }, token);
    }
}
