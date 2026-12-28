using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace MangaOrganizer.Server;

internal sealed record IntakeTargetChange(Guid? TargetRoot);
internal sealed record PendingMetadataMatch(string Revision, MetadataCandidateRef? Reference = null);
internal sealed record IntakeNumberingChange(string? FileId, string? Revision, string? Volume, string? Chapter, string[]? Chapters);
internal sealed record IntakeGroupChange(string[]? SeriesKeys, string? Title, string? TargetSeriesKey, bool Confirm, string? Kind,
    SeriesTag?[]? Tags = null, PendingMetadataMatch? PendingMatch = null, IntakeFileReview[]? ReviewFiles = null,
    bool PreviewNumbering = false, IntakeNumberingChange?[]? Numbering = null, string? LibraryWorkId = null,
    IntakeGroupingDraftChoice? DraftSource = null);

internal static class LibraryEndpoints
{
    public static void MapLibrary(this RouteGroupBuilder api, string dataDirectory, Guid ownerId)
    {
        var library = api.MapGroup("/library/roots").RequireAuthorization();
        library.MapSeriesMetadata(ownerId);
        library.MapMetadataRefresh();
        library.MapFileCoverage();
        library.MapImportDrafts();
        library.MapIntakeNaming();
        library.MapSeriesCovers();
        library.MapSeriesReaderProfiles();
        library.MapChapterEditions();
        library.MapChapterStarts();
        library.MapReleaseLayouts();
        api.MapCollections();
        api.MapGet("/appearance", (LibraryStore store) => Results.Ok(store.ReadAppearance()));
        api.MapPut("/appearance", async (AppearanceChange change, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || change is { Theme: null, Accent: null } ||
                change.Theme is not (null or "yomi" or "ink" or "paper") ||
                change.Accent is not (null or "default" or "mint" or "coral"))
                return Results.BadRequest();
            return Results.Ok(store.SaveAppearance(change));
        }).RequireAuthorization().WithMetadata(new RequestSizeLimitAttribute(4096));
        var preferences = api.MapGroup("/library/preferences").RequireAuthorization();
        preferences.MapGet("", (LibraryStore store) => Results.Ok(store.ReadLibraryPreferences()));
        preferences.MapPut("", async (LibraryPreferenceChange change, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || change.CoverColumns is < 2 or > 14 ||
                change.PageSize is not (null or 50 or 100 or 200 or 500) || change is { CoverColumns: null, PageSize: null })
                return Results.BadRequest();
            store.SaveLibraryPreferences(change);
            return Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        library.MapGet("", (LibraryStore store, LibraryScanQueue scans) => Results.Ok(store.ReadRoots()
            .Select(root => root.State is "queued" or "scanning" ? root with { ScanProgress = scans.Status(root.Id) } : root)));
        library.MapGet("/scan-status", (LibraryStore store, LibraryScanQueue scans) => Results.Ok(store.ReadRootScanStatuses()
            .Select(root => root.State is "queued" or "scanning" ? root with { ScanProgress = scans.Status(root.Id) } : root)));
        api.MapGet("/library/recently-added", (LibraryStore store) => Results.Ok(store.ReadRecentlyAddedSeries())).RequireAuthorization();
        api.MapGet("/library/folders", (string? path) => FolderBrowser.Browse(path, dataDirectory)).RequireAuthorization();

        library.MapPost("", (LibraryFolderChange change, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
            SaveFolder(null, change, store, context, antiforgery)).WithMetadata(new RequestSizeLimitAttribute(32 * 1024));
        library.MapPut("/{id:guid}", (Guid id, LibraryFolderChange change, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
            SaveFolder(id, change, store, context, antiforgery)).WithMetadata(new RequestSizeLimitAttribute(32 * 1024));
        library.MapPut("/{id:guid}/intake-target", async (Guid id, IntakeTargetChange change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            try
            {
                return store.SetIntakeTarget(id, change.TargetRoot) ? Results.NoContent() : Results.NotFound();
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { message = error.Message });
            }
            catch (LibraryFolderBusyException error)
            {
                return Results.Conflict(new { message = error.Message });
            }
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        library.MapDelete("/{id:guid}", async (Guid id, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }
            try
            {
                return store.RemoveFolder(id) ? Results.NoContent() : Results.NotFound();
            }
            catch (LibraryFolderBusyException error)
            {
                return Results.Conflict(new { message = error.Message });
            }
        });

        library.MapGet("/{id:guid}/files", (Guid id, int? offset, int? limit, string? seriesKey, string? search, string? volume,
            string? view, bool? includeCoverage, bool? suggestCoverage, string[]? fileIds, string? sort, LibraryStore store, HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!store.TryGetRoot(id, out _))
            {
                return Results.NotFound();
            }
            if (!IsValidPage(offset, limit) || !IsCatalogView(view) || (seriesKey is not null && !IsSeriesKey(seriesKey)) || search is { Length: > 160 } ||
                (volume is not null && (seriesKey is null || !BookNumbers.IsNumber(volume))) ||
                fileIds is { Length: > ManagedFileOperations.MaxBatchItems } ||
                fileIds?.Any(file => file.Length != 32 || !file.All(char.IsAsciiHexDigit)) == true ||
                (sort is not null && !((view == "library" || LibraryStore.IsIntakeView(view)) &&
                    sort is ("path" or "path-desc" or "recent" or "oldest-modified")
                    || view == "library" && sort is ("added" or "oldest-added")
                    || LibraryStore.IsIntakeView(view) && sort is ("indexed" or "oldest-indexed"))))
            {
                return Results.BadRequest();
            }
            var query = context.Request.Query;
            var relatedSeries = SeriesFilters.FromInput(null, query["coverOnly"] == "true", query["includeTag"], query["excludeTag"]);
            if (relatedSeries is null || !LibraryFilters.TryParse(query, out var advanced)) return Results.BadRequest();
            var hasSeriesFilter = relatedSeries.CoverOnly || relatedSeries.IncludeTags.Length > 0 || relatedSeries.ExcludeTags.Length > 0 || advanced.Active;
            if (hasSeriesFilter && view != "library") return Results.BadRequest();
            return Results.Ok(store.ReadFiles(id, offset ?? 0, limit ?? 50, seriesKey?.ToLowerInvariant(), search?.Trim() ?? "",
                volume is null ? null : BookNumbers.Canonical(volume), view, includeCoverage == true, suggestCoverage == true, fileIds, sort,
                hasSeriesFilter ? relatedSeries : null, advanced, owner));
        });

        library.MapGet("/{id:guid}/series/{key}/release-folders", (Guid id, string key, string? view, string? volume, LibraryStore store) =>
            IsSeriesKey(key) && IsCatalogView(view) && view != "unassociated" &&
            (volume is null || BookNumbers.IsNumber(volume))
                ? Results.Ok(store.ReadReleaseFolders(id, key.ToLowerInvariant(), view, volume is null ? null : BookNumbers.Canonical(volume)))
                : Results.BadRequest());

        library.MapGet("/{id:guid}/series", (Guid id, int? offset, int? limit, string? search, string? sort, bool? coverOnly, string? seriesKey, string? view, bool? includeReading, LibraryStore store, HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            var query = context.Request.Query;
            bool withSources = owner == ownerId && view == "library" && ((seriesKey == null && query["linkedWorks"] == "true") || (id == Guid.Empty && seriesKey != null));
            if (!(withSources && id == Guid.Empty) && !store.TryGetRoot(id, out _))
                return Results.NotFound();

            var filters = SeriesFilters.FromInput(search, coverOnly == true, query["includeTag"], query["excludeTag"]);
            return IsValidPage(offset, limit) && IsCatalogView(view) && filters is not null &&
                LibraryFilters.TryParse(query, out var advanced) && (!advanced.Active || view == "library") &&
                (sort is null or "title" or "recent" or "files" ||
                    (view == "library" || LibraryStore.IsIntakeView(view)) && sort is ("title-desc" or "oldest-modified" or "fewest") ||
                    view == "library" && sort is ("added" or "oldest-added") ||
                    LibraryStore.IsIntakeView(view) && sort is ("indexed" or "oldest-indexed")) &&
                (seriesKey is null || IsSeriesKey(seriesKey))
                ? Results.Ok(store.ReadSeries(id, offset ?? 0, limit ?? 50, filters, sort, seriesKey?.ToLowerInvariant(), view: view,
                    advanced: advanced, owner: owner, includeReading: includeReading == true, includeCoverRevision: view == "library", withSources: withSources))
                : Results.BadRequest();
        });

        library.MapPost("/{id:guid}/group-series", async (Guid id, IntakeGroupChange change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            var title = change.Title?.Trim();
            if (!await antiforgery.IsRequestValidAsync(context) || change.SeriesKeys is not { Length: >= 2 and <= 50 } keys
                || keys.Any(key => key is null || !IsSeriesKey(key)) || title is { Length: > 300 }
                || change.Kind is not (null or "manga" or "doujin"))
                return Results.BadRequest();
            var selected = keys.Select(key => key.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
            var target = change.TargetSeriesKey?.ToLowerInvariant();
            var libraryWork = change.LibraryWorkId?.ToLowerInvariant();
            if (libraryWork is not null && (!IsFileId(libraryWork) || target is not null ||
                !change.Confirm || change.PendingMatch is not null || change.ReviewFiles is not { Length: > 0 }))
                return Results.BadRequest(new { message = "Choose a published Library work and review all selected files before grouping." });
            if (selected.Length != keys.Length || (target is null && string.IsNullOrEmpty(title))
                || (target is not null && !selected.Contains(target, StringComparer.Ordinal))) return Results.BadRequest();

            if (change.PendingMatch is { } pending && (target is null || change.Confirm || pending.Reference is null ||
                pending.Revision is not { Length: 32 } revision || !revision.All(char.IsAsciiHexDigit))) return Results.BadRequest();
            if (!SeriesTag.TryNormalize(change.Tags, out var tags))
                return Results.BadRequest(new { message = SeriesTag.InvalidMessage });
            if (tags is not null && (!change.Confirm || target is not null || libraryWork is not null)) return Results.BadRequest();

            var draftSource = change.DraftSource;
            if (draftSource is not null && (change.Confirm || draftSource.SeriesKey is null || draftSource.Revision is null ||
                !selected.Contains(draftSource.SeriesKey, StringComparer.Ordinal) || !IsFileId(draftSource.Revision)))
                return Results.BadRequest(new { message = "Choose a current draft from the selected entries." });
            var reviewed = change.ReviewFiles;
            List<IntakeNumberingEdit>? numbering = null;
            if (change.Numbering is { } submitted)
            {
                if (change.PreviewNumbering) return Results.BadRequest();
                numbering = new(submitted.Length);
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var edit in submitted)
                {
                    if (edit is null || edit.FileId is null || !IsFileId(edit.FileId) || !ids.Add(edit.FileId)
                        || edit.Revision is not { Length: 64 } coverageRevision || !coverageRevision.All(char.IsAsciiHexDigit)
                        || edit is { Chapter: not null, Chapters: not null })
                        return Results.BadRequest(new { message = "Review the proposed chapter and volume numbers." });
                    var chapters = edit.Chapters ?? (string.IsNullOrWhiteSpace(edit.Chapter) ? [] : [edit.Chapter]);
                    if (MetadataEndpoints.NormalizeCoverage(edit.Volume, chapters) is not { } labels)
                        return Results.BadRequest(new { message = MetadataEndpoints.InvalidCoverage });
                    if (labels.Volume.Length > 0 || labels.Chapters.Length > 0)
                        numbering.Add(new(edit.FileId.ToLowerInvariant(), coverageRevision.ToLowerInvariant(),
                            labels.Volume, Chapters: labels.Chapters));
                }
            }
            if (reviewed is { } files)
            {
                if (files.Length == 0 || files.Any(file => file is null || file.SeriesKey is null || !IsSeriesKey(file.SeriesKey)
                    || file.FileId is null || !IsFileId(file.FileId) || file.ContentId is null || !IsFileId(file.ContentId)))
                    return Results.BadRequest();
                reviewed = files.Select(file => new IntakeFileReview(file.SeriesKey.ToLowerInvariant(),
                    file.FileId.ToLowerInvariant(), file.ContentId.ToLowerInvariant())).ToArray();
                if (reviewed.Select(file => file.FileId).Distinct(StringComparer.Ordinal).Count() != reviewed.Length ||
                    !reviewed.Select(file => file.SeriesKey).ToHashSet(StringComparer.Ordinal).SetEquals(selected))
                    return Results.BadRequest();
            }
            var result = store.GroupIntakeSeries(id, selected, reviewed,
                new(title ?? "", target, change.Confirm, change.Kind ?? "manga", tags, change.PendingMatch, numbering?.ToArray(), libraryWork, draftSource),
                change.PreviewNumbering);
            return IntakeReviewResponse(result);
        }).WithMetadata(new RequestSizeLimitAttribute(4 * 1024 * 1024));

        library.MapGet("/{id:guid}/intake-changes", (Guid id, LibraryStore store) => Results.Ok(store.ReadIntakeReviews(id)));
        library.MapDelete("/{id:guid}/intake-changes/{action:long}", async (Guid id, long action, string state,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || state is not ("queued" or "complete" or "review"))
                return Results.BadRequest();
            return store.DismissIntakeReview(id, action, state) ? Results.NoContent() : Results.Conflict();
        });

        library.MapGet("/{id:guid}/tags", (Guid id, LibraryStore store, HttpContext context) =>
        {
            var sources = context.Request.Query["linkedWorks"] == "true" &&
                ReaderEndpoints.TryOwner(context, out var owner) && owner == ownerId;
            return (sources && id == Guid.Empty) || store.TryGetRoot(id, out _)
                ? Results.Ok(store.ReadSeriesTags(id, sources)) : Results.NotFound();
        });

        library.MapGet("/{id:guid}/series/{seriesKey}/published-location", (Guid id, string seriesKey, LibraryStore store) =>
            !IsSeriesKey(seriesKey) ? Results.BadRequest() : store.FindPublishedSeries(id, seriesKey.ToLowerInvariant()) is { } location
                ? Results.Ok(location) : Results.NoContent());

        library.MapGet("/{id:guid}/series/{seriesKey}/cover", async (Guid id, string seriesKey, bool? highResolution, bool? localOnly,
            bool? thumbnail, LibraryStore store, ProviderArtworkService artwork, HttpContext context) =>
        {
            if (!IsSeriesKey(seriesKey)) return Results.NotFound();
            if (id == Guid.Empty && (!ReaderEndpoints.TryOwner(context, out var owner) || owner != ownerId))
                return Results.NotFound();
            var small = thumbnail == true && highResolution != true;
            var cover = store.ReadCover(id, seriesKey.ToLowerInvariant(), highResolution == true,
                localOnly == true, knownTags: KnownCoverTags(context), thumbnail: small);
            return await SeriesCoverResult(context, artwork, cover, highResolution == true, small);
        });

        library.MapGet("/{id:guid}/files/{fileId}/cover", (Guid id, string fileId, LibraryStore store, HttpContext context) =>
        {
            if (!IsFileId(fileId)) return Results.NotFound();
            var cover = store.ReadFileCover(id, fileId.ToLowerInvariant(), KnownCoverTags(context));
            return CoverResult(context, cover?.Data, cover?.ETag);
        });

        library.MapPost("/{id:guid}/scan", async (Guid id, bool? full, LibraryStore store, LibraryScanQueue scans,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }
            if (!store.TryGetRoot(id, out var root) || root is null)
            {
                return Results.NotFound();
            }
            return scans.Queue(root, full == true) is { } queued ? Results.Accepted(value: queued) : Results.Conflict();
        });

        library.MapPost("/{id:guid}/scan/{action}", async (Guid id, string action, LibraryStore store, LibraryScanQueue scans,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            if (!store.TryGetRoot(id, out var root) || root is null) return Results.NotFound();
            var accepted = action switch
            {
                "pause" or "stop" => scans.Control(id, action),
                "resume" => scans.Queue(root, resume: true) is not null,
                _ => false,
            };
            return accepted ? Results.Accepted() : Results.Conflict(new
            {
                message = "The scan changed or the folder is in use. Check its current status and try again.",
            });
        });
    }

    internal static bool IsValidPage(int? offset, int? limit) => offset is not < 0 && limit is not (< 1 or > 500);
    internal static bool IsSeriesKey(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    internal static bool IsFileId(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigit);
    private static bool IsCatalogView(string? view) => view is null or "library" or "unassociated" || LibraryStore.IsIntakeView(view);

    private static async Task<IResult> SeriesCoverResult(HttpContext context, ProviderArtworkService artwork, SeriesCoverPicture? cover, bool action, bool thumbnail)
    {
        if (cover?.ProviderUrl is not { } url || ProviderArtworkUrls.Resolve(url) is not { } source)
            return CoverResult(context, cover?.Data, cover?.ETag);
        var result = await artwork.DownloadCoverDetailed(null, source.Url, context.RequestAborted, null, source.Provider,
            priority: action ? ProviderRequestPriority.Interactive : ProviderRequestPriority.Display);
        if (thumbnail && result.Image is { } image)
        {
            var preview = image.Thumbnail();
            return CoverResult(context, preview.Data, preview.ETag);
        }
        return MetadataProviderEndpoints.ArtworkResponse(context, result);
    }

    internal static IResult IntakeReviewResponse(IntakeReviewResult result)
    {
        if (result.Error is { } problem) return Results.Conflict(new { message = problem });
        if (result.Numbering is { } numbering) return Results.Ok(numbering);
        if (result.QueuedId is { } action) return Results.Accepted(value: new { id = action });
        return Results.NoContent();
    }

    internal static bool TrySeriesKeys(string?[]? submitted, out string[] keys)
    {
        keys = [];
        if (submitted is not { Length: >= 1 and <= 5000 } || submitted.Any(key => key is null || !IsSeriesKey(key)))
            return false;
        keys = submitted.Select(key => key!.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        return keys.Length == submitted.Length;
    }

    internal static string[]? KnownCoverTags(HttpContext context)
    {
        var headers = context.Request.GetTypedHeaders();
        if (headers.IfNoneMatch.Count == 0 || headers.IfMatch.Count != 0 || headers.IfUnmodifiedSince.HasValue) return null;
        var tags = new List<string>();
        foreach (var tag in headers.IfNoneMatch)
        {
            if (tag == EntityTagHeaderValue.Any) return ["*"];
            if (tag.Tag.Value is { Length: 66 } quoted && IsSeriesKey(quoted[1..^1]))
                tags.Add(quoted[1..^1]);
        }
        return tags.Count == 0 ? null : tags.ToArray();
    }

    internal static IResult CoverResult(HttpContext context, byte[]? cover, string? entityTag = null)
    {
        context.Response.Headers.CacheControl = "private, no-cache";
        if (cover is null && entityTag is null) return Results.NotFound();
        context.Response.Headers.XContentTypeOptions = "nosniff";
        var etag = new EntityTagHeaderValue($"\"{entityTag ?? CoverCache.EntityTag(cover!)}\"");
        if (cover is null)
        {
            context.Response.GetTypedHeaders().ETag = etag;
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        return Results.File(cover, CoverCache.MediaType(cover), entityTag: etag);
    }

    private static async Task<IResult> SaveFolder(Guid? id, LibraryFolderChange change, LibraryStore store,
        HttpContext context, IAntiforgery antiforgery)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }
        try
        {
            var saved = store.SaveFolder(id, change);
            return saved is null ? Results.NotFound() : Results.Ok(saved);
        }
        catch (LibraryFolderBusyException error)
        {
            return Results.Conflict(new { message = error.Message });
        }
        catch (ArgumentException error)
        {
            return Results.BadRequest(new { message = error.Message });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Results.BadRequest(new { message = "Choose an existing folder on this server that Yomifold Server can access." });
        }
    }
}
