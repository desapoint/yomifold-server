namespace MangaOrganizer.Server;

internal sealed record DraftSourceRange(string FileId, string ContentId, string? Manifest, int? First, int? Last)
{
    public bool IsValid() => ReleaseLayout.IsId(FileId, 32) && ReleaseLayout.IsId(ContentId, 32) &&
        (Manifest is null || ReleaseLayout.IsId(Manifest, 64)) &&
        (First is null && Last is null || Manifest is not null && First is >= 0 && Last >= First);
}

internal sealed record ReleaseDraftRequest(ReleaseLayout Layout, DraftSourceRange[] Sources, string? Destination, bool Reviewed)
{
    public bool IsValid() => Layout?.IsValid() == true && Sources is { Length: > 0 and <= 50 } &&
        Sources.All(source => source?.IsValid() == true) &&
        (Destination is null || Layout.Items.Any(item => item.Id == Destination && item.Kind is "volume" or "chapter"));
}

internal sealed record DraftMappingIssue(string FileId, string Message, int? Page = null, bool CanReview = false);
internal sealed record ReleaseDraftResult(ReleaseLayout Layout, int Assigned, int Unresolved, IReadOnlyList<DraftMappingIssue> Issues);

internal sealed class ReleaseDraftMapping(ReleaseDraftRequest request)
{
    private readonly List<ReleaseLayoutItem> items = [.. request.Layout.Items];
    private readonly HashSet<PhysicalReleasePage> remaining = [];
    private readonly List<DraftMappingIssue> issues = [];
    private int assigned;

    public void Map(DraftSourceRange source, ReaderBook book, ChapterSpan[] spans, Dictionary<int, string> roles,
        Dictionary<string, string> titles)
    {
        var first = source.First ?? 0;
        var last = source.Last ?? book.Pages.Count - 1;
        var manifest = book.Manifest.Fingerprint;
        var knownPages = items.Where(item => item.Page?.ContentId == source.ContentId)
            .ToLookup(item => item.Page!.Index);
        for (var i = first; i <= last; i++)
            if (!knownPages[i].Any(item => item.Page!.Manifest == manifest))
                remaining.Add(new(source.ContentId, manifest, i));

        var destination = items.FirstOrDefault(item => item.Id == request.Destination);
        var volume = destination?.Kind == "volume" ? destination : items.FirstOrDefault(item => item.Id == destination?.ParentId);
        var selectedSpans = spans.Where(span => span.FirstPage >= first && span.LastPage <= last).ToArray();
        if (selectedSpans.Length == 0)
            issues.Add(new(source.FileId, "This selection contains no complete verified chapter range.", first));

        foreach (var span in selectedSpans)
        {
            var heading = span.Volume.Length == 0 ? $"Chapter {span.Chapter}" : $"Volume {span.Volume} · Chapter {span.Chapter}";
            var mismatch = volume is not null && !SameLabel(volume.Label, span.Volume) ||
                destination?.Kind == "chapter" && (!SameLabel(destination.Label, span.Chapter) ||
                    !SameLabel(volume?.Label ?? "", span.Volume));
            if (mismatch && (!request.Reviewed || destination?.Kind == "chapter" && selectedSpans.Length != 1))
            {
                issues.Add(new(source.FileId, $"{heading} conflicts with the selected destination.", span.FirstPage,
                    destination?.Kind != "chapter" || selectedSpans.Length == 1));
                continue;
            }

            var volumes = items.Where(item => item.Kind == "volume" && SameLabel(item.Label, span.Volume)).ToArray();
            var targetVolume = volume ?? volumes.FirstOrDefault();
            var chapters = items.Where(item => item.Kind == "chapter" && item.ParentId == targetVolume?.Id &&
                SameLabel(item.Label, span.Chapter)).ToArray();
            var chapter = destination?.Kind == "chapter" ? destination : chapters.FirstOrDefault();
            var count = span.LastPage - span.FirstPage + 1;
            if (volume is null && volumes.Length > 1 || destination?.Kind != "chapter" && chapters.Length > 1 ||
                chapter is not null && items.Any(item => item.ParentId == chapter.Id && !item.Extra &&
                    item.Page is { } page && (page.ContentId != source.ContentId || page.Manifest != manifest)))
            {
                issues.Add(new(source.FileId, $"{heading} has competing chapter assignments. Review its mapped pages before replacing them.", span.FirstPage));
                continue;
            }

            var indices = Enumerable.Range(span.FirstPage, count).ToArray();
            if (indices.Any(index => knownPages[index].Any(item => item.Extra || item.ParentId != chapter?.Id ||
                item.Page!.Manifest != manifest)))
            {
                issues.Add(new(source.FileId, $"Pages for {heading} already have a different assignment.", span.FirstPage));
                continue;
            }

            var unassigned = indices.Where(index => remaining.Contains(new(source.ContentId, manifest, index))).ToArray();
            var needsVolume = destination is null && targetVolume is null && span.Volume.Length != 0;
            if (items.Count + unassigned.Length + (needsVolume ? 1 : 0) + (chapter is null ? 1 : 0) > ReleaseLayout.MaxItems)
            {
                issues.Add(new(source.FileId, "This range would exceed the release layout item limit.", span.FirstPage));
                continue;
            }

            if (needsVolume)
            {
                targetVolume = new(NewId(), null, "volume", span.Volume, null);
                InsertNode(targetVolume);
            }
            if (chapter is null)
            {
                chapter = new(NewId(), targetVolume?.Id, "chapter", span.Chapter, titles.GetValueOrDefault(span.ChapterId));
                InsertNode(chapter);
            }
            var existingPages = knownPages.SelectMany(group => group).Where(item => item.ParentId == chapter.Id && !item.Extra)
                .OrderBy(item => item.Page!.Index).ToArray();
            var additions = new List<ReleaseLayoutItem>(unassigned.Length);
            foreach (var index in unassigned)
            {
                var page = new PhysicalReleasePage(source.ContentId, manifest, index);
                additions.Add(new(NewId(), chapter.Id, "page", null, null, page, Role: roles.GetValueOrDefault(index)));
                remaining.Remove(page);
                assigned++;
            }
            var cursor = 0;
            foreach (var next in existingPages)
            {
                var start = cursor;
                while (cursor < additions.Count && additions[cursor].Page!.Index < next.Page!.Index) cursor++;
                if (cursor > start) items.InsertRange(items.IndexOf(next), additions.GetRange(start, cursor - start));
            }
            if (cursor < additions.Count) items.AddRange(additions.Skip(cursor));
        }
    }

    public ReleaseDraftResult Result() => new(request.Layout with { Items = [.. items] }, assigned, remaining.Count, issues);

    private void InsertNode(ReleaseLayoutItem node)
    {
        var siblings = items.Where(item => item.ParentId == node.ParentId && item.Kind == node.Kind).ToArray();
        var alreadySorted = siblings.SequenceEqual(siblings.OrderBy(item => BookNumbers.SortKey(item.Label!), StringComparer.Ordinal));
        var next = alreadySorted ? siblings.FirstOrDefault(item =>
            StringComparer.Ordinal.Compare(BookNumbers.SortKey(item.Label!), BookNumbers.SortKey(node.Label!)) > 0) : null;
        if (next is null) items.Add(node);
        else items.Insert(items.IndexOf(next), node);
    }

    private static bool SameLabel(string? a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
        a is not null && b is not null && BookNumbers.IsNumber(a) && BookNumbers.IsNumber(b) && BookNumbers.SortKey(a) == BookNumbers.SortKey(b);

    private static string NewId() => Guid.NewGuid().ToString("N");
}
