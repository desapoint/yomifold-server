using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record MetadataChange(int? ProviderId, string? Title, string? Kind, string? AlternateTitle, string? Summary,
    string? Status, int? TotalChapters, int? TotalVolumes, bool UseEditedFields = false, SeriesTag?[]? Tags = null, bool UseProviderTags = false,
    bool RemoveAniListLink = false, int? ExpectedAniListId = null, SeriesFileReview[]? ReviewFiles = null, string?[]? AlternateTitles = null,
    string? SummaryMarkup = null, ReviewedCoverChoice? Cover = null, string? Author = null, string? Artist = null,
    StaffCreditChange?[]? Staff = null, long? ImportRevision = null, string? DraftRevision = null, string? ProviderReview = null,
    bool ClearMetadata = false, ProviderLinkEdit?[]? ProviderLinks = null, Dictionary<string, string[]>? FieldReviews = null,
    string?[]? Genres = null, EditablePublicationFacts? PublicationFacts = null, bool ConfirmSuggestion = false);
internal sealed record EditablePublicationFacts(string? Format, string? Country, int? StartYear, int? EndYear)
{
    internal bool IsValid => Format is not { Length: > 64 } && Country is not { Length: > 20 } &&
        Format?.Any(char.IsControl) != true && Country?.Any(char.IsControl) != true &&
        StartYear is not (< 1 or > 9999) && EndYear is not (< 1 or > 9999);
}
internal sealed record CoverageChange(string? ContentId, string? Volume, string[]? Chapters, bool WholeVolume = false);
internal sealed record FileCoverageChange(string? FileId, string? ContentId, string? SeriesKey, string? Revision, string? Volume, string[]? Chapters);
internal sealed record FileCoverageBatch(FileCoverageChange?[]? Changes);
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
        series.MapPost("/split-file", async (Guid root, string seriesKey, AssociationConfirmation change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                !IsContentId(change.FileId) || !IsContentId(change.ContentId)) return Results.BadRequest();
            var result = store.SplitIntakeFile(root, seriesKey.ToLowerInvariant(), change.FileId!.ToLowerInvariant(), change.ContentId!.ToLowerInvariant());
            return LibraryEndpoints.IntakeReviewResponse(result);
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        series.MapGet("/metadata/search", async (Guid root, string seriesKey, string? title, LibraryStore store,
            MetadataAgent agent, CancellationToken cancellationToken) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !store.TryGetRoot(root, out _)) return Results.NotFound();
            if (!MetadataProviderSettings.IsEnabled(store, "anilist")) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(title) || title.Length > 300) return Results.BadRequest();
            try
            {
                var query = title.Trim();
                if (query.StartsWith("anilist:", StringComparison.OrdinalIgnoreCase)) query = query["anilist:".Length..].Trim();
                if (int.TryParse(query, out var exactId) && exactId > 0)
                {
                    var exact = await agent.Read(exactId, cancellationToken);
                    return Results.Ok(exact is null ? Array.Empty<SeriesMetadata>() : new[] { exact.ToMetadata() });
                }
                return Results.Ok((await agent.Search(query, cancellationToken)).Select(match => match.ToMetadata()).ToArray());
            }
            catch (MetadataLookupException error)
            {
                return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
        series.MapGet("/metadata/anilist/{id:int:min(1)}/saved", (Guid root, string seriesKey, int id, LibraryStore store) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !store.TryGetRoot(root, out _)) return Results.NotFound();
            var metadata = store.ReadLinkedProviderMetadata(id);
            return metadata is null ? Results.NoContent() : Results.Ok(new { metadata, origins = metadata.FieldOrigins });
        });
        series.MapGet("/metadata/anilist/{id:int:min(1)}", async (Guid root, string seriesKey, int id, LibraryStore store,
            MetadataAgent agent, CancellationToken cancellationToken) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !store.TryGetRoot(root, out _)) return Results.NotFound();
            if (!MetadataProviderSettings.IsEnabled(store, "anilist")) return Results.NotFound();
            try
            {
                var match = await agent.Read(id, cancellationToken);
                return match is null ? Results.NotFound() : Results.Ok(match.ToMetadata());
            }
            catch (MetadataLookupException error)
            {
                return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
        series.MapPost("/metadata/refresh-progress", async (Guid root, string seriesKey, bool? published,
            ProviderProgressSync sync, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.NotFound();
            var result = await sync.Refresh(root, seriesKey.ToLowerInvariant(), published == true, cancellationToken);
            return result switch
            {
                ProviderProgressResult.Refreshed => Results.NoContent(),
                ProviderProgressResult.Unlinked => Results.NotFound(new { message = "This series has no enabled linked metadata provider." }),
                ProviderProgressResult.NoValues => Results.NotFound(new { message = "The linked providers did not supply publication progress." }),
                ProviderProgressResult.Unavailable => Results.Json(new { message = "Could not read publication progress from linked providers." }, statusCode: 502),
                _ => Results.Conflict(new { message = "The series or its provider links changed. Reload and try again." }),
            };
        });
        // Keep the original endpoint for legacy clients.
        series.MapPost("/metadata/anilist/refresh-progress", async (Guid root, string seriesKey, bool? published,
            AniListProgressSync sync, LibraryStore store, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey)) return Results.NotFound();
            if (!MetadataProviderSettings.IsEnabled(store, "anilist")) return Results.NotFound();
            try
            {
                var result = await sync.Refresh(root, seriesKey.ToLowerInvariant(), published == true, cancellationToken);
                return result switch
                {
                    AniListProgressSyncResult.Refreshed => Results.NoContent(),
                    AniListProgressSyncResult.Unlinked => Results.NotFound(new { message = "This series has no linked AniList entry." }),
                    AniListProgressSyncResult.EntryMissing => Results.NotFound(new { message = "AniList did not return the linked entry." }),
                    _ => Results.Conflict(new { message = "The series or its AniList link changed. Reload and try again." }),
                };
            }
            catch (MetadataLookupException error)
            {
                return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
        series.MapPut("/metadata", async (Guid root, string seriesKey, bool? published, MetadataChange change, LibraryStore store,
            MetadataAgent agent, RankedMetadataCatalog catalog, IDataProtectionProvider protection, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !SeriesFileReview.IsValid(change.ReviewFiles)) return Results.BadRequest();
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !store.TryGetRoot(root, out _)) return Results.NotFound();
            if (change.Kind is not (null or "manga" or "doujin") ||
                change.RemoveAniListLink && (change.ProviderId is not null || change.UseProviderTags || change.ExpectedAniListId is <= 0) ||
                !change.RemoveAniListLink && change.ExpectedAniListId is not null ||
                change.Cover is { } invalidChoice && !invalidChoice.IsValid(change.ProviderId, change.ProviderReview is not null || invalidChoice.Id is not null))
                return Results.BadRequest();

            if (change.PublicationFacts is { IsValid: false }) return Results.BadRequest();
            if (!SeriesTag.TryNormalize(change.Tags, out var tags) || change.UseProviderTags && tags is not null)
                return Results.BadRequest(new { message = SeriesTag.InvalidMessage });

            SeriesMetadata? edited = null;
            if (change.ProviderId is null || change.UseEditedFields)
            {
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
                if (change.Staff is { } staff && (staff.Length > 200 || staff.Any(credit =>
                    credit?.Name?.Trim() is not { Length: > 0 and <= 300 } name || name.Any(char.IsControl) ||
                    credit.Role?.Trim().Length > 100 || credit.Role?.Any(char.IsControl) == true)))
                    return Results.BadRequest(new { message = "Enter up to 200 staff credits with a name and an optional job for each." });
                edited = new(title, change.Kind ?? "manga", distinct.FirstOrDefault(), EmptyAsNull(change.Summary),
                    EmptyAsNull(change.Status), change.TotalChapters, change.TotalVolumes, null, null)
                {
                    AlternateTitles = distinct,
                    SummaryMarkup = EmptyAsNull(change.SummaryMarkup),
                    ManualAuthor = change.Author?.Trim(),
                    ManualArtist = change.Artist?.Trim(),
                    StaffEdits = change.Staff?.Select(credit => credit! with
                        { Name = credit.Name.Trim(), Role = EmptyAsNull(credit.Role) })
                        .DistinctBy(credit => (credit.Name.ToUpperInvariant(), credit.Role?.ToUpperInvariant())).ToArray(),
                };
            }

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

            SeriesMetadata metadata;
            SeriesMetadata? providerReference = null;
            ReviewedProviderCover[]? reviewedCovers = null;
            DateTimeOffset? providerObservedAt = null;
            MetadataReviewDocument? cachedReview = null;
            var linkOnly = change.ProviderId is not null && !change.UseEditedFields;
            if (change.ProviderReview is { } review)
            {
                if (review.Length > 256 * 1024 || edited is null || change.RemoveAniListLink || change.ProviderId is not null)
                    return Results.BadRequest();
                try
                {
                    var reviewed = ReadReview(review);
                    if (reviewed.SuggestionRevision is not null) cachedReview = reviewed;
                    var preferences = store.ReadMetadataProviderPreferences();
                    if (!MetadataProviderSettings.AllowsSources(preferences, reviewed.Origins.Values.Concat(reviewed.Staff.Select(credit => credit.Origin))))
                        return Results.Conflict(new { message = "A provider in this draft is disabled. Review metadata again to choose active sources." });
                    metadata = MetadataRefreshPlan.EditComposition(reviewed.Restore(), edited, tags);
                    reviewedCovers = reviewed.Covers;
                    if (linkEdits is not null)
                        metadata = metadata with { ProviderId = null, ProviderIdentities = null };
                    linkOnly = false;
                }
                catch (Exception error) when (error is JsonException or CryptographicException)
                {
                    return Results.BadRequest(new { message = "Reopen the provider review before saving this draft." });
                }
            }
            else if (change.ProviderId is { } providerId)
            {
                if (providerId <= 0) return Results.BadRequest();
                if (!MetadataProviderSettings.IsEnabled(store, "anilist")) return Results.NotFound();
                var linked = linkOnly && change.Cover?.Kind != "anilist" ? store.ReadLinkedProviderMetadata(providerId) : null;
                if (linked is not null)
                {
                    metadata = linked;
                }
                else try
                {
                    var match = await agent.Read(providerId, cancellationToken);
                    if (match is null) return Results.NotFound();
                    var snapshot = change.UseEditedFields && published != true ?
                        store.ReadImportProviderSnapshots(root, seriesKey.ToLowerInvariant(), change.DraftRevision).GetValueOrDefault(providerId) : null;
                    providerReference = snapshot?.Match.ToMetadata() ?? match.ToMetadata();
                    providerObservedAt = snapshot?.ObservedAt;
                    metadata = edited is null ? match.ToMetadata(change.Kind)
                        : edited with { ProviderId = match.ProviderId, ProviderDetails = match.ProviderDetails, ProviderIdentities = match.Upstream };
                }
                catch (MetadataLookupException error)
                {
                    return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status502BadGateway);
                }
            }
            else
            {
                metadata = edited!;
            }

            if (metadata.StaffEdits?.Any(credit => credit.FromAniList &&
                providerReference?.ProviderDetails?.Credits.Any(value => value.Name == credit.Name && value.Role == credit.Role) != true) == true)
                return Results.Conflict(new { message = "The AniList staff credits changed. Reload them before saving." });

            PreparedSeriesCover? cover = null;
            if (change.Cover is { } selection)
            {
                var coverSource = selection.Kind switch
                {
                    "anilist" => "anilist",
                    "provider" => selection.Source ?? metadata.FieldOrigins?.GetValueOrDefault("cover")?.Source,
                    _ => null,
                };
                if (coverSource is not null && !MetadataProviderSettings.IsEnabled(store, coverSource)) return Results.NotFound();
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
                var preparation = await selection.Prepare(metadata, agent, cancellationToken, reviewedCovers);
                if (preparation.Error is { } error) return error;
                cover = preparation.Cover;
            }

            if (change.ConfirmSuggestion && (cachedReview is null || linkEdits is not null ||
                fieldReviews.Count > 0 || change.ClearMetadata || !MetadataRefreshPlan.SameReading(cachedReview.Restore(), metadata)))
                return Results.BadRequest(new { message = "Review the changed fields in the metadata editor before saving." });
            if (tags is not null) metadata = metadata with { ManualTags = tags };
            return store.SaveMetadata(root, seriesKey.ToLowerInvariant(), metadata, published == true, change.UseProviderTags,
                linkOnly, change.RemoveAniListLink, change.ExpectedAniListId, change.ReviewFiles, cover, providerReference, change.ImportRevision, change.DraftRevision, providerObservedAt, composedReview: change.ProviderReview is not null, clearMetadata: change.ClearMetadata,
                linkEdits: linkEdits, fieldReviews: fieldReviews, genres: genres, publicationFacts: change.PublicationFacts,
                suggestionRevision: cachedReview?.SuggestionRevision, suggestionProviders: cachedReview?.SuggestionProviders,
                confirmSuggestion: change.ConfirmSuggestion) is { } saved
                ? Results.Ok(saved) : change.ProviderReview is not null || linkEdits is { Length: > 0 }
                    ? Results.Conflict(new { message = "The series changed or a provider ID is already linked to another Library series." })
                    : change.ImportRevision is not null
                    ? Results.Conflict(new { message = "Import or the reviewed files changed. Refresh Import and review the draft again." })
                    : cover is not null
                    ? Results.Conflict(new { message = "The reviewed files or cover changed. Refresh the inventory and review again." })
                    : change.RemoveAniListLink
                    ? Results.Conflict(new { message = "The series or its AniList link changed. Reopen the editor to review the current link." })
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
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || batch.Changes is not { Length: > 0 and <= 500 } changes)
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
            return store.SaveFileCoverage(root, edits, published == true) ? Results.NoContent() :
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
