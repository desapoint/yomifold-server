using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace MangaOrganizer.Server;

internal sealed record PageReviewSave(string Manifest, string Revision, ReviewedPage?[]? Marks);

internal static class PageReviewEndpoints
{
    public static void MapPageReview(this RouteGroupBuilder releases)
    {
        var review = releases.MapGroup("/page-review");
        review.MapGet("", (Guid root, string seriesKey, bool? revisions, LibraryStore store) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.NotFound();
            var series = seriesKey.ToLowerInvariant();
            return revisions == true ? Results.Ok(store.ReadSeriesPageReviewSnapshots(root, series)) : Results.Ok(store.ReadSeriesPageReviews(root, series));
        });

        review.MapGet("/mapping", (Guid root, string seriesKey, BookReader books) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.NotFound();
            var mapping = books.ReadSimpleChapterMapping(root, seriesKey.ToLowerInvariant());
            return Results.Ok(new { mapping.Files, mapping.Starts, Joins = mapping.Joins.Select(join =>
                new { join.Start, join.Next, join.VisibleCount, Files = join.Runs.Select(run => run.File),
                    Ranges = join.Runs.Select(run => new { run.File, run.Manifest, run.First, run.Count }) }) });
        });

        review.MapPut("/chapter-numbers", async (Guid root, string seriesKey, PageChapterRename?[] changes,
            HttpContext context, IAntiforgery antiforgery, LibraryStore store, BookReader books, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || changes.Length is < 1 or > ReleaseLayout.MaxItems ||
                changes.Any(change => change is null || !Valid(seriesKey, change.Content, change.File) ||
                    !ReleaseLayout.IsId(change.Manifest, 64) || !ReleaseLayout.IsId(change.Revision, 64) ||
                    change.Chapters is not { Length: > 0 and <= ReleaseLayout.MaxItems } ||
                    change.Chapters.Any(chapter => chapter is null || chapter.Index < 0 || (chapter.AddStart && chapter.Index != 0) ||
                        !BookNumbers.IsNumber(chapter.Label)) ||
                    change.Chapters.Select(chapter => chapter.Index).Distinct().Count() != change.Chapters.Length) ||
                changes.Select(change => change!.Content).Distinct(StringComparer.OrdinalIgnoreCase).Count() != changes.Length)
                return Results.BadRequest(new { message = "Check the chapter numbers and try again." });

            var normalized = changes.Select(change => change! with {
                Chapters = change!.Chapters.Select(chapter => chapter with { Label = BookNumbers.ChapterLabel(chapter.Label) }).ToArray(),
            }).ToArray();
            var result = store.RenameReviewedChapters(root, seriesKey.ToLowerInvariant(), normalized);
            if (result.Reviews is not null) books.RebuildSimpleChapterMapping(root, seriesKey.ToLowerInvariant(), cancellationToken);
            return result.Reviews is { } saved ? Results.Ok(saved) : result.Error is { } error
                ? Results.BadRequest(new { message = error }) : Changed();
        }).WithMetadata(new RequestSizeLimitAttribute(2 * 1024 * 1024));

        review.MapGet("/{contentId}", (Guid root, string seriesKey, string contentId, string file,
            BookReader books, LibraryStore store, CancellationToken cancellation) =>
        {
            if (Open(store, books, root, seriesKey, contentId, file, cancellation) is not { } book) return Results.NotFound();
            return Results.Ok(new
            {
                Review = store.ReadPageReview(contentId, book.Manifest.Fingerprint),
                Paths = book.Pages.Select(page => page.Name),
                Spans = books.ReadLayoutSourceSpans(book, contentId, cancellation),
                Starts = store.ReadChapterStartEditor(contentId, book)?.Chapters.Where(chapter => chapter.Page.HasValue)
                    .Select(chapter => new { chapter.Chapter, FirstPage = chapter.Page!.Value - 1 }),
                Roles = books.ReadLayoutSourceRoles(book, contentId),
            });
        });

        review.MapPut("/{contentId}", async (Guid root, string seriesKey, string contentId, string file, PageReviewSave change,
            HttpContext context, IAntiforgery antiforgery, BookReader books, LibraryStore store, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !ReleaseLayout.IsId(change.Manifest, 64) ||
                !ReleaseLayout.IsId(change.Revision, 64) || change.Marks is null || change.Marks.Length > ReleaseLayout.MaxItems)
                return Results.BadRequest();
            if (Open(store, books, root, seriesKey, contentId, file, cancellation) is not { } book) return Results.NotFound();
            if (change.Manifest != book.Manifest.Fingerprint) return Changed();

            Dictionary<int, int?>? savedEndings = null;
            if (change.Marks.Any(mark => !ValidMark(mark, book, SavedEnding))) return Results.BadRequest(new { message = "Check the chapter number or page range." });
            var marks = change.Marks.Select(mark => mark! with { Chapter = mark!.Chapter is null ? null : BookNumbers.ChapterLabel(mark.Chapter) }).ToArray();
            if (marks.Select(mark => mark.Index).Distinct().Count() != marks.Length ||
                marks.Where(mark => mark.Chapter is not null).GroupBy(mark => mark.Chapter).Any(group => group.Count() > 1))
                return Results.BadRequest(new { message = "Use each chapter number once in this file." });
            if (ArchivePageReview.Create(change.Manifest, marks).BuildVisibility(book.Pages.Count)?.VisibleCount == 0)
                return Results.BadRequest(new { message = "Keep at least one page visible in this file." });
            var saved = store.SavePageReview(root, seriesKey.ToLowerInvariant(), book, contentId, change.Revision, marks);
            if (saved is not null) books.RebuildSimpleChapterMapping(root, seriesKey.ToLowerInvariant(), cancellation);
            return saved is not null ? Results.Ok(saved) : Changed();

            bool SavedEnding(int index, int? ending)
            {
                savedEndings ??= store.ReadPageReview(contentId, change.Manifest).Marks.ToDictionary(mark => mark.Index, mark => mark.ChapterEnd);
                return savedEndings.TryGetValue(index, out var savedEnd) && savedEnd == ending;
            }
        }).WithMetadata(new RequestSizeLimitAttribute(2 * 1024 * 1024));

        review.MapGet("/{contentId}/pages/{index:int}", (Guid root, string seriesKey, string contentId, string file, string manifest,
            int index, bool? thumbnail, HttpContext context, BookReader books, LibraryStore store, CancellationToken cancellation) =>
        {
            if (!Valid(seriesKey, contentId, file) || !ReleaseLayout.IsId(manifest, 64) ||
                !store.IsLayoutSource(root, seriesKey.ToLowerInvariant(), file, contentId)) return Results.NotFound();
            if (thumbnail != true)
                return ReaderEndpoints.ReadPage(context, books, store, contentId, index, null, cancellation,
                    publishedRoot: root, virtualManifest: manifest);
            if (index < 0 || !books.MatchesIndexedPage(contentId, manifest, index)) return Results.NotFound();
            var tag = new EntityTagHeaderValue($"\"review-thumbnail-1-{manifest}-{index}\"");
            var headers = context.Request.GetTypedHeaders();
            if (headers.IfNoneMatch.Any(candidate => candidate == EntityTagHeaderValue.Any || candidate.Compare(tag, useStrongComparison: false)))
            {
                if (!books.VerifyArchive(contentId, cancellation, root)) return ReaderEndpoints.Unavailable();
                SetThumbnailCache(context, tag);
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }
            if (books.PageThumbnail(contentId, manifest, index, root, cancellation) is not { } image) return ReaderEndpoints.Unavailable();
            SetThumbnailCache(context, tag);
            return Results.File(image, CoverCache.MediaType(image), entityTag: tag);
        });
    }

    private static void SetThumbnailCache(HttpContext context, EntityTagHeaderValue tag)
    {
        context.Response.Headers.CacheControl = "private, max-age=86400, immutable";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.GetTypedHeaders().ETag = tag;
    }

    private static bool ValidMark(ReviewedPage? mark, ReaderBook book, Func<int, int?, bool> savedEnding)
    {
        if (mark is null || mark.Index < 0 || mark.Index >= book.Pages.Count ||
            mark.SkippedStart && (mark.Index != 0 || mark.Chapter is not null) ||
            mark.Chapter is null && (mark.ChapterEnd.HasValue || !mark.Hidden && !mark.ExtrasEnd.HasValue && !mark.SkippedStart) ||
            mark.Chapter is { } chapter && !BookNumbers.IsNumber(chapter)) return false;
        return (mark.ChapterEnd == book.Pages.Count - 1 || FolderEnd(mark.ChapterEnd) || savedEnding(mark.Index, mark.ChapterEnd))
            && FolderEnd(mark.ExtrasEnd);

        bool FolderEnd(int? end)
        {
            if (!end.HasValue) return true;
            var name = book.Pages[mark.Index].Name;
            for (var slash = name.LastIndexOf('/'); slash > 0; slash = name.LastIndexOf('/', slash - 1))
            {
                var prefix = name[..(slash + 1)];
                if (end < mark.Index || end >= book.Pages.Count) return false;
                if (mark.Index > 0 && book.Pages[mark.Index - 1].Name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (end + 1 < book.Pages.Count && book.Pages[end.Value + 1].Name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (Enumerable.Range(mark.Index, end.Value - mark.Index + 1)
                    .All(index => book.Pages[index].Name.StartsWith(prefix, StringComparison.Ordinal))) return true;
            }
            return false;
        }
    }

    private static ReaderBook? Open(LibraryStore store, BookReader books, Guid root, string series, string content, string file,
        CancellationToken cancellation)
    {
        if (!Valid(series, content, file) || !store.IsLayoutSource(root, series.ToLowerInvariant(), file, content)) return null;
        var book = books.Open(content, cancellation, file, root, series.ToLowerInvariant(), root);
        return book?.Source.FileId == file ? book : null;
    }

    private static bool Valid(string series, string content, string file) =>
        LibraryEndpoints.IsSeriesKey(series) && ReleaseLayout.IsId(content, 32) && ReleaseLayout.IsId(file, 32);

    private static IResult Changed() => Results.Conflict(new { message = "The file or its page review changed. Reload the file and try again." });
}
