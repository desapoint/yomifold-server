using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record MetadataChange(string? Title, string? Kind, string? AlternateTitle, string? Summary,
    string? Status, int? TotalChapters, int? TotalVolumes, SeriesTag?[]? Tags = null, bool UseProviderTags = false,
    SeriesFileReview[]? ReviewFiles = null, string?[]? AlternateTitles = null,
    string? SummaryMarkup = null, ReviewedCoverChoice? Cover = null, string? Author = null, string? Artist = null,
    StaffCreditChange?[]? Staff = null, long? ImportRevision = null, string? DraftRevision = null, string? ProviderReview = null,
    bool ClearMetadata = false, ProviderLinkEdit?[]? ProviderLinks = null, Dictionary<string, string[]>? FieldReviews = null,
    string?[]? Genres = null, EditablePublicationFacts? PublicationFacts = null, bool ConfirmSuggestion = false, MetadataTitleVariant?[]? TitleVariants = null);
internal sealed record EditablePublicationFacts(string? Format, string? Country, int? StartYear, int? EndYear)
{
    internal bool IsValid => Format is not { Length: > 64 } && Country is not { Length: > 20 } &&
        Format?.Any(char.IsControl) != true && Country?.Any(char.IsControl) != true &&
        StartYear is not (< 1 or > 9999) && EndYear is not (< 1 or > 9999);
}
internal sealed record CoverageChange(string? ContentId, string? Volume, string[]? Chapters, bool WholeVolume = false);
internal sealed record FileCoverageChange(string? FileId, string? ContentId, string? SeriesKey, string? Revision, string? Volume, string[]? Chapters);
internal sealed record FileCoverageBatch(FileCoverageChange?[]? Changes, SeriesChapterMapRequest? SeriesMap = null);
internal sealed record ExistingMatchConfirmation(string? MetadataId, SeriesFileReview[]? ReviewFiles, long? ImportRevision, string? DraftRevision = null, bool SelectLibraryWork = false);
internal sealed record AssociationConfirmation(string? FileId, string? ContentId);

internal static class MetadataEndpoints
{
    public static void MapSeriesMetadata(this RouteGroupBuilder library)
    {
        var series = library.MapGroup("/{root:guid}/series/{seriesKey}");
        series.MapSeriesProviderLinks();
        series.MapMetadataComposition();
        series.MapGet("/metadata/local-title", (Guid root, string seriesKey, bool? published, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey) &&
            store.ReadLocalSeriesTitle(root, seriesKey.ToLowerInvariant(), published == true) is { } title
                ? Results.Ok(new { title }) : Results.NotFound());
        series.MapGet("/details", (Guid root, string seriesKey, bool? published, LibraryStore store, HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            return LibraryEndpoints.IsSeriesKey(seriesKey) && store.ReadSeriesDetails(root, seriesKey.ToLowerInvariant(), owner, published == true) is { } details
                ? Results.Ok(details) : Results.NotFound();
        });
        series.MapGet("/chapter-volume-map", (Guid root, string seriesKey, bool? published, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey) && store.ReadSeriesChapterMap(root, seriesKey.ToLowerInvariant(), published == true) is { } map
                ? Results.Ok(map) : Results.NotFound());
        series.MapGet("/coverage", (Guid root, string seriesKey, string? contentId, bool? published, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey) && IsContentId(contentId) &&
                store.ReadCoverage(root, seriesKey.ToLowerInvariant(), contentId!.ToLowerInvariant(), published == true) is { } coverage
                ? Results.Ok(coverage) : Results.NotFound());
        series.MapPost("/association", async (Guid root, string seriesKey, AssociationConfirmation change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || !IsContentId(change.FileId) || !IsContentId(change.ContentId)) return Results.BadRequest();
            return store.ConfirmFileAssociation(root, seriesKey.ToLowerInvariant(), change.FileId!.ToLowerInvariant(), change.ContentId!.ToLowerInvariant())
                ? Results.NoContent()
                : Results.Conflict(new { message = "The file or its series metadata changed. Refresh the inventory and review the association again." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        series.MapPost("/association/confirm-match", async (Guid root, string seriesKey, ExistingMatchConfirmation change,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey)
                || !IsContentId(change.MetadataId) || change.ReviewFiles is not { Length: > 0 } files
                || !SeriesFileReview.IsValid(files)) return Results.BadRequest();
            string? failure = null;
            return store.ConfirmExistingMatch(root, seriesKey.ToLowerInvariant(), change.MetadataId!.ToLowerInvariant(), files, change.ImportRevision,
                message => failure = message, change.DraftRevision, change.SelectLibraryWork)
                ? Results.NoContent()
                : Results.Conflict(new { message = failure ?? "The files or saved series changed. Refresh the inventory and review the match again." });
        }).WithMetadata(new RequestSizeLimitAttribute(1024 * 1024));
        series.MapPost("/split-file", async (Guid root, string seriesKey, AssociationConfirmation change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                !IsContentId(change.FileId) || !IsContentId(change.ContentId)) return Results.BadRequest();
            var result = store.SplitIntakeFile(root, seriesKey.ToLowerInvariant(), change.FileId!.ToLowerInvariant(), change.ContentId!.ToLowerInvariant());
            return LibraryEndpoints.IntakeReviewResponse(result);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        static IResult ProgressResponse(ProviderProgressResult result) => result switch
        {
            ProviderProgressResult.Refreshed => Results.NoContent(),
            ProviderProgressResult.Unlinked => Results.NotFound(new { message = "This series has no enabled linked metadata provider." }),
            ProviderProgressResult.NoValues => Results.NotFound(new { message = "The linked providers did not supply publication progress." }),
            ProviderProgressResult.Unavailable => Results.Json(new { message = "Could not read publication progress from linked providers." }, statusCode: 502),
            _ => Results.Conflict(new { message = "The series or its provider links changed. Reload and try again." }),
        };
        series.MapPost("/metadata/refresh-progress", async (Guid root, string seriesKey, bool? published,
            ProviderProgressSync sync, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.NotFound();
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            var (result, review) = await sync.Refresh(owner, root, seriesKey.ToLowerInvariant(), published == true, cancellationToken);
            return result switch
            {
                ProviderProgressResult.ReviewRequired => Results.Accepted(value: new { reviewId = review!.Id }),
                ProviderProgressResult.ReviewBusy => Results.Conflict(new { message = "Finish or replace the active metadata review before comparing release totals." }),
                _ => ProgressResponse(result),
            };
        });

        series.MapPut("/metadata", async (Guid root, string seriesKey, bool? published, MetadataChange change, LibraryStore store,
            MetadataAgent agent, RankedMetadataCatalog catalog, IDataProtectionProvider protection, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !SeriesFileReview.IsValid(change.ReviewFiles)) return Results.BadRequest();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !store.TryGetRoot(root, out _)) return Results.NotFound();
            if (change.Kind is not (null or "manga" or "doujin") ||
                change.Cover is { } invalidChoice && !invalidChoice.IsValid())
                return Results.BadRequest();

            if (change.PublicationFacts is { IsValid: false }) return Results.BadRequest();
            if (!SeriesTag.TryNormalize(change.Tags, out var tags) || change.UseProviderTags && tags is not null)
                return Results.BadRequest(new { message = SeriesTag.InvalidMessage });

            var title = change.Title?.Trim();
            if (string.IsNullOrEmpty(title) || title.Length > 300 || change.AlternateTitle is { Length: > 300 } ||
                change.Summary is { Length: > 6000 } || change.SummaryMarkup is { Length: > 24000 } || change.Status is { Length: > 40 } ||
                change.TotalChapters is < 1 or > 100_000 || change.TotalVolumes is < 1 or > 100_000 ||
                change.Author is { Length: > 300 } || change.Artist is { Length: > 300 } ||
                change.Author?.Any(char.IsControl) == true || change.Artist?.Any(char.IsControl) == true)
            {
                return Results.BadRequest(new { message = "Enter a title and valid totals before saving metadata." });
            }
            var alternates = change.AlternateTitles ?? (EmptyAsNull(change.AlternateTitle) is { } alternate ? [alternate] : []);
            if (alternates.Length > 32 || alternates.Any(value => value?.Trim() is not { Length: > 0 and <= 300 } name || name.Any(char.IsControl)))
                return Results.BadRequest(new { message = "Enter up to 32 alternate titles with 1–300 characters each." });

            var distinct = MetadataRefreshPlan.FilterAlternateTitles(title, alternates.Select(value => value!.Trim()));
            if (change.TitleVariants is { } variants && (variants.Length > 64 || variants.Any(item =>
                item?.Title?.Trim() is not { Length: > 0 and <= 300 } name || name.Any(char.IsControl) ||
                item.Language is { } code && (code.Length is not (2 or 3) || !code.All(char.IsAsciiLetterLower)))))
                return Results.BadRequest(new { message = "Enter valid names and languages for the alternate titles." });
            if (change.Staff is { } staff && (staff.Length > 200 || staff.Any(credit =>
                credit?.Name?.Trim() is not { Length: > 0 and <= 300 } name || name.Any(char.IsControl) ||
                credit.Role?.Trim().Length > 100 || credit.Role?.Any(char.IsControl) == true)))
                return Results.BadRequest(new { message = "Enter up to 200 staff credits with a name and an optional job for each." });
            var edited = new SeriesMetadata(title, change.Kind ?? "manga", distinct.FirstOrDefault(), EmptyAsNull(change.Summary),
                EmptyAsNull(change.Status), change.TotalChapters, change.TotalVolumes, null)
            {
                AlternateTitles = distinct,
                TitleVariants = change.TitleVariants?.OfType<MetadataTitleVariant>().Select(item =>
                    item with { Title = item.Title.Trim() }).ToArray(),
                SummaryMarkup = EmptyAsNull(change.SummaryMarkup),
                ManualAuthor = change.Author?.Trim(),
                ManualArtist = change.Artist?.Trim(),
                StaffEdits = change.Staff?.Select(credit => credit! with
                    { Name = credit.Name.Trim(), Role = EmptyAsNull(credit.Role) })
                    .DistinctBy(credit => (credit.Name.ToUpperInvariant(), credit.Role?.ToUpperInvariant())).ToArray(),
            };

            var key = seriesKey.ToLowerInvariant();
            var tokens = new Dictionary<string, MetadataReviewDocument>();
            MetadataReviewDocument ReadReview(string value)
            {
                if (value.Length > 256 * 1024) throw new JsonException();
                if (tokens.TryGetValue(value, out var savedReview)) return savedReview;
                var decoded = JsonSerializer.Deserialize<MetadataReviewDocument>(MetadataCompositionEndpoints.Protector(protection).Unprotect(value));
                if (decoded is null || decoded.Root != root || decoded.Key != key) throw new JsonException();
                return tokens[value] = decoded;
            }
            ProviderLinkEdit[]? linkEdits = null;
            var fieldReviews = new Dictionary<string, SeriesMetadata[]>();
            if (change.ProviderLinks is { Length: > 60 } || change.FieldReviews is { Count: > 17 } ||
                change.Genres is { Length: > 100 } || change.Genres?.Any(value => value?.Trim() is not { Length: > 0 and <= 100 } text || text.Any(char.IsControl)) == true)
                return Results.BadRequest();
            var genres = change.Genres?.Select(item => item!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            try
            {
                if (change.ProviderLinks is { } submitted)
                {
                    linkEdits = submitted.OfType<ProviderLinkEdit>().ToArray();
                    if (linkEdits.Length != submitted.Length || linkEdits.Select(edit => edit.Provider).Distinct().Count() != linkEdits.Length)
                        return Results.BadRequest();
                    foreach (var edit in linkEdits)
                    {
                        if (edit.Provider is not { Length: > 0 and <= 64 } || !edit.Provider.All(char.IsAsciiLetterOrDigit) ||
                            edit.Expected is { Length: > 2048 } ||
                            edit.Id is { } id && (id.Length > 2048 || edit.Review is null ||
                                ReadReview(edit.Review).Links.GetValueOrDefault(edit.Provider)?.Id != id))
                            return Results.BadRequest();
                    }
                }
                foreach (var (field, reviews) in change.FieldReviews ?? [])
                {
                    if (field.Length > 32 || reviews is not { Length: > 0 and <= 8 } || reviews.Any(item => item is null)) return Results.BadRequest();
                    var documents = reviews.Distinct().Select(ReadReview).ToArray();
                    if (!MetadataProviderSettings.AllowsSources(store.ReadMetadataProviderPreferences(), documents.SelectMany(item => item.Origins.Values)))
                        return Results.Conflict(new { message = "A provider used in this draft is disabled." });
                    fieldReviews[field] = documents.Select(item => item.Restore()).ToArray();
                }
            }
            catch (Exception error) when (error is JsonException or CryptographicException)
            {
                return Results.BadRequest(new { message = "Reopen the provider review before saving this draft." });
            }

            var metadata = edited;
            ReviewedProviderCover[]? reviewedCovers = null;
            MetadataReviewDocument? cachedReview = null;
            var attachExisting = false;
            if (change.ProviderReview is { } review)
            {
                if (review.Length > 256 * 1024)
                    return Results.BadRequest();
                try
                {
                    var reviewed = ReadReview(review);
                    if (reviewed.SuggestionRevision is not null) cachedReview = reviewed;
                    var preferences = store.ReadMetadataProviderPreferences();
                    if (!MetadataProviderSettings.AllowsSources(preferences, reviewed.Origins.Values.Concat(reviewed.Staff.Select(credit => credit.Origin))))
                        return Results.Conflict(new { message = "A provider in this draft is disabled. Review metadata again to choose active sources." });
                    var planned = reviewed.Restore();
                    metadata = MetadataRefreshPlan.EditComposition(planned, edited, tags);
                    attachExisting = published != true && linkEdits is null && fieldReviews.Count == 0 &&
                        !change.ClearMetadata && change.PublicationFacts is null && genres is null &&
                        MetadataRefreshPlan.SameReading(planned, metadata);
                    reviewedCovers = reviewed.Covers;
                    if (linkEdits is not null)
                        metadata = metadata with { ProviderIdentities = null };
                }
                catch (Exception error) when (error is JsonException or CryptographicException)
                {
                    return Results.BadRequest(new { message = "Reopen the provider review before saving this draft." });
                }
            }
            PreparedSeriesCover? cover = null;
            if (change.Cover is { } selection)
            {
                if (selection.Source is { } coverSource && !MetadataProviderSettings.IsEnabled(store, coverSource)) return Results.NotFound();
                if (selection is { Kind: "provider", Source: { } provider, Id: { } coverId })
                {
                    var identity = new ProviderIdentity(provider, coverId);
                    var edit = linkEdits?.FirstOrDefault(item => item.Provider == provider);
                    var reviewLink = change.ProviderReview is { } reference ? tokens.GetValueOrDefault(reference)?.Links.GetValueOrDefault(provider)?.Id : null;
                    var currentLink = store.ReadSeriesProviderLinks(root, key, published == true)?.Links
                        .FirstOrDefault(item => item.Provider == provider)?.Id;
                    var effective = edit is null ? linkEdits is null ? reviewLink ?? currentLink : currentLink : edit.Id;
                    if (effective != coverId)
                        return Results.Conflict(new { message = "The provider link for this cover changed. Choose a cover again." });
                    var verified = reviewedCovers?.FirstOrDefault(item => item.Provider == provider && item.Id == coverId);
                    if (verified is null && edit?.Review is { } linkReview)
                        verified = tokens.GetValueOrDefault(linkReview)?.Covers?.FirstOrDefault(item => item.Provider == provider && item.Id == coverId);
                    if (verified is null)
                    {
                        try { verified = await ProviderCoverEndpoints.Read(catalog, identity, cancellationToken); }
                        catch (MetadataLookupException lookupError) { return MetadataProviderEndpoints.LookupFailure(lookupError); }
                    }
                    reviewedCovers = verified is null ? [] : [verified];
                }
                var preparation = await selection.Prepare(agent, cancellationToken, reviewedCovers);
                if (preparation.Error is { } error) return error;
                cover = preparation.Cover;
            }

            if (change.ConfirmSuggestion && (cachedReview is null || linkEdits is not null ||
                fieldReviews.Count > 0 || change.ClearMetadata || !MetadataRefreshPlan.SameReading(cachedReview.Restore(), metadata)))
                return Results.BadRequest(new { message = "Review the changed fields in the metadata editor before saving." });
            if (tags is not null) metadata = metadata with { ManualTags = tags };
            string? failure = null;
            return store.SaveMetadata(root, seriesKey.ToLowerInvariant(), metadata, published == true, change.UseProviderTags,
                change.ReviewFiles, cover, change.ImportRevision, change.DraftRevision, composedReview: change.ProviderReview is not null, clearMetadata: change.ClearMetadata,
                linkEdits: linkEdits, fieldReviews: fieldReviews, genres: genres, publicationFacts: change.PublicationFacts,
                suggestionRevision: cachedReview?.SuggestionRevision, suggestionProviders: cachedReview?.SuggestionProviders,
                attachExisting: change.ConfirmSuggestion || attachExisting, reportFailure: message => failure = message) is { } saved
                ? Results.Ok(saved) : failure is not null
                    ? Results.Conflict(new { message = failure }) : change.ProviderReview is not null || linkEdits is { Length: > 0 }
                    ? Results.Conflict(new { message = "The series changed or a provider ID is already linked to another Library series." })
                    : change.ImportRevision is not null
                    ? Results.Conflict(new { message = "Import or the reviewed files changed. Refresh Import and review the draft again." })
                    : cover is not null
                    ? Results.Conflict(new { message = "The reviewed files or cover changed. Refresh the inventory and review again." })
                    : change.ReviewFiles is not null
                        ? Results.Conflict(new { message = "The reviewed files changed. Refresh the inventory and review the files again." })
                        : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024));

        series.MapPut("/coverage", async (Guid root, string seriesKey, CoverageChange change, bool? published, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.NotFound();

            if (!IsContentId(change.ContentId) || NormalizeCoverage(change.Volume, change.Chapters) is not { } labels ||
                change.WholeVolume && (labels.Volume.Length == 0 || labels.Chapters.Length != 0))
            {
                return Results.BadRequest(new { message = InvalidCoverage });
            }

            return store.SaveCoverage(root, seriesKey.ToLowerInvariant(), change.ContentId!.ToLowerInvariant(),
                labels.Volume, labels.Chapters, change.WholeVolume, published == true) ? Results.NoContent() : Results.NotFound();
        }).WithMetadata(new RequestSizeLimitAttribute(16 * 1024));
    }

    public static void MapFileCoverage(this RouteGroupBuilder library)
    {
        library.MapPut("/{root:guid}/file-coverage", async (Guid root, bool? published, FileCoverageBatch batch, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery, MangaDexMetadataProvider mangaDex, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || batch.Changes is not { Length: <= 10000 } changes ||
                changes.Length == 0 && batch.SeriesMap?.Entries is null)
                return Results.BadRequest();

            var edits = new List<FileCoverageEdit>(changes.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in changes)
            {
                if (change is null || !IsContentId(change.FileId) || !IsContentId(change.ContentId) ||
                    change.SeriesKey is null || !LibraryEndpoints.IsSeriesKey(change.SeriesKey) ||
                    change.Revision is not { Length: 64 } revision || !revision.All(char.IsAsciiHexDigit) ||
                    !seen.Add(change.ContentId!))
                    return Results.BadRequest();
                if (NormalizeCoverage(change.Volume, change.Chapters) is not { } labels)
                    return Results.BadRequest(new { message = InvalidCoverage });

                edits.Add(new(change.FileId!.ToLowerInvariant(), change.ContentId!.ToLowerInvariant(), change.SeriesKey.ToLowerInvariant(),
                    revision.ToLowerInvariant(), labels.Volume, labels.Chapters));
            }
            SeriesChapterMapEdit? map = null;
            if (batch.SeriesMap is { } requested)
            {
                if (requested.SeriesKey is not { } seriesKey || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                    !Guid.TryParseExact(requested.ProviderId, "D", out var provider) || provider == Guid.Empty)
                    return Results.BadRequest();
                seriesKey = seriesKey.ToLowerInvariant();
                var providerId = provider.ToString("D");
                if (store.ReadSeriesChapterMap(root, seriesKey, published == true)?.ProviderId != providerId)
                    return Results.Conflict(new { message = "The MangaDex link changed. Refresh the map and review the assignments again." });

                ChapterVolume[]? verified = null;
                if (requested.Entries is { } entries)
                {
                    if (entries.Length > 10000 || entries.Any(entry => entry is null || entry.Chapter is null || entry.Volume is null ||
                        !BookNumbers.IsNumber(entry.Chapter) || !BookNumbers.IsNumber(entry.Volume)))
                        return Results.BadRequest();
                    if (!MetadataProviderSettings.IsEnabled(store, mangaDex.Id))
                        return Results.Conflict(new { message = "Enable MangaDex before refreshing its chapter and volume map." });
                    try
                    {
                        verified = await mangaDex.ReadChapterVolumes(provider, cancellationToken);
                    }
                    catch (MetadataLookupException error)
                    {
                        return MetadataProviderEndpoints.LookupFailure(error);
                    }
                    var reviewed = entries.Select(entry => new ChapterVolume(BookNumbers.Canonical(entry!.Chapter), BookNumbers.Canonical(entry.Volume)))
                        .OrderBy(entry => entry.Chapter, StringComparer.Ordinal);
                    if (!verified.SequenceEqual(reviewed))
                        return Results.Conflict(new { message = "The MangaDex chapter map changed. Refresh the map and review the assignments again." });
                }
                map = new(seriesKey, providerId, verified);
            }

            return store.SaveFileCoverage(root, edits, published == true, map) ? Results.NoContent() :
                Results.Conflict(new { message = "A release or its coverage changed. Refresh the file list and review the batch again." });
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));
    }

    private const string InvalidCoverage = "Enter up to 500 chapter labels, such as 1-12, 5.5, Extra: Afterword or 2:7 for volume 2, chapter 7.";

    private static (string Volume, SeriesChapter[] Chapters)? NormalizeCoverage(string? input, string[]? chapters)
    {
        var volume = input?.Trim() ?? "";
        if (volume.Length > 0 && !BookNumbers.IsNumber(volume) || chapters is null || chapters.Length > 500) return null;
        if (volume.Length > 0) volume = BookNumbers.Canonical(volume);
        var assignments = new HashSet<SeriesChapter>();
        foreach (var entry in chapters)
        {
            if (entry is null) return null;
            var pieces = entry.Split(':', 2, StringSplitOptions.TrimEntries);
            var hasVolume = pieces.Length == 2 && BookNumbers.IsNumber(pieces[0]);
            var assignedVolume = hasVolume ? BookNumbers.Canonical(pieces[0]) : volume;
            if (BookNumbers.ExpandChapters([hasVolume ? pieces[1] : entry]) is not { } expanded) return null;
            foreach (var label in expanded)
            {
                assignments.Add(new(assignedVolume, label));
                if (assignments.Count > 500) return null;
            }
        }
        return (volume, assignments.ToArray());
    }

    private static string? EmptyAsNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static bool IsContentId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);
}
