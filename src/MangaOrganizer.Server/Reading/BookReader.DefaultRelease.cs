using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MangaOrganizer.Server;

internal sealed partial class BookReader
{
    public ReleaseLayoutEdition PreviewDefaultRelease(Guid root, string series, ReleaseLayoutEdition edition, CancellationToken cancellationToken, bool indexedOnly = false)
    {
        var files = DefaultReleaseFiles(root, series, edition.Id, cancellationToken);
        var items = new List<ReleaseLayoutItem>();
        var portions = new List<ReleaseChapterPortion>();
        var volumeNodes = new Dictionary<string, string>(StringComparer.Ordinal);
        var coveredChapters = new HashSet<(string Volume, string Chapter)>();
        var chapterIds = new HashSet<string>(StringComparer.Ordinal);
        var wholeUnmappedVolumes = new HashSet<string>(StringComparer.Ordinal);
        var mapped = new List<string>();
        string? openingVolumeContent = null;
        IReadOnlyList<ContinuityAsset>? indexedAssets = null;
        var alternatives = 0;
        var unavailable = 0;
        var beyondLayoutLimit = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = file.ContentId!;
            var coverage = file.Coverage;
            var volume = DefaultVolume(file);
            var scope = volume ?? "";
            var claims = (coverage?.Chapters ?? []).Select(chapter => (scope, BookNumbers.ChapterLabel(chapter))).ToArray();
            var wholeVolume = coverage?.WholeVolume == true;
            if (wholeUnmappedVolumes.Contains(scope) || claims.Any(coveredChapters.Contains) ||
                wholeVolume && claims.Length == 0 && coveredChapters.Any(chapter => chapter.Volume == scope))
            {
                alternatives++;
                continue;
            }

            var book = ReadIndexedBook(content, file.Id, root) ?? (indexedOnly ? null : Open(content, cancellationToken, file.Id, root, series, root));
            if (book?.Source.FileId != file.Id)
            {
                unavailable++;
                continue;
            }

            indexedAssets ??= store.ReadContinuityAssets(book.Source, Guid.Empty);
            var spans = ReadLayoutSourceSpans(book, content, cancellationToken, indexedAssets)
                .Where(span => (volume is null || span.Volume == scope) && span.FirstPage >= 0 && span.LastPage >= span.FirstPage &&
                    span.LastPage < book.Pages.Count).ToArray();
            if (spans.Any(span => chapterIds.Contains(span.ChapterId) ||
                coveredChapters.Contains((scope, BookNumbers.ChapterLabel(span.Chapter)))))
            {
                alternatives++;
                continue;
            }

            var createVolume = volume is not null && !volumeNodes.ContainsKey(volume);
            if (items.Count + book.Pages.Count + spans.Length + (createVolume ? 1 : 0) > ReleaseLayout.MaxItems)
            {
                beyondLayoutLimit++;
                continue;
            }

            string? volumeId = null;
            if (volume is not null && !volumeNodes.TryGetValue(volume, out volumeId))
            {
                volumeId = LayoutId(edition.Id, "volume", volume);
                volumeNodes.Add(volume, volumeId);
                items.Add(new(volumeId, null, "volume", volume, null));
            }

            var range = 0;
            var roles = ReadLayoutSourceRoles(book, content);
            string? chapterId = null;
            for (var index = 0; index < book.Pages.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (range < spans.Length && index == spans[range].FirstPage)
                {
                    var span = spans[range];
                    chapterId = LayoutId(edition.Id, "chapter", span.ChapterId);
                    items.Add(new(chapterId, volumeId, "chapter", span.Chapter, null));
                    var occurrences = Enumerable.Range(span.FirstPage, span.LastPage - span.FirstPage + 1)
                        .Select(page => LayoutId(edition.Id, content, page.ToString(CultureInfo.InvariantCulture))).ToArray();
                    portions.Add(new(LayoutId(edition.Id, "portion", span.ChapterId), chapterId, span.ChapterId, content,
                        book.Manifest.Fingerprint, span.FirstPage, span.LastPage, span.FirstPage, span.LastPage, occurrences));
                    chapterIds.Add(span.ChapterId);
                    coveredChapters.Add((scope, BookNumbers.ChapterLabel(span.Chapter)));
                }
                var page = new PhysicalReleasePage(content, book.Manifest.Fingerprint, index);
                items.Add(new(LayoutId(edition.Id, content, index.ToString(CultureInfo.InvariantCulture)),
                    chapterId ?? volumeId, "page", null, null, page, Role: roles.GetValueOrDefault(index)));
                if (range < spans.Length && index == spans[range].LastPage)
                {
                    chapterId = null;
                    range++;
                }
            }
            if (wholeVolume && spans.Length == 0 && claims.Length == 0) wholeUnmappedVolumes.Add(scope);
            coveredChapters.UnionWith(claims);
            if (volume == "1" && createVolume && file.Chapter is null && spans.Length == 0)
                openingVolumeContent = content;
            mapped.Add(content);
        }

        var tags = store.ReadPublishedLayoutTags(mapped);
        var projected = edition.Layout with
        {
            Items = [.. items],
            Language = SharedReleaseTag(tags, mapped.Count, tag => tag.Language),
            Edition = SharedReleaseTag(tags, mapped.Count, tag => tag.Edition),
            Group = SharedReleaseTag(tags, mapped.Count, tag => tag.Group),
        };
        projected = SeedSimpleReview(root, series, edition.Id, projected with { Correspondence = [.. portions] }, cancellationToken, indexedOnly);
        if (openingVolumeContent is not null && volumeNodes.TryGetValue("1", out var openingVolume))
            projected = SeedOpeningChapter(root, series, edition.Id, projected, openingVolume, openingVolumeContent);
        var chapterPages = new ReleaseChapterPages(projected);
        return edition with
        {
            Layout = projected with { Correspondence = projected.Correspondence?.Select(portion => portion with { Binding = chapterPages.Bind(portion) }).ToArray() },
            DefaultSources = new(mapped.Count, alternatives, unavailable, beyondLayoutLimit),
        };
    }

    private ReleaseLayout SeedOpeningChapter(Guid root, string series, string release, ReleaseLayout layout, string volume, string content)
    {
        if (layout.Items.Length == ReleaseLayout.MaxItems || layout.Items.Any(item => item.Kind == "chapter" && item.ParentId == volume))
            return layout;
        var first = Array.FindIndex(layout.Items, item => item.ParentId == volume && !item.Extra && item.Page is { Index: 0 } page &&
            page.ContentId == content);
        if (first < 0) return layout;
        var page = layout.Items[first];
        var review = store.ReadSeriesPageReviewSnapshots(root, series).GetValueOrDefault(content);
        if (review?.Manifest == page.Page!.Manifest && review.Marks.Any(mark => mark.Chapter is not null || mark.Index == 0 && mark.SkippedStart))
            return layout;
        var id = LayoutId(release, "opening-chapter", content);
        return layout with
        {
            Items = [.. layout.Items.Take(first), new(id, volume, "chapter", "1", null, Open: true),
                page with { ParentId = id }, .. layout.Items.Skip(first + 1)],
        };
    }

    private ReleaseLayout SeedSimpleReview(Guid root, string series, string release, ReleaseLayout layout,
        CancellationToken cancellationToken, bool indexedOnly)
    {
        var reviews = store.ReadSeriesPageReviewSnapshots(root, series);
        if (reviews.Count == 0 || layout.Items.Length == 0) return layout;
        var plan = ReadSimpleChapterMapping(root, series);
        if (!indexedOnly && plan.Release is null)
        {
            RebuildSimpleChapterMapping(root, series, cancellationToken);
            plan = ReadSimpleChapterMapping(root, series);
        }
        var items = layout.Items.ToList();
        var positions = layout.Items.Select((item, index) => (item, index)).Where(pair => pair.item.Page is not null)
            .ToDictionary(pair => pair.item.Page!, pair => pair.index);
        var chapters = layout.Items.Where(item => item.Kind == "chapter").ToDictionary(item => item.Id, StringComparer.Ordinal);
        var visibility = positions.Keys.GroupBy(page => (page.ContentId, page.Manifest)).ToDictionary(group => group.Key, group =>
            reviews.TryGetValue(group.Key.ContentId, out var review) && review.Manifest == group.Key.Manifest
                ? review.BuildVisibility(group.Max(page => page.Index) + 1) : null);
        foreach (var (page, index) in positions)
            if (visibility[(page.ContentId, page.Manifest)]?.Count(page.Index, 1) == 0) items[index] = items[index] with { Extra = true };

        var joins = plan.Joins.ToDictionary(join => (join.Start.Content, join.Start.Index));
        var insertions = new Dictionary<int, ReleaseLayoutItem>();
        var editions = store.ReadMappingEditions(root, series, positions.Keys.Select(page => page.ContentId));
        foreach (var start in plan.Starts)
        {
            var anchor = new PhysicalReleasePage(start.Content, start.Manifest, start.Index);
            if (!positions.TryGetValue(anchor, out var first)) continue;
            var page = items[first];
            var review = reviews.GetValueOrDefault(start.Content);
            var mark = review?.Manifest == start.Manifest ? review.Marks.FirstOrDefault(mark => mark.Index == start.Index) : null;
            var join = joins.GetValueOrDefault((start.Content, start.Index));
            var joined = join?.Runs.SelectMany(run => Enumerable.Range(run.First, run.Count)
                .Select(index => new PhysicalReleasePage(run.Content, run.Manifest, index))).ToArray();
            if (joined is not null && (!joined.All(positions.ContainsKey) ||
                !joined.All(member => editions[start.Content].Matches(editions[member.ContentId])))) joined = null;
            if (page.ParentId is { } existing && chapters.TryGetValue(existing, out var chapter))
            {
                var node = items.FindIndex(item => item.Id == chapter.Id);
                items[node] = chapter with { Label = start.Absolute, FixedEnd = mark?.ChapterEnd is not null };
                if (joined is not null)
                    foreach (var member in joined) items[positions[member]] = items[positions[member]] with { ParentId = chapter.Id };
                continue;
            }
            if (joined is null && !start.Reviewed || items.Count + insertions.Count >= ReleaseLayout.MaxItems) continue;
            var id = start.Canonical is { } canonical ? LayoutId(release, "chapter", canonical)
                : LayoutId(release, start.Content, "chapter:" + start.Index.ToString(CultureInfo.InvariantCulture));
            if (chapters.ContainsKey(id)) continue;
            chapter = new(id, page.ParentId, "chapter", start.Absolute, null,
                Open: joined is null && start.End is null, FixedEnd: mark?.ChapterEnd is not null);
            chapters.Add(id, chapter);
            insertions[first] = chapter;
            foreach (var member in joined ?? Enumerable.Range(start.Index, (start.End ?? start.Index) - start.Index + 1)
                         .Select(index => anchor with { Index = index }).ToArray())
                if (positions.TryGetValue(member, out var index)) items[index] = items[index] with { ParentId = id };
        }
        var result = items.SelectMany((item, index) => insertions.TryGetValue(index, out var node) ? new[] { node, item } : [item]).ToArray();
        var byId = result.ToDictionary(item => item.Id, StringComparer.Ordinal);
        return layout with { Items = result, Correspondence = layout.Correspondence?.Where(portion => portion.Occurrences.All(id =>
            byId.TryGetValue(id, out var page) && page.ParentId == portion.Node && !page.Extra)).ToArray() };
    }

    private CatalogEntry[] DefaultReleaseFiles(Guid root, string series, string defaultRelease, CancellationToken cancellationToken)
    {
        const int pageSize = 250;
        var files = new List<CatalogEntry>();
        var assignedElsewhere = store.ReadPublicationSourceAssignments(root, series).Where(item => item.ReleaseId != defaultRelease)
            .Select(item => item.FileId).ToHashSet(StringComparer.Ordinal);
        for (var offset = 0; ; offset += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = store.ReadFiles(root, offset, pageSize, series, "", null, "library", includeCoverage: true, sort: "path");
            files.AddRange(page.Items.Where(file => file.ContentId is not null && ArchivePages.Supports(file.Extension) && !assignedElsewhere.Contains(file.Id)));
            if (page.Items.Count < pageSize || offset + page.Items.Count >= page.Total) break;
        }
        return files.OrderBy(file => DefaultVolume(file) is { } volume ? BookNumbers.SortKey(volume) : "~", StringComparer.Ordinal)
            .ThenByDescending(file => file.Coverage?.WholeVolume == true)
            .ThenBy(file => (file.Coverage?.Chapters.FirstOrDefault() ?? file.Chapter) is { } chapter ? BookNumbers.SortKey(chapter) : "~",
                StringComparer.Ordinal)
            .ThenByDescending(file => file.Coverage?.Reviewed == true)
            .ThenByDescending(file => file.Coverage?.Chapters.Length ?? 0)
            .ThenBy(file => file.ContentId, StringComparer.Ordinal)
            .DistinctBy(file => file.ContentId)
            .ToArray();
    }

    private static string? DefaultVolume(CatalogEntry file) =>
        file.Coverage?.MultipleVolumes != true && (file.Coverage?.Volume ?? file.Volume) is { Length: > 0 } volume &&
        BookNumbers.IsNumber(volume) ? BookNumbers.Canonical(volume) : null;

    private static string? SharedReleaseTag(IReadOnlyList<ReleaseTags> tags, int mapped, Func<ReleaseTags, string?> value) =>
        tags.Count == mapped && tags.Select(value).Distinct(StringComparer.Ordinal).ToArray() is [var shared] ? shared : null;

    private static string LayoutId(string work, string kind, string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"default-layout:{work}:{kind}:{key}")).AsSpan(0, 16));
}
