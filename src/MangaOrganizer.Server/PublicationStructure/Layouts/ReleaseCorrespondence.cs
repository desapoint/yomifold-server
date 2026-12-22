using System.Security.Cryptography;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record ReleaseChapterPortion(string Id, string Node, string ChapterId, string ContentId,
    string Manifest, int SpanFirst, int SpanLast, int First, int Last, string[] Occurrences, string? Binding = null)
{
    public bool IsValid() =>
        ReleaseLayout.IsId(Id, 32) && ReleaseLayout.IsId(Node, 32) && ReleaseLayout.IsId(ChapterId, 32) &&
        ReleaseLayout.IsId(ContentId, 32) && ReleaseLayout.IsId(Manifest, 64) &&
        SpanFirst >= 0 && First >= SpanFirst && Last >= First && SpanLast >= Last &&
        Occurrences is { Length: > 0 and <= ReleaseLayout.MaxItems } &&
        Occurrences.All(id => ReleaseLayout.IsId(id, 32)) &&
        (Binding is null || ReleaseLayout.IsId(Binding, 64));

    public bool Matches(ChapterSpan span) =>
        ChapterId == span.ChapterId && SpanFirst == span.FirstPage && SpanLast == span.LastPage;

    public bool SameReview(ReleaseChapterPortion previous) =>
        this with { Occurrences = previous.Occurrences, Binding = previous.Binding } == previous &&
        Occurrences.SequenceEqual(previous.Occurrences);
}

internal sealed class ReleaseChapterPages
{
    private readonly ILookup<string?, ReleaseLayoutItem> chapters;
    private readonly Dictionary<string, int> offsets;

    public ReleaseChapterPages(ReleaseLayout layout, string? node = null)
    {
        chapters = layout.Items.Where(item => item.Page is not null && !item.Extra && (node is null || item.ParentId == node))
            .ToLookup(item => item.ParentId, StringComparer.Ordinal);
        offsets = chapters.SelectMany(items => items.Select((item, index) => (item.Id, Index: index)))
            .ToDictionary(item => item.Id, item => item.Index, StringComparer.Ordinal);
    }

    public IEnumerable<ReleaseLayoutItem> In(string? node) => chapters[node];

    public string? Bind(ReleaseChapterPortion portion)
    {
        if (!offsets.TryGetValue(portion.Occurrences[0], out var first)) return null;
        var pages = chapters[portion.Node].Skip(first).Take(portion.Occurrences.Length).ToArray();
        if (!pages.Select(item => item.Id).SequenceEqual(portion.Occurrences)) return null;
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(pages.Select(item => item.Page))));
    }
}

internal sealed record ReleasePortionEvidence(string ChapterId, string ContentId, string Manifest,
    int SpanFirst, int SpanLast, int First, int Last);
internal sealed record ReleasePortionReview(string Id, bool Verified, string? Reason, string? Chapter, string? Volume,
    string Node, ReleasePortionEvidence? Evidence);
internal sealed record ReleaseChapterOverview(string Id, string Availability, int Pages, int UnresolvedPages, bool Exclusive,
    string Label, string? Title, string? Volume);
internal sealed record ReleaseOverview(long Revision, int Volumes, int Chapters, int NormalPages, int Extras, int AvailablePages, int UnassignedPages,
    int CanonicalChapters, int CoveredCanonicalChapters, int PartialCanonicalChapters,
    ReleaseChapterOverview[] ChapterDetails, ReleasePortionReview[] Correspondence,
    int Sources, int UnavailableSources, int UnknownSourcePageCounts);
