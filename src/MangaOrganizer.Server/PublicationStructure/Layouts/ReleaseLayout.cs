namespace MangaOrganizer.Server;

internal sealed record PhysicalReleasePage(string ContentId, string Manifest, int Index);

internal sealed record ReleaseLayoutItem(string Id, string? ParentId, string Kind, string? Label, string? Title,
    PhysicalReleasePage? Page = null, bool Extra = false);

internal sealed record ReleaseLayout(string Name, string? Language, string? Publisher, string? Description, ReleaseLayoutItem[] Items,
    string? Edition = null, string? Group = null, PhysicalReleasePage? Cover = null)
{
    public const int MaxItems = 16_000;
    public const string OtherPages = "other-pages";
    public const string CoverPages = "cover";

    public bool IsValid()
    {
        if (!ValidText(Name, 160) || string.IsNullOrWhiteSpace(Name) || !ValidText(Language, 35) ||
            !ValidText(Publisher, 160) || !ValidText(Description, 8_000, multiline: true) ||
            !ValidText(Edition, 120) || !ValidText(Group, 120) || Cover is not null && !ValidPage(Cover) ||
            Items is null || Items.Length > MaxItems)
            return false;

        var byId = new Dictionary<string, ReleaseLayoutItem>(StringComparer.Ordinal);
        var physicalPages = new HashSet<PhysicalReleasePage>();
        foreach (var item in Items)
        {
            if (item is null || !IsId(item.Id, 32) || !byId.TryAdd(item.Id, item)) return false;
            switch (item.Kind)
            {
                case "volume" when !item.Extra && item.ParentId is null && item.Page is null && item.Label is { } volume && BookNumbers.IsNumber(volume):
                case "chapter" when !item.Extra && item.Page is null && item.Label is { } chapter && BookNumbers.IsChapter(chapter):
                    if (!ValidText(item.Title, 200)) return false;
                    break;
                case "page" when item.Label is null && item.Title is null && item.Page is { } page:
                    if (!ValidPage(page) || !physicalPages.Add(page)) return false;
                    break;
                default:
                    return false;
            }
        }

        return Items.All(item => item.ParentId is null || byId.TryGetValue(item.ParentId, out var parent) &&
            (parent.Kind == "volume" || parent.Kind == "chapter" && item.Kind == "page"));
    }

    public IEnumerable<ReleasePageSequence> PageSequences()
    {
        var children = Items.ToLookup(item => item.ParentId, StringComparer.Ordinal);
        var sequences = new Dictionary<(string Node, bool Extra), List<PhysicalReleasePage>>();
        var ancestors = new List<string> { "" };

        void Append(string node, bool extra, PhysicalReleasePage page)
        {
            if (!sequences.TryGetValue((node, extra), out var pages)) sequences.Add((node, extra), pages = []);
            pages.Add(page);
        }

        void Visit(string node, bool chapter)
        {
            foreach (var item in children[node.Length == 0 ? null : node])
            {
                if (item.Page is { } page)
                {
                    if (item.Extra) Append(node, true, page);
                    else
                    {
                        foreach (var ancestor in ancestors) Append(ancestor, false, page);
                        if (!chapter) Append(OtherPages, false, page);
                    }
                }
                else
                {
                    ancestors.Add(item.Id);
                    Visit(item.Id, item.Kind == "chapter");
                    ancestors.RemoveAt(ancestors.Count - 1);
                }
            }
        }

        Visit("", chapter: false);
        if (Cover is { } cover) Append(CoverPages, false, cover);
        return sequences.Select(entry => new ReleasePageSequence(entry.Key.Node, entry.Key.Extra, entry.Value));
    }

    public IEnumerable<PhysicalReleasePage> ReferencedPages()
    {
        if (Cover is { } cover) yield return cover;
        foreach (var item in Items)
            if (item.Page is { } page) yield return page;
    }

    private static bool ValidPage(PhysicalReleasePage page) =>
        page.Index >= 0 && IsId(page.ContentId, 32) && IsId(page.Manifest, 64);

    internal static bool IsId(string? value, int length) =>
        value?.Length == length && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    private static bool ValidText(string? value, int limit, bool multiline = false) =>
        value is null || value.Length <= limit && value.All(c => !char.IsControl(c) || multiline && c is '\r' or '\n' or '\t');
}

internal sealed record ReleaseLayoutEdition(string Id, long Revision, bool IsDefault, ReleaseLayout Layout,
    DefaultLayoutSources? DefaultSources = null);
internal sealed record DefaultLayoutSources(int Mapped, int Alternatives, int Unavailable, int BeyondLayoutLimit);
internal sealed record ReleaseLayoutRevision(long Revision, DateTimeOffset SavedAt);
internal sealed record ReleaseLayoutSummary(string Id, long Revision, bool IsDefault, string Name, string? Language,
    int Chapters, int Pages);

internal sealed record ReleasePageSequence(string Node, bool Extra, IReadOnlyList<PhysicalReleasePage> Pages);
