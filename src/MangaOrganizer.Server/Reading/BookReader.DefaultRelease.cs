using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MangaOrganizer.Server;

internal sealed partial class BookReader
{
    public ReleaseLayoutEdition PreviewDefaultRelease(Guid root, string series, ReleaseLayoutEdition edition, CancellationToken cancellationToken)
    {
        var files = DefaultReleaseFiles(root, series, edition.Id, cancellationToken);
        var items = new List<ReleaseLayoutItem>();
        var portions = new List<ReleaseChapterPortion>();
        var volumeNodes = new Dictionary<string, string>(StringComparer.Ordinal);
        var coveredChapters = new HashSet<(string Volume, string Chapter)>();
        var chapterIds = new HashSet<string>(StringComparer.Ordinal);
        var wholeUnmappedVolumes = new HashSet<string>(StringComparer.Ordinal);
        var mapped = new List<string>();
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

            var book = ReadIndexedBook(content, file.Id, root) ?? Open(content, cancellationToken, file.Id, root, series, root);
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
        var chapterPages = new ReleaseChapterPages(projected);
        return edition with
        {
            Layout = projected with { Correspondence = portions.Select(portion => portion with { Binding = chapterPages.Bind(portion) }).ToArray() },
            DefaultSources = new(mapped.Count, alternatives, unavailable, beyondLayoutLimit),
        };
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
