using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record ChapterVolumeAssignment(string? Chapter, string? Volume, string? ExpectedVolume);
internal sealed record ChapterVolumeTarget(string? Chapter, string? ExpectedVolume);
internal sealed record ProvisionalChapterPositions(int First, int Last);
internal sealed record ChapterVolumeBatch(string? Volume, ChapterVolumeTarget?[]? Chapters, bool IncludeProvisional = false,
    ProvisionalChapterPositions? Positions = null);

internal sealed record VolumeCompletion(string? Volume, bool Completed);
internal sealed record VolumeCompletionBatch(string?[]? Volumes, bool Completed);
internal sealed record ChapterCompletionTarget(string? Volume, string? Chapter);
internal sealed record ChapterCompletionBatch(ChapterCompletionTarget?[]? Chapters, bool Completed);

internal sealed record ChapterCompletion(string? Volume, string? Chapter, bool Completed);
internal sealed record ProvisionalChapterCompletion(ProvisionalChapterTarget?[]? Chapters, bool Completed);
internal sealed record ProvisionalChapterRename(ProvisionalChapterTarget? Target, string? Label, bool ShiftFollowing);

internal sealed record ChapterPreference(string? Volume, string? Chapter, string? ContentId);

internal static class ChapterEditionEndpoints
{
    public static void MapChapterEditions(this RouteGroupBuilder library)
    {
        var series = library.MapGroup("/{root:guid}/series/{seriesKey}");
        series.MapGet("/chapter-numbering/{file}", (Guid root, string seriesKey, string file, bool? published,
            LibraryStore store, HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !PublicationCandidateKey.ValidText(file, 160)) return Results.BadRequest();
            return store.PreviewChapterNumbering(root, seriesKey.ToLowerInvariant(), file, published == true) is { } preview
                ? Results.Ok(preview) : Results.NotFound();
        });
        series.MapPut("/chapter-numbering/{file}", async (Guid root, string seriesKey, string file, bool? published,
            ChapterNumberingChange change, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                !PublicationCandidateKey.ValidText(file, 160) || change.OperationId == Guid.Empty ||
                change.Revision is not { Length: 64 } || !change.Revision.All(char.IsAsciiHexDigit) ||
                change.Scheme is not (null or ChapterNumberingEvidence.Local or ChapterNumberingEvidence.Absolute)) return Results.BadRequest();
            return store.SaveChapterNumbering(root, seriesKey.ToLowerInvariant(), file, published == true, owner, change)
                ? Results.NoContent() : Results.Conflict(new { message = "The numbering evidence or review changed. Reload the comparison before saving." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        series.MapGet("/chapter-model", (Guid root, string seriesKey, bool? published, string? search, int? offset, int? limit, bool? currentOnly,
            LibraryStore store, HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || search is { Length: > 80 } || !LibraryEndpoints.IsValidPage(offset, limit))
                return Results.BadRequest();
            return store.ReadChapterIdentities(root, seriesKey.ToLowerInvariant(), owner, published == true,
                search?.Trim() ?? "", offset ?? 0, limit ?? 50, currentOnly == true) is { } page ? Results.Ok(page) : Results.NotFound();
        });
        series.MapPost("/chapter-model/preview", async (Guid root, string seriesKey, bool? published, ChapterMapping change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !IsMapping(seriesKey, change)) return Results.BadRequest();
            return store.PreviewChapterMapping(root, seriesKey.ToLowerInvariant(), change.ReferenceId!.ToLowerInvariant(),
                change.ExpectedId!.ToLowerInvariant(), change.CanonicalId?.ToLowerInvariant(), owner, published == true)
                is { } impact ? Results.Ok(impact) : MappingConflict();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        series.MapPut("/chapter-model", async (Guid root, string seriesKey, bool? published, ChapterMapping change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !IsMapping(seriesKey, change) || change.Revision is { Length: not 64 })
                return Results.BadRequest();
            return store.SaveChapterMapping(root, seriesKey.ToLowerInvariant(), change.ReferenceId!.ToLowerInvariant(),
                change.ExpectedId!.ToLowerInvariant(), change.CanonicalId?.ToLowerInvariant(), change.Revision, owner, published == true)
                ? Results.NoContent() : MappingConflict();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        series.MapPut("/chapter-model/{chapterId}/progress", async (Guid root, string seriesKey, string chapterId, bool? published,
            ChapterCompletion change, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) || !IsId(chapterId))
                return Results.BadRequest();
            return store.SaveCanonicalChapterCompletion(root, seriesKey.ToLowerInvariant(), chapterId.ToLowerInvariant(), owner,
                change.Completed, published == true) ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        series.MapPut("/chapter-model/{chapterId}/preference", async (Guid root, string seriesKey, string chapterId, bool? published,
            ChapterPreference change, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) || !IsId(chapterId)
                || change.ContentId is not null && !IsId(change.ContentId)) return Results.BadRequest();
            return store.SaveCanonicalChapterPreference(root, seriesKey.ToLowerInvariant(), chapterId.ToLowerInvariant(), owner,
                change.ContentId?.ToLowerInvariant(), published == true) ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        series.MapGet("/chapter-model/{chapterId}/releases", (Guid root, string seriesKey, string chapterId, bool? published,
            LibraryStore store, HttpContext context) =>
            ReaderEndpoints.TryOwner(context, out var owner) && LibraryEndpoints.IsSeriesKey(seriesKey) && IsId(chapterId)
            && store.ReadCanonicalChapterReleases(root, seriesKey.ToLowerInvariant(), chapterId.ToLowerInvariant(), owner, published == true) is { } list
                ? Results.Ok(list) : Results.NotFound());
        series.MapGet("/chapters", (Guid root, string seriesKey, string? volume, string? search, int? offset, int? limit, bool? published,
            string? availability, string? reading, bool? includeProvisional, LibraryStore store, HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || volume is not null && !BookNumbers.IsNumber(volume)
                || search is { Length: > 25 } || !LibraryEndpoints.IsValidPage(offset, limit)
                || availability is not (null or "owned" or "missing" or "multiple")
                || reading is not (null or "read" or "unread")) return Results.BadRequest();
            var catalog = store.ReadChapterCatalog(root, seriesKey.ToLowerInvariant(), owner, published == true,
                volume is null ? null : BookNumbers.Canonical(volume), search?.Trim() ?? "", offset ?? 0, limit ?? 50,
                availability, reading, includeProvisional == true);
            return catalog is not null ? Results.Ok(catalog) : Results.NotFound();
        });
        series.MapPost("/chapter-declaration/preview", async (Guid root, string seriesKey, ChapterDeclaration change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !IsChapter(seriesKey, change.Volume, change.Chapter))
                return Results.BadRequest();
            return store.PreviewChapterDeclaration(root, seriesKey.ToLowerInvariant(), NormalizeVolume(change.Volume),
                NormalizeChapter(change.Chapter), change.Active, owner) is { } preview ? Results.Ok(preview)
                : Results.Conflict(new { message = "The declaration is ambiguous, unavailable, or no active declaration exists. Review the chapter identity and volume scope." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapPut("/chapter-declaration", async (Guid root, string seriesKey, ChapterDeclaration change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !IsChapter(seriesKey, change.Volume, change.Chapter)
                || change.Revision is not { Length: 64 } || !change.Revision.All(char.IsAsciiHexDigit))
                return Results.BadRequest();
            return store.SaveChapterDeclaration(root, seriesKey.ToLowerInvariant(), NormalizeVolume(change.Volume),
                NormalizeChapter(change.Chapter), change.Active, change.Revision, owner) ? Results.NoContent()
                : Results.Conflict(new { message = "The publication evidence changed. Preview the declaration again." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapPut("/chapter-volume", async (Guid root, string seriesKey, ChapterVolumeAssignment change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !IsChapter(seriesKey, change.Volume, change.Chapter)
                || string.IsNullOrEmpty(change.Volume) || change.ExpectedVolume is not null && !BookNumbers.IsNumber(change.ExpectedVolume))
                return Results.BadRequest();
            return store.AssignChapterVolumes(root, seriesKey.ToLowerInvariant(),
                [new(NormalizeVolume(change.ExpectedVolume), NormalizeChapter(change.Chapter))], NormalizeVolume(change.Volume), owner) is { } message
                ? Results.Conflict(new { message }) : Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapPut("/chapter-volume/batch", async (Guid root, string seriesKey, ChapterVolumeBatch change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || change.Volume is null || !BookNumbers.IsNumber(change.Volume))
                return Results.BadRequest();

            SeriesChapter[] targets = [];
            if (change.Positions is { } positions)
            {
                if (change.Chapters is { Length: > 0 } || positions.First < 1 || positions.Last < positions.First
                    || positions.Last - positions.First >= 500) return Results.BadRequest();
            }
            else
            {
                if (change.Chapters is not { Length: >= 1 and <= 500 } chapters
                    || chapters.Any(target => target is null || !IsChapter(seriesKey, target.ExpectedVolume, target.Chapter)))
                    return Results.BadRequest();
                targets = chapters.Select(target => new SeriesChapter(NormalizeVolume(target!.ExpectedVolume),
                    NormalizeChapter(target.Chapter))).Distinct().ToArray();
                if (targets.DistinctBy(target => target.Chapter).Count() != targets.Length) return Results.BadRequest();
            }

            return store.AssignChapterVolumes(root, seriesKey.ToLowerInvariant(), targets, NormalizeVolume(change.Volume), owner,
                change.IncludeProvisional || change.Positions is not null, change.Positions) is { } message
                ? Results.Conflict(new { message }) : Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(256 * 1024));

        series.MapGet("/chapter-releases", (Guid root, string seriesKey, string? volume, string? chapter, bool? published, LibraryStore store, HttpContext context) =>
            ReaderEndpoints.TryOwner(context, out var owner) && IsChapter(seriesKey, volume, chapter)
            && store.ReadChapterReleases(root, seriesKey.ToLowerInvariant(), NormalizeVolume(volume), NormalizeChapter(chapter), owner, published == true) is { } list
                ? Results.Ok(list) : Results.NotFound());

        series.MapGet("/volume-releases", (Guid root, string seriesKey, string? volume, bool? published, LibraryStore store, HttpContext context) =>
            ReaderEndpoints.TryOwner(context, out var owner) && LibraryEndpoints.IsSeriesKey(seriesKey)
            && volume is not null && BookNumbers.IsNumber(volume)
            && store.ReadVolumeReleases(root, seriesKey.ToLowerInvariant(), BookNumbers.Canonical(volume), owner, published == true) is { } list
                ? Results.Ok(list) : Results.NotFound());

        series.MapGet("/release-metadata", (Guid root, string seriesKey, string? volume, string? chapter, bool? includeTitleReview, LibraryStore store,
            HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!IsRelease(seriesKey, volume, chapter)) return Results.BadRequest();
            var metadata = store.ReadReleaseMetadata(root, seriesKey.ToLowerInvariant(), NormalizeVolume(volume), NormalizeChapter(chapter),
                owner, includeTitleReview == true);
            return metadata is null ? Results.NotFound() : Results.Ok(metadata);
        });
        series.MapPut("/release-metadata", async (Guid root, string seriesKey, string? volume, string? chapter, ReleaseMetadataChange change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !IsRelease(seriesKey, volume, chapter)
                || change.Title is { Length: > 300 } || change.Summary is { Length: > 8_000 }
                || change.Edits is { } edits && (change.Title is not null || change.Summary is not null ||
                    edits.Title?.Value is { Length: > 300 } || edits.Summary?.Value is { Length: > 8_000 })
                || change.TitleSelection is { } selection && (string.IsNullOrEmpty(chapter) || change.Title is not null ||
                    change.Edits?.Title is not null ||
                    !PublicationCandidateKey.ValidText(selection.Revision, 64) || selection.Option < 0))
                return Results.BadRequest();
            var normalized = change with { Title = TrimOptional(change.Title), Summary = TrimOptional(change.Summary) };
            if (change.Edits is { } pending)
                normalized = normalized with { Edits = pending with
                {
                    Title = pending.Title is { } titleEdit ? titleEdit with { Value = TrimOptional(titleEdit.Value) } : null,
                    Summary = pending.Summary is { } summaryEdit ? summaryEdit with { Value = TrimOptional(summaryEdit.Value) } : null,
                } };
            if (store.SaveReleaseMetadata(root, seriesKey.ToLowerInvariant(), NormalizeVolume(volume), NormalizeChapter(chapter), owner, normalized))
                return Results.NoContent();
            return change.TitleSelection is null && change.Edits is null ? Results.NotFound() : Results.Conflict(new
            {
                message = "These details or their sources changed. Reopen the editor and review the current values.",
            });
        }).WithMetadata(new RequestSizeLimitAttribute(64 * 1024));

        series.MapPut("/volume-progress", async (Guid root, string seriesKey, VolumeCompletion change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || change.Volume is null || !BookNumbers.IsNumber(change.Volume))
                return Results.BadRequest();
            return store.SaveVolumeCompletion(root, seriesKey.ToLowerInvariant(), NormalizeVolume(change.Volume),
                owner, change.Completed) ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapPut("/chapter-progress", async (Guid root, string seriesKey, ChapterCompletion change, bool? published, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !IsChapter(seriesKey, change.Volume, change.Chapter))
                return Results.BadRequest();
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            return store.SaveChapterCompletion(root, seriesKey.ToLowerInvariant(), NormalizeVolume(change.Volume),
                NormalizeChapter(change.Chapter), owner, change.Completed, published == true) ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapPut("/volume-progress/batch", async (Guid root, string seriesKey, VolumeCompletionBatch change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || change.Volumes is not { Length: >= 1 and <= 500 } volumes
                || volumes.Any(volume => volume is null || !BookNumbers.IsNumber(volume)))
                return Results.BadRequest();
            return store.SaveVolumeCompletions(root, seriesKey.ToLowerInvariant(), volumes.Select(NormalizeVolume).Distinct().ToArray(),
                owner, change.Completed) ? Results.NoContent() : Results.Conflict(new { message = "The volume selection changed. Refresh the list and try again." });
        }).WithMetadata(new RequestSizeLimitAttribute(16 * 1024));

        series.MapPut("/chapter-progress/batch", async (Guid root, string seriesKey, ChapterCompletionBatch change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || change.Chapters is not { Length: >= 1 and <= 500 } chapters
                || chapters.Any(chapter => chapter is null || !IsChapter(seriesKey, chapter.Volume, chapter.Chapter)))
                return Results.BadRequest();
            var normalized = chapters.Select(chapter => new SeriesChapter(NormalizeVolume(chapter!.Volume),
                NormalizeChapter(chapter.Chapter))).Distinct().ToArray();
            return store.SaveChapterCompletions(root, seriesKey.ToLowerInvariant(), normalized, owner, change.Completed, published: true)
                ? Results.NoContent() : Results.Conflict(new { message = "The chapter selection changed. Refresh the list and try again." });
        }).WithMetadata(new RequestSizeLimitAttribute(256 * 1024));

        series.MapPut("/provisional-chapters/progress", async (Guid root, string seriesKey, ProvisionalChapterCompletion change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || change.Chapters is not { Length: >= 1 and <= 500 } targets
                || targets.Any(target => target is null || target.Chapter is not { Length: > 0 and <= 32 }))
                return Results.BadRequest();
            return store.SaveProvisionalChapterProgress(root, seriesKey.ToLowerInvariant(), owner,
                targets.Select(target => target!).ToArray(), change.Completed)
                ? Results.NoContent() : Results.Conflict(new { message = "The selected chapters changed. Refresh the list and try again." });
        }).WithMetadata(new RequestSizeLimitAttribute(64 * 1024));

        series.MapPut("/provisional-chapters/number", async (Guid root, string seriesKey, ProvisionalChapterRename change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            var label = change.Label?.Trim();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || change.Target is not { Chapter.Length: > 0 and <= 32 } target || label is null || !BookNumbers.IsNumber(label))
                return Results.BadRequest(new { message = "Enter a chapter number such as 6 or 5.5." });
            var error = store.RenameProvisionalChapter(root, seriesKey.ToLowerInvariant(), owner, target,
                BookNumbers.Canonical(label), change.ShiftFollowing);
            return error is null ? Results.NoContent() : Results.Conflict(new { message = error });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapPut("/chapter-preference", async (Guid root, string seriesKey, ChapterPreference preference, bool? published, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !IsChapter(seriesKey, preference.Volume, preference.Chapter)
                || preference.ContentId is not null && !IsId(preference.ContentId))
                return Results.BadRequest();
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            return store.SavePreferredChapterRelease(root, seriesKey.ToLowerInvariant(), NormalizeVolume(preference.Volume),
                NormalizeChapter(preference.Chapter), owner, preference.ContentId?.ToLowerInvariant(), published == true)
                ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        series.MapGet("/edition-volumes", (Guid root, string seriesKey, bool? published, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey) && store.ReadEditionVolumes(root, seriesKey.ToLowerInvariant(), published == true) is { } list
                ? Results.Ok(list) : Results.NotFound());
        series.MapDelete("/edition-volumes/{manifestId}", async (Guid root, string seriesKey, string manifestId, string? revision,
            bool? published, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) || !IsId(manifestId)
                || revision is not { Length: 64 } || !revision.All(char.IsAsciiHexDigit)) return Results.BadRequest();

            return store.RemoveEditionManifest(root, seriesKey.ToLowerInvariant(), manifestId.ToLowerInvariant(), revision.ToLowerInvariant(),
                published == true) ? Results.NoContent() :
                Results.Conflict(new { message = "The verified volume or series changed. Refresh the volume list and review it again." });
        });
        series.MapGet("/edition-candidates", (Guid root, string seriesKey, string? volume, bool? published, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey) && volume is not null && BookNumbers.IsNumber(volume)
            && store.ReadEditionCandidates(root, seriesKey.ToLowerInvariant(), BookNumbers.Canonical(volume), published == true) is { } list
                ? Results.Ok(list) : Results.NotFound());

        series.MapPut("/edition-volumes", async (Guid root, string seriesKey, EditionVolumeChange change, bool? published, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            var edition = change.Edition?.Trim();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || string.IsNullOrWhiteSpace(edition) || edition.Length > 120
                || change.Volume is null || !BookNumbers.IsNumber(change.Volume)
                || BookNumbers.ExpandChapters(change.Chapters) is not { Length: > 0 } chapters
                || change.ContentIds is not { Length: <= 500 } ids || ids.Any(id => !IsId(id))
                || change.FullVolumeContentId is { } full && (!IsId(full) || !ids.Contains(full, StringComparer.OrdinalIgnoreCase)))
                return Results.BadRequest(new { message = "Enter a verified volume and up to 500 chapter labels, such as 1-5, 5.5 or Extra: Afterword." });

            return store.SaveEditionManifest(root, seriesKey.ToLowerInvariant(), edition, BookNumbers.Canonical(change.Volume),
                chapters, change.AbsoluteNumbering,
                ids.Select(id => id.ToLowerInvariant()).Distinct().ToArray(), change.FullVolumeContentId?.ToLowerInvariant(), published == true)
                ? Results.NoContent() : Results.Conflict(new { message = "Check the indexed releases. A full-volume assignment requires an unresolved volume file." });
        }).WithMetadata(new RequestSizeLimitAttribute(40 * 1024));
    }

    private static bool IsMapping(string series, ChapterMapping change) => LibraryEndpoints.IsSeriesKey(series)
        && IsId(change.ReferenceId) && IsId(change.ExpectedId) && (change.CanonicalId is null ||
            IsId(change.CanonicalId) && !change.CanonicalId.Equals(change.ReferenceId, StringComparison.OrdinalIgnoreCase));

    private static IResult MappingConflict() =>
        Results.Conflict(new { message = "The chapter mapping or its reading state changed. Review the affected records again." });

    private static string? TrimOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsRelease(string seriesKey, string? volume, string? chapter) => LibraryEndpoints.IsSeriesKey(seriesKey)
        && (!string.IsNullOrEmpty(volume) || !string.IsNullOrEmpty(chapter))
        && (string.IsNullOrEmpty(volume) || BookNumbers.IsNumber(volume))
        && (string.IsNullOrEmpty(chapter) || BookNumbers.IsChapter(chapter.Trim()));

    private static bool IsChapter(string seriesKey, string? volume, string? chapter) => LibraryEndpoints.IsSeriesKey(seriesKey)
        && (string.IsNullOrEmpty(volume) || BookNumbers.IsNumber(volume)) && chapter is not null && BookNumbers.IsChapter(chapter.Trim());
    private static string NormalizeVolume(string? volume) => string.IsNullOrEmpty(volume) ? "" : BookNumbers.Canonical(volume);
    private static string NormalizeChapter(string? chapter) => chapter is null ? "" : BookNumbers.ChapterLabel(chapter.Trim());
    private static bool IsId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);
}
