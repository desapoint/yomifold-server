using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record ChapterStartsChange(string? Revision, Dictionary<string, int>? Starts);

internal static class ChapterStartEndpoints
{
    public static void MapChapterStarts(this RouteGroupBuilder library)
    {
        var starts = library.MapGroup("/{root:guid}/series/{seriesKey}/chapter-starts/{file}");
        starts.MapGet("", (Guid root, string seriesKey, string file, string contentId, HttpContext context,
            LibraryStore store, BookReader books, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            return OpenFile(root, seriesKey, file, contentId, books, cancellationToken) is { } book &&
                store.ReadChapterStartEditor(contentId.ToLowerInvariant(), book) is { } editor
                ? Results.Ok(editor)
                : Results.NotFound(new { message = "Assign at least two chapters to this readable Library file before setting their start pages." });
        });
        starts.MapPut("", async (Guid root, string seriesKey, string file, string contentId, ChapterStartsChange change,
            HttpContext context, IAntiforgery antiforgery, LibraryStore store, BookReader books, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !IsHex(change.Revision, 64) ||
                change.Starts is not { } pages || pages.Keys.Any(id => !IsHex(id, 32)))
                return Results.BadRequest();
            if (OpenFile(root, seriesKey, file, contentId, books, cancellationToken) is not { } book)
                return Changed();
            if (pages.Values.Any(page => page < 1 || page > book.Pages.Count) || pages.Values.Distinct().Count() != pages.Count)
                return Results.BadRequest(new { message = "Use a different starting page within the file for each chapter." });
            return store.SaveChapterStarts(contentId.ToLowerInvariant(), book, change.Revision!.ToLowerInvariant(), pages)
                ? Results.NoContent() : Changed();
        }).WithMetadata(new RequestSizeLimitAttribute(256 * 1024));
    }

    private static bool IsHex(string? value, int length) => value?.Length == length && value.All(char.IsAsciiHexDigit);

    private static ReaderBook? OpenFile(Guid root, string series, string file, string contentId, BookReader books, CancellationToken token)
    {
        if (!LibraryEndpoints.IsSeriesKey(series) || !IsHex(file, 32) || !IsHex(contentId, 32)) return null;
        var book = books.Open(contentId.ToLowerInvariant(), token, file.ToLowerInvariant(), root, series.ToLowerInvariant(), root);
        return book?.Source.FileId == file.ToLowerInvariant() && book.Source.SeriesKey == series.ToLowerInvariant() ? book : null;
    }

    private static IResult Changed() =>
        Results.Conflict(new { message = "The file, chapter assignments, or saved starts changed. Reload and review them before saving." });
}
