using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace MangaOrganizer.Server;

internal static class ReaderEndpoints
{
    private static readonly SemaphoreSlim StartupCatalogReads = new(2);
    private sealed record StartupCatalog(ReaderSource Source, ReaderSeries? Series, ReaderPreferences Preferences);
    internal sealed record SeriesPreferenceChange([property: JsonRequired] ReaderSettings? Settings);
    internal sealed record SeriesProfileChange(string? Profile, ReaderSettings? Settings = null);

    public static void MapReader(this RouteGroupBuilder api)
    {
        var reader = api.MapGroup("/reader").RequireAuthorization();
        reader.MapMappedReader();

        reader.MapGet("/resume", (HttpContext context, LibraryStore store) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            return store.ReadResume(owner) is { } resume ? Results.Ok(resume) : Results.NoContent();
        });

        reader.MapGet("/recent", (HttpContext context, LibraryStore store) =>
            TryOwner(context, out var owner) ? Results.Ok(store.ReadRecentReads(owner)) : Results.Unauthorized());

        reader.MapGet("/preferences", (HttpContext context, LibraryStore store) => TryOwner(context, out var owner)
            ? Results.Ok(new { Defaults = store.ReadReaderDefaults(owner) }) : Results.Unauthorized());

        reader.MapPut("/preferences", async (ReaderSettings settings, HttpContext context, IAntiforgery antiforgery, LibraryStore store) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !settings.IsValid()) return Results.BadRequest();
            store.SaveReaderDefaults(owner, settings);
            return Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        reader.MapGet("/profiles", (HttpContext context, LibraryStore store) => TryOwner(context, out var owner)
            ? Results.Ok(store.ReadReaderProfiles(owner)) : Results.Unauthorized());

        reader.MapPut("/profiles/{profile}", async (string profile, SeriesPreferenceChange change, HttpContext context,
            IAntiforgery antiforgery, LibraryStore store) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !ReaderProfiles.IsNamed(profile)
                || change.Settings is { } settings && !settings.IsValid()) return Results.BadRequest();
            store.SaveNamedReaderProfile(owner, profile, change.Settings);
            return Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        reader.MapGet("/{contentId}", async (string contentId, string? file, Guid? root, string? series, bool? preview, bool? continuity,
            string? chapter, string? volume, string? fromContent, int? fromPage, string? fromManifest, bool? deferDiscovery,
            bool? bounded, string? release, string? node, string? fallbackWindow, bool? useReleasePreference, bool? startRelease,
            bool? includeInitialPage, HttpContext context,
            LibraryStore store, BookReader books, ReaderProfileDetector detector, CancellationToken cancellationToken) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!TryContentId(contentId, out var content)) return Results.NotFound();
            var request = preview != true && (bounded == true || release is not null)
                ? new ReaderWindowRequest(chapter, volume, release, node) : null;
            if (request?.IsValid() == false || fallbackWindow is not null && !ReleaseLayout.IsId(fallbackWindow, 32))
                return Results.BadRequest();
            var initialProgress = includeInitialPage == true && preview != true && request is null && chapter is null &&
                fromContent is null && fromPage is null && fromManifest is null && fallbackWindow is null &&
                (volume is null || BookNumbers.IsNumber(volume)) ? store.ReadProgress(owner, content) : null;
            Task<StartupCatalog?>? startup = null;
            var book = books.Open(content, cancellationToken, file, root, series,
                initialPage: initialProgress?.PageIndex, prepare: source =>
                {
                    // Overlap read-only catalog work with verification, with a bound on concurrent reads.
                    if (startup is null && StartupCatalogReads.Wait(0))
                        startup = Task.Run<StartupCatalog?>(() =>
                        {
                            try
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                return new(source, store.ReadReaderSeries(source, content, owner), store.ReadReaderPreferences(owner, source));
                            }
                            catch (SqliteException) { return null; }
                            finally { StartupCatalogReads.Release(); }
                        });
                });
            if (book is null)
            {
                if (startup is not null) await startup;
                return Unavailable();
            }
            var workKey = preview == true ? null : store.PublishedReaderDetectionKey(book.Source);
            if (workKey is not null) detector.Check(workKey, cancellationToken);
            ReaderContinuity? readingContinuity = null;
            if (continuity == true && preview != true && request?.Release is null && fallbackWindow is null)
            {
                if (chapter is not null && !BookNumbers.IsChapter(chapter) || volume is not null && !BookNumbers.IsNumber(volume) ||
                    fromContent is not null && !TryContentId(fromContent, out _) || fromPage < 0 ||
                    fromManifest is not null && (fromManifest.Length != 64 || !fromManifest.All(char.IsAsciiHexDigit))) return Results.BadRequest();
                // An explicit chapter or edition switch needs its starting page before the reader opens.
                var discoverBeforeOpening = deferDiscovery != true || chapter is not null || fromContent is not null;
                readingContinuity = books.ReadContinuity(book, content, owner,
                    chapter is null ? null : BookNumbers.ChapterLabel(chapter), volume is null ? null : BookNumbers.Canonical(volume),
                    fromContent?.ToLowerInvariant(), fromPage, cancellationToken, discover: discoverBeforeOpening,
                    fromManifest: fromManifest?.ToLowerInvariant());
            }

            var switchPosition = fromContent is not null && fromPage is >= 0 && fromManifest is not null &&
                TryContentId(fromContent, out var origin) && fromManifest.Length == 64 && fromManifest.All(char.IsAsciiHexDigit)
                ? new PhysicalReleasePage(origin, fromManifest.ToLowerInvariant(), fromPage.Value) : null;
            var policy = useReleasePreference == true && preview != true && release is null && fallbackWindow is null
                ? store.ReadReleasePolicy(owner, book.Source.RootId, book.Source.SeriesKey) : null;
            var preference = policy?.ReleaseId;
            var readingRequest = request;
            ReaderWindow? originalChapter = null;
            if (preference is not null)
            {
                if (request is null)
                {
                    var last = store.ReadReleaseResume(owner, book.Source.RootId, book.Source.SeriesKey, preference);
                    readingRequest = new(null, null, preference, last?.Node);
                    if (last?.Completed == true && books.ResolveReaderWindow(book, content, readingRequest, cancellationToken) is { } completed &&
                        completed.Revision == last.MappingRevision && books.NextLayoutWindow(completed)?.Node is { } next)
                        readingRequest = readingRequest with { Node = next };
                }
                else if ((originalChapter = books.ResolveReaderWindow(book, content, request, cancellationToken)) is { } original &&
                    books.FindReleaseMatch(book, content, request, original.Pages[0].Physical, preference, cancellationToken) is { } preferred)
                {
                    readingRequest = preferred.Window.Route;
                    if (preferred.ExactIndex is { } index && (store.ReadMappedReading(owner, preferred.Window.Id) is not { } resumed ||
                        Array.FindIndex(preferred.Window.Pages, page => page.Physical == resumed.Page.Physical) < index))
                        switchPosition = preferred.Window.Pages[index].Physical;
                }
            }
            var opening = ReaderMappedEndpoints.Open(books, store, book, content, owner, readingRequest,
                preview == true ? null : fallbackWindow, readingContinuity, switchPosition, cancellationToken, initialProgress);
            string? fallbackRelease = null;
            if (preference is not null && opening.Window?.Route.Release != preference)
            {
                if (originalChapter is not null && books.FindCompleteReleaseFallback(book, content, originalChapter, policy!, cancellationToken) is { } substitute)
                {
                    var fallback = ReaderMappedEndpoints.Open(books, store, book, content, owner, substitute.Route,
                        null, null, null, cancellationToken);
                    if (fallback.Window is not null)
                    {
                        opening = fallback;
                        fallbackRelease = store.ReadReleaseLayout(book.Source.RootId, book.Source.SeriesKey, substitute.Route.Release!, null)?.Layout.Name;
                    }
                }
                if (fallbackRelease is null && readingRequest != request && opening.Window is null)
                    opening = ReaderMappedEndpoints.Open(books, store, book, content, owner, request, null, readingContinuity, null, cancellationToken);
            }
            if (startRelease == true && opening.Window?.Route.Release is not null)
                opening = opening with { Progress = opening.Progress with { PageIndex = 0, Completed = false, ScrollOffset = null }, CanFinishFromResume = false };
            if (preview != true && workKey is not null)
                opening = ReaderMappedEndpoints.ApplyPageVisibility(books, book, content, opening, cancellationToken);
            var window = opening.Window;
            var physicalPages = opening.Pages ?? book.Pages;
            var continuityResult = window is null && !opening.Fallback ? readingContinuity : null;
            ReaderOpeningImage? initialImage = null;
            if (book.InitialPage is { } first && physicalPages.Count > 0)
            {
                var initialIndex = Math.Clamp(continuityResult?.Resume?.PageIndex ?? continuityResult?.ChapterEntryPage ??
                    opening.Progress.PageIndex, 0, physicalPages.Count - 1);
                var initialLocation = window?.Pages[initialIndex].Physical;
                if (initialLocation is null ? first.Index == initialIndex : initialLocation.ContentId == content &&
                    initialLocation.Manifest == book.Manifest.Fingerprint && initialLocation.Index == first.Index)
                    initialImage = new(initialIndex, first.Image.MediaType, first.Image.Bytes);
            }
            if (initialImage is not null) context.Response.Headers.CacheControl = "no-store";
            var catalog = startup is null ? null : await startup;
            var mapping = window is null ? null : new
            {
                window.Id, window.Revision, window.Label, window.Route.Chapter, window.Route.Volume,
                window.Route.Release, window.Route.Node, window.Route.ReviewedWhole, CanonicalChapterId = window.Canonical,
                opening.CanFinishFromResume,
                PhysicalFirstPage = window.Sequence is null ? (int?)window.First : null,
                Endpoint = $"/api/reader/{content}/mapped/{window.Revision}",
                Query = QueryString.Create(new Dictionary<string, string?>
                {
                    ["file"] = book.Source.FileId, ["root"] = book.Source.RootId.ToString(), ["series"] = book.Source.SeriesKey,
                    ["chapter"] = window.Route.Chapter, ["volume"] = window.Route.Volume, ["release"] = window.Route.Release,
                    ["node"] = window.Route.Node,
                    ["reviewedWhole"] = window.Route.ReviewedWhole ? "true" : null,
                }.Where(part => part.Value is not null)).Value,
            };
            return Results.Ok(new
            {
                book.Title,
                PageCount = physicalPages.Count,
                BookReader.PageRevision,
                ManifestFingerprint = book.Manifest.Fingerprint,
                PageSizes = physicalPages.Select(page => new { page.Width, page.Height }),
                Progress = opening.Progress,
                Continuity = continuityResult,
                InitialPage = initialImage,
                Mapping = mapping,
                MappingFallback = opening.Fallback,
                PreferredReleaseUnavailable = preference is not null && window?.Route.Release != preference && fallbackRelease is null,
                FallbackRelease = fallbackRelease,
                FallbackReturnRelease = fallbackRelease is not null ? preference : null,
                Series = catalog?.Source == book.Source ? catalog.Series : store.ReadReaderSeries(book.Source, content, owner),
                Preferences = catalog?.Source == book.Source ? catalog.Preferences : store.ReadReaderPreferences(owner, book.Source),
                CanSaveProfile = workKey is not null,
                File = new
                {
                    Id = book.Source.FileId,
                    book.Source.RootId,
                    book.Source.SeriesKey,
                    book.Source.RootPath,
                    book.Source.RelativePath,
                    book.Source.Size,
                    book.Source.ModifiedAt,
                    Format = Path.GetExtension(book.Title).TrimStart('.').ToUpperInvariant(),
                    Sha256 = Convert.ToHexStringLower(book.Source.Hash),
                },
            });
        });

        reader.MapGet("/{contentId}/continuity", (string contentId, string file, Guid root, string series, string manifest,
            HttpContext context, BookReader books, CancellationToken cancellationToken) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!TryContentId(contentId, out var content)) return Results.NotFound();
            var book = books.Open(content, cancellationToken, file, root, series, root);
            if (book is null || book.Source.FileId != file || book.Source.SeriesKey != series) return Unavailable();
            if (book.Manifest.Fingerprint != manifest) return Results.Conflict();
            var continuity = books.ReadContinuity(book, content, owner, null, null, null, null, cancellationToken, resolvePosition: false);
            return Results.Ok(continuity.Chapters);
        });

        reader.MapPut("/{contentId}/preferences", async (string contentId, string? file, Guid? root, string? series,
            SeriesPreferenceChange change, HttpContext context, IAntiforgery antiforgery, LibraryStore store, BookReader books,
            CancellationToken cancellationToken) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || change.Settings is { } settings && !settings.IsValid())
                return Results.BadRequest();
            if (!TryContentId(contentId, out var content)) return Results.NotFound();
            if (books.Open(content, cancellationToken, file, root, series) is not { } book) return Unavailable();
            if (file is not null && !string.Equals(file, book.Source.FileId, StringComparison.OrdinalIgnoreCase)
                || root is not null && root != book.Source.RootId
                || series is not null && !string.Equals(series, book.Source.SeriesKey, StringComparison.OrdinalIgnoreCase)) return Unavailable();
            return Results.Ok(store.SaveSeriesReaderPreferences(owner, book.Source, change.Settings));
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        reader.MapGet("/{contentId}/releases", (string contentId, string? file, Guid? root, string? series, string? volume,
            string? chapter, bool? preview, HttpContext context, LibraryStore store, BookReader books, CancellationToken cancellationToken) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!TryContentId(contentId, out var content)) return Results.NotFound();
            if (volume is not null && !BookNumbers.IsNumber(volume) || chapter is not null && !BookNumbers.IsChapter(chapter))
                return Results.BadRequest();
            if (books.Open(content, cancellationToken, file, root, series) is not { } book) return Unavailable();
            var options = store.ReadReaderReleases(book.Source, content, owner,
                volume is null ? null : BookNumbers.Canonical(volume), chapter is null ? null : BookNumbers.ChapterLabel(chapter), preview != true);
            var layouts = preview == true ? [] : store.ReadReaderLayoutChoices(book.Source.RootId, book.Source.SeriesKey);
            return Results.Ok(options with { Layouts = layouts, Policy = preview == true ? null :
                store.ReadReleasePolicy(owner, book.Source.RootId, book.Source.SeriesKey) });
        });

        reader.MapGet("/{contentId}/release-switch", (string contentId, string file, Guid root, string series, string target,
            string? release, string? node, string? chapter, string? volume, string fromContent, string fromManifest, int fromPage,
            HttpContext context, LibraryStore store, BookReader books, CancellationToken cancellation) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!TryContentId(contentId, out var content) || !ReleaseLayout.IsId(file, 32) || !LibraryEndpoints.IsSeriesKey(series) ||
                !ReleaseLayout.IsId(target, 32) || !ReleaseLayout.IsId(fromContent, 32) || !ReleaseLayout.IsId(fromManifest, 64) || fromPage < 0)
                return Results.BadRequest();
            var origin = release is null && chapter is null ? null : new ReaderWindowRequest(chapter, volume, release, node);
            if (origin?.IsValid() == false || !store.IsLayoutSource(root, series.ToLowerInvariant(), file, content) ||
                books.Open(content, cancellation, file, root, series, root) is not { } book || book.Source.FileId != file)
                return Results.NotFound();
            return ReviewReleaseSwitch(owner, book, content, origin, new(fromContent, fromManifest, fromPage), target, store, books, cancellation);
        });

        reader.MapGet("/{contentId}/next", (string contentId, string? file, Guid? root, string? series, bool? preview,
            HttpContext context, LibraryStore store, BookReader books, CancellationToken cancellationToken) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!TryContentId(contentId, out var content)) return Results.NotFound();
            if (books.Open(content, cancellationToken, file, root, series) is not { } book) return Unavailable();

            foreach (var candidate in store.ReadContinuations(book.Source, content, owner, published: preview != true))
            {
                var next = books.Open(candidate.ContentId, cancellationToken, candidate.FileId, candidate.RootId, candidate.SeriesKey);
                if (next?.Source.FileId == candidate.FileId) return Results.Ok(candidate);
            }
            return Results.NoContent();
        });

        reader.MapGet("/{contentId}/ending", (string contentId, string? file, Guid? root, string? series, bool? preview,
            HttpContext context, LibraryStore store, BookReader books, CancellationToken cancellationToken) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!TryContentId(contentId, out var content)) return Results.NotFound();
            if (books.Open(content, cancellationToken, file, root, series) is not { } book) return Unavailable();
            var source = book.Source;
            return Results.Ok(store.ReadReaderEnding(source.RootId, source.SeriesKey, source.FileId, content, owner, preview != true,
                candidate => books.Open(candidate.ContentId, cancellationToken, candidate.FileId, candidate.RootId, candidate.SeriesKey)
                    ?.Source.FileId == candidate.FileId));
        });

        reader.MapGet("/{contentId}/pages/{index:int}", (string contentId, int index, string? revision, HttpContext context,
            BookReader books, LibraryStore store, CancellationToken cancellationToken) =>
            ReadPage(context, books, store, contentId, index, revision, cancellationToken));

        reader.MapPut("/{contentId}/progress", async (string contentId, string? file, Guid? root, string? series,
            ReadingChange change, HttpContext context, IAntiforgery antiforgery,
            LibraryStore store, BookReader books, CancellationToken cancellationToken) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            if (!TryContentId(contentId, out var content)) return Results.NotFound();
            if (change.UpdateId == Guid.Empty || change.BaseRevision < 0 || change.PageIndex < 0 || change.ScrollOffset is < 0 or > 1000)
                return Results.BadRequest();
            var page = books.Page(content, change.PageIndex, cancellationToken, out var pageCount, out var manifest);
            if (pageCount is not { } count || manifest is null) return Unavailable();
            if (change.ExpectedManifest is { } expected && expected != manifest) return Results.Conflict(store.ReadProgress(owner, content));
            if (change.PageIndex >= count || change.FinishBoundary && (change.Completed != true || change.PageIndex != count - 1))
                return Results.BadRequest();
            if (page is null) return Unavailable();

            ReaderBook? release = null;
            ChapterSpan[]? chapters = null;
            if (file is not null && root is { } releaseRoot &&
                (books.HasManifestChapterFolders(content) || store.ReadChapterAlignments(content).Count > 0))
            {
                release = books.Open(content, cancellationToken, file, releaseRoot, series, releaseRoot);
                if (release?.Source.FileId == file)
                    chapters = books.ReadContinuity(release, content, owner, null, null, null, null, cancellationToken,
                        discover: false, resolvePosition: false).Chapters;
            }
            var result = store.SaveProgress(owner, content, change, count, manifest, release?.Source, chapters);
            return result.Conflict ? Results.Conflict(result.Progress) : Results.Ok(result.Progress);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    private sealed record ReaderOpeningImage(int Index, string MediaType, byte[] Bytes);

    public static void MapSeriesReaderProfiles(this RouteGroupBuilder library)
    {
        var policy = library.MapGroup("/{root:guid}/series/{seriesKey}/release-policy");
        policy.MapGet("", (Guid root, string seriesKey, LibraryStore store, HttpContext context) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            return LibraryEndpoints.IsSeriesKey(seriesKey) && store.ReadReleasePolicy(owner, root, seriesKey.ToLowerInvariant()) is { } saved
                ? Results.Ok(saved) : Results.NotFound();
        });
        policy.MapPut("", async (Guid root, string seriesKey, ReaderReleasePolicy change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) || !change.IsValid())
                return Results.BadRequest();
            return store.SaveReleasePolicy(owner, root, seriesKey.ToLowerInvariant(), change)
                ? Results.NoContent() : Results.Conflict(new { message = "Select a saved release with reading pages." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        var series = library.MapGroup("/{root:guid}/series/{seriesKey}/reader-profile");
        series.MapGet("", (Guid root, string seriesKey, LibraryStore store, HttpContext context) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.BadRequest();
            return store.ReadSeriesReaderProfile(root, seriesKey.ToLowerInvariant(), owner) is { } profile
                ? Results.Ok(profile) : Results.NotFound();
        });
        series.MapPut("", async (Guid root, string seriesKey, SeriesProfileChange change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || (change.Profile == "custom" ? change.Settings?.IsValid() != true :
                    change.Settings is not null || change.Profile is not ("automatic" or "default") && !ReaderProfiles.IsNamed(change.Profile)))
                return Results.BadRequest();
            return store.SaveSeriesReaderProfile(root, seriesKey.ToLowerInvariant(), owner, change.Profile!, change.Settings) is { } preferences
                ? Results.Ok(preferences) : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    internal static IResult ReviewReleaseSwitch(Guid owner, ReaderBook book, string content, ReaderWindowRequest? origin,
        PhysicalReleasePage position, string target, LibraryStore store, BookReader books, CancellationToken cancellation,
        ReaderWindow? verifiedOrigin = null)
    {
        var exact = books.FindReleaseMatch(book, content, origin, position, target, cancellation, verifiedOrigin);
        if (exact is not null)
            return Results.Ok(new { Status = exact.ExactIndex.HasValue ? "exact" : "equivalent", exact.Window.Label,
                exact.Window.Route.Node, CanResume = store.ReadMappedReading(owner, exact.Window.Id) is { } saved &&
                    exact.Window.Pages.Any(page => page.Physical == saved.Page.Physical),
                Position = exact.ExactIndex is { } index ? exact.Window.Pages[index].Physical : null });
        return books.ResolveReaderWindow(book, content, new(null, null, target, null), cancellation) is { } start &&
            books.ReadWindowPages(start, cancellation) is not null
            ? Results.Ok(new { Status = "unmatched", start.Label, start.Route.Node, CanResume = false, Position = (PhysicalReleasePage?)null })
            : Results.Conflict(new { message = "The selected release is unavailable." });
    }

    internal static bool TryOwner(HttpContext context, out Guid owner) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out owner);

    internal static IResult ReadReleasePage(HttpContext context, BookReader books, LibraryStore store, ReleaseSequenceKey key,
        int index, CancellationToken cancellationToken)
    {
        if (store.ReadReleasePosition(key, index) is not { } position) return Results.NotFound();
        if (position.Occurrence is { } occurrence) context.Response.Headers["X-Reader-Occurrence"] = occurrence;
        var page = position.Page;
        return ReadPage(context, books, store, page.ContentId, page.Index, null, cancellationToken,
            publishedRoot: key.Root, virtualManifest: page.Manifest);
    }

    internal static IResult ReadPage(HttpContext context, BookReader books, LibraryStore store, string contentId,
        int index, string? revision, CancellationToken cancellationToken, Guid? publishedRoot = null, string? virtualManifest = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!TryContentId(contentId, out var content) || index < 0) return Results.NotFound();
        if (virtualManifest is not null && !books.MatchesIndexedPage(content, virtualManifest, index)) return Unavailable();

        var currentRevision = BookReader.PageRevision;
        var cacheKey = virtualManifest is null ? $"{content}-{currentRevision}-{index}" : $"{content}-{currentRevision}-{index}-{virtualManifest}";
        var tag = new EntityTagHeaderValue($"\"{cacheKey}\"", isWeak: true);
        var request = context.Request.GetTypedHeaders();
        var matches = request.IfNoneMatch.Any(candidate => candidate == EntityTagHeaderValue.Any || candidate.Compare(tag, useStrongComparison: false));
        var delivery = new ReaderPageDelivery(content, currentRevision, index);
        var delivered = store.WasReaderPageDelivered(delivery);
        if (matches && delivered && request.IfMatch.Count == 0)
        {
            if (!books.VerifyArchive(content, cancellationToken, publishedRoot)) return Unavailable();
            SetPageCacheHeaders(context, revision, currentRevision);
            context.Response.GetTypedHeaders().ETag = tag;
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        var page = books.Page(content, index, cancellationToken, out var pageCount, out _, publishedRoot,
            expectedManifest: virtualManifest);
        if (page is null) return index >= pageCount ? Results.NotFound() : Unavailable();
        // The file result can also return 304 after decoding, even if a queued delivery record was lost.
        if (matches && !books.VerifyArchive(content, cancellationToken, publishedRoot)) return Unavailable();
        if (!delivered) store.ReaderPageDeliveries.TryEnqueue(delivery);
        SetPageCacheHeaders(context, revision, currentRevision);
        return Results.File(page.Bytes, page.MediaType, entityTag: tag);
    }

    private static void SetPageCacheHeaders(HttpContext context, string? revision, int currentRevision)
    {
        context.Response.Headers.CacheControl = revision == currentRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ? "private, max-age=86400, immutable" : "private, no-cache";
        context.Response.Headers.XContentTypeOptions = "nosniff";
    }

    internal static bool TryContentId(string value, out string content)
    {
        content = value.ToLowerInvariant();
        return value.Length == 32 && value.All(char.IsAsciiHexDigit);
    }

    internal static IResult Unavailable() => Results.Json(new
    {
        message = "This file is unavailable, changed, or has no supported image pages. Check the file and rescan its folder.",
    }, statusCode: StatusCodes.Status422UnprocessableEntity);
}
