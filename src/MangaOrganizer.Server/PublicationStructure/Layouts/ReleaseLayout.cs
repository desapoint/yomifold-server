using System.Text.Json.Serialization;

namespace MangaOrganizer.Server;

internal sealed record PhysicalReleasePage(string ContentId, string Manifest, int Index);

internal sealed record ReleaseLayoutItem(string Id, string? ParentId, string Kind, string? Label, string? Title,
    PhysicalReleasePage? Page = null, bool Extra = false, string? Role = null, bool Exclusive = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Open = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool FixedEnd = false);

internal sealed record ReleaseLayout(string Name, string? Language, string? Publisher, string? Description, ReleaseLayoutItem[] Items,
    string? Edition = null, string? Group = null, PhysicalReleasePage? Cover = null,
    ReleaseChapterPortion[]? Correspondence = null, string? Color = null, string? Censorship = null, string? SourceType = null)
{
    public const int MaxItems = 16_000;
    public const string OtherPages = "other-pages";
    public const string CoverPages = "cover";

    public bool IsValid()
    {
        if (!ValidText(Name, 160) || string.IsNullOrWhiteSpace(Name) || !ValidText(Language, 35) ||
            !ValidText(Publisher, 160) || !ValidText(Description, 8_000, multiline: true) ||
            !ValidText(Edition, 120) || !ValidText(Group, 120) || Cover is not null && !ValidPage(Cover) ||
            !ReleaseTags.ValidColor(Color) || !ReleaseTags.ValidCensorship(Censorship) || !ReleaseTags.ValidSourceType(SourceType) ||
            Items is null || Items.Length > MaxItems)
            return false;

        var byId = new Dictionary<string, ReleaseLayoutItem>(StringComparer.Ordinal);
        var physicalPages = new HashSet<PhysicalReleasePage>();
        foreach (var item in Items)
        {
            if (item is null || !IsId(item.Id, 32) || !byId.TryAdd(item.Id, item) ||
                (item.Open || item.FixedEnd) && item.Kind != "chapter" || item.Open && item.FixedEnd) return false;
            switch (item.Kind)
            {
                case "volume" when !item.Extra && !item.Exclusive && item.Role is null && item.ParentId is null &&
                    item.Page is null && item.Label is { } volume && BookNumbers.IsNumber(volume):
                case "chapter" when !item.Extra && item.Role is null && item.Page is null && item.Label is { } chapter && BookNumbers.IsChapter(chapter):
                    if (!ValidText(item.Title, 200)) return false;
                    break;
                case "page" when !item.Exclusive && item.Label is null && item.Title is null && item.Page is { } page:
                    if (!ValidPage(page) || !physicalPages.Add(page)) return false;
                    if (item.Role is not (null or "front-cover" or "back-cover" or "contents" or "credits" or "story")) return false;
                    break;
                default:
                    return false;
            }
        }

        if (Items.Any(item => item.ParentId is not null && (!byId.TryGetValue(item.ParentId, out var parent) ||
            parent.Kind != "volume" && (parent.Kind != "chapter" || item.Kind != "page")))) return false;

        var reviews = new HashSet<string>(StringComparer.Ordinal);
        var occurrences = new HashSet<string>(StringComparer.Ordinal);
        foreach (var portion in Correspondence ?? [])
        {
            if (portion?.IsValid() != true || !reviews.Add(portion.Id) || !byId.TryGetValue(portion.Node, out var chapter) ||
                chapter.Kind != "chapter" || chapter.Exclusive || !portion.Occurrences.All(occurrences.Add) ||
                occurrences.Count > MaxItems) return false;
        }
        return true;
    }

    public IEnumerable<ReleasePageSequence> PageSequences()
    {
        var children = Items.ToLookup(item => item.ParentId, StringComparer.Ordinal);
        var sequences = new Dictionary<(string Node, bool Extra), List<ReleaseSequencePage>>();
        var ancestors = new List<string> { "" };

        void Append(string node, bool extra, ReleaseSequencePage page)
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
                    var occurrence = new ReleaseSequencePage(page.ContentId, page.Manifest, page.Index, item.Id);
                    if (item.Extra) Append(node, true, occurrence);
                    else
                    {
                        foreach (var ancestor in ancestors) Append(ancestor, false, occurrence);
                        if (!chapter) Append(OtherPages, false, occurrence);
                    }
                }
                else
                {
                    if (!item.Open) ancestors.Add(item.Id);
                    Visit(item.Id, item.Kind == "chapter" && !item.Open);
                    if (!item.Open) ancestors.RemoveAt(ancestors.Count - 1);
                }
            }
        }

        Visit("", chapter: false);
        if (Cover is { } cover) Append(CoverPages, false, new(cover.ContentId, cover.Manifest, cover.Index, null));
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
internal sealed record ReleaseSourceAssignment(string ReleaseId, string Id, string? ParentId, bool Extra, string Manifest, int Index);
internal sealed record ReleaseLayoutSummary(string Id, long Revision, bool IsDefault, string Name, string? Language,
    int Chapters, int Pages);

internal sealed record ReleasePageSequence(string Node, bool Extra, IReadOnlyList<ReleaseSequencePage> Pages);
internal sealed record ReleaseSequencePage(string ContentId, string Manifest, int Index, string? Occurrence);
