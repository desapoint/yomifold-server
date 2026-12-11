using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record VersionQuery(Guid? Root, int? Offset, int? Limit, string? Search, string? Language,
    string? Color, string? Censorship, string? Edition, string? Group, bool? Reviewed, string? SourceType);
internal sealed record ReleaseTagChange(string? ContentId, string? Language, string? Color, string? Censorship,
    string? Edition, string? Group, int Revision, bool RecordEvidence = false, string? SourceType = null);
internal sealed record ReleaseFolder(string Directory, IReadOnlyList<string> FileIds);
internal sealed record ReleaseTagSelection(string?[]? FileIds, bool IncludeEvidence = false);
internal sealed record ReleaseTagTarget(string FileId, string ContentId, string RelativePath, int Revision);
internal sealed record ReleaseTagBatch(ReleaseTagTarget?[]? Targets, string? Field, string? Value,
    Dictionary<string, string?>? Changes = null, bool RecordEvidence = false);

internal static partial class VersionEndpoints
{
    private const int MaxBatchFiles = 5000;

    public static void MapReleases(this RouteGroupBuilder api)
    {
        MapReleaseTags(api.MapGroup("/releases").RequireAuthorization());
        MapReleaseTags(api.MapGroup("/versions").RequireAuthorization());
    }

    private static void MapReleaseTags(RouteGroupBuilder versions)
    {
        versions.MapGet("/series", ([AsParameters] VersionQuery query, LibraryStore store) =>
            Filters(query) is { } filters ? Results.Ok(store.ReadVersionSeries(query.Root, filters, query.Offset ?? 0, query.Limit ?? 50))
                : Results.BadRequest());
        versions.MapGet("/{root:guid}/series/{key}", (Guid root, string key, [AsParameters] VersionQuery query, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(key) && Filters(query) is { } filters
                ? Results.Ok(store.ReadVersionFiles(root, key.ToLowerInvariant(), filters, query.Offset ?? 0, query.Limit ?? 50))
                : Results.BadRequest());

        versions.MapGet("/{root:guid}/files/{fileId}", (Guid root, string fileId, LibraryStore store) =>
            IsFileId(fileId) && store.ReadStoredRelease(root, fileId.ToLowerInvariant()) is { } release
                ? Results.Ok(release) : Results.NotFound());
        versions.MapGet("/{root:guid}/files/{fileId}/evidence", (Guid root, string fileId, LibraryStore store,
            ManagedFileOperations manager) =>
            IsFileId(fileId) && store.ReadStoredRelease(root, fileId.ToLowerInvariant()) is { } release
                ? Results.Ok(ReleaseEvidence.Read(release.RelativePath, manager.ReviewArchive(root, fileId.ToLowerInvariant()),
                    name => store.IsReviewedReleaseGroup(root, name)))
                : Results.NotFound());
        versions.MapPut("/{root:guid}/files/{fileId}", async (Guid root, string fileId, ReleaseTagChange input, LibraryStore store, ManagedFileOperations manager,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !IsFileId(fileId) || !IsFileId(input.ContentId)
                || input.Revision < 0 || !ValidLanguage(input.Language) || !ValidColor(input.Color) || !ValidCensorship(input.Censorship)
                || !ValidText(input.Edition, 120) || !ValidText(input.Group, 120) || !ValidSourceType(input.SourceType))
                return Results.BadRequest(new { message = "Check the language code and release tags." });

            var tags = new ReleaseTags(Clean(input.Language)?.ToLowerInvariant(), input.Color ?? "unknown", input.Censorship ?? "unknown",
                Clean(input.Edition), Clean(input.Group), input.Revision);
            var location = fileId.ToLowerInvariant();
            var content = input.ContentId!.ToLowerInvariant();
            var evidence = input.RecordEvidence && store.ReadStoredRelease(root, location) is { } release && release.ContentId == content
                ? ReleaseEvidence.Read(release.RelativePath, manager.ReviewArchive(root, location), name => store.IsReviewedReleaseGroup(root, name))
                    .Concat(release.SourceEvidence ?? []).Distinct().Take(180).ToArray() : null;
            return store.SaveReleaseTags(root, location, content, tags, input.SourceType, evidence)
                ? Results.NoContent()
                : Results.Conflict(new { message = "This file or its tags changed. Reopen the editor to review the latest values." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        versions.MapPost("/{root:guid}/batch-preview", async (Guid root, ReleaseTagSelection input, LibraryStore store,
            ManagedFileOperations manager, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || input.FileIds is not { Length: >= 1 and <= MaxBatchFiles }
                || !input.FileIds.All(IsFileId) || input.FileIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != input.FileIds.Length)
                return Results.BadRequest();

            var files = store.ReadReleaseTagsBatch(root, input.FileIds.Select(id => id!.ToLowerInvariant()).ToArray());
            if (files is null) return BatchConflict();
            return Results.Ok(input.IncludeEvidence ? ReadBatchEvidence(root, files, store, manager, cancellationToken) : files);
        }).WithMetadata(new RequestSizeLimitAttribute(256 * 1024));

        versions.MapPut("/{root:guid}/batch", async (Guid root, ReleaseTagBatch input, LibraryStore store,
            ManagedFileOperations manager, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            var changes = input.Changes;
            if (changes is null && input.Field is { } field)
                changes = new(StringComparer.Ordinal) { [field] = input.Value };
            if (!await antiforgery.IsRequestValidAsync(context) || input.Targets is not { Length: >= 1 and <= MaxBatchFiles }
                || !input.Targets.All(target => target is not null && IsFileId(target.FileId) && IsFileId(target.ContentId)
                    && !string.IsNullOrEmpty(target.RelativePath) && target.Revision >= 0)
                || input.Targets.Select(target => target!.FileId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != input.Targets.Length
                || changes is not { Count: >= 1 and <= 6 } || changes.Any(change => !ValidBatchValue(change.Key, change.Value)))
                return Results.BadRequest(new { message = "Check the selected files and the release tag value." });

            var targets = input.Targets.Select(target => new ReleaseTagTarget(
                target!.FileId.ToLowerInvariant(), target.ContentId.ToLowerInvariant(), target.RelativePath, target.Revision)).ToArray();
            Dictionary<string, ReleaseObservation[]>? evidence = null;
            if (input.RecordEvidence)
            {
                var files = store.ReadReleaseTagsBatch(root, targets.Select(target => target.FileId).ToArray());
                if (files is null || !files.Zip(targets).All(pair => pair.First.ContentId == pair.Second.ContentId &&
                    pair.First.RelativePath == pair.Second.RelativePath && pair.First.Tags.Revision == pair.Second.Revision))
                    return BatchConflict();
                evidence = ReadBatchEvidence(root, files, store, manager, cancellationToken).GroupBy(file => file.ContentId)
                    .ToDictionary(group => group.Key, group => group.SelectMany(file => file.Evidence ?? []).Distinct().Take(180).ToArray());
            }
            return store.SaveReleaseTagsBatch(root, targets, changes.ToDictionary(pair => pair.Key, pair => Clean(pair.Value)), evidence)
                ? Results.NoContent() : BatchConflict();
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));
    }

    private static SelectedRelease[] ReadBatchEvidence(Guid root, IReadOnlyList<SelectedRelease> files, LibraryStore store,
        ManagedFileOperations manager, CancellationToken cancellationToken)
    {
        var groups = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var archives = new Dictionary<string, ArchiveEvidence?>(StringComparer.Ordinal);
        bool IsReviewedGroup(string name)
        {
            if (!groups.TryGetValue(name, out var reviewed))
                groups.Add(name, reviewed = store.IsReviewedReleaseGroup(root, name));
            return reviewed;
        }

        var results = new List<SelectedRelease>(files.Count);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!archives.TryGetValue(file.ContentId, out var archive))
            {
                archive = manager.ReviewArchive(root, file.FileId);
                if (archive is not null) archives.Add(file.ContentId, archive);
            }
            results.Add(file with { Evidence = ReleaseEvidence.Read(file.RelativePath, archive, IsReviewedGroup) });
        }
        return results.ToArray();
    }

    private static IResult BatchConflict() =>
        Results.Conflict(new { message = "A selected file or its tags changed. Close the editor and review the selection again." });

    private static bool ValidBatchValue(string? field, string? value) => field switch
    {
        "language" => ValidText(value, 35) && ValidLanguage(value),
        "color" => ValidColor(value),
        "censorship" => ValidCensorship(value),
        "sourceType" => ValidSourceType(value),
        "edition" or "group" => ValidText(value, 120),
        _ => false,
    };

    private static VersionFilters? Filters(VersionQuery query) =>
        LibraryEndpoints.IsValidPage(query.Offset, query.Limit) && ValidText(query.Search, 160) && ValidLanguage(query.Language)
            && ValidColor(query.Color) && ValidCensorship(query.Censorship) && ValidText(query.Edition, 120) && ValidText(query.Group, 120)
            && ValidSourceType(query.SourceType)
            ? new(query.Search?.Trim() ?? "", Clean(query.Language)?.ToLowerInvariant(), query.Color, query.Censorship,
                Clean(query.Edition), Clean(query.Group), query.Reviewed, query.SourceType)
            : null;

    private static bool ValidColor(string? value) => value is null or "unknown" or "black-and-white" or "full-color" or "partial";
    private static bool ValidCensorship(string? value) => value is null or "unknown" or "uncensored" or "decensored" or "censored" or "mixed";
    private static bool ValidSourceType(string? value) => value is null or "unknown" or "digital" or "scan";
    private static bool ValidText(string? value, int max) => value is null || value.Length <= max && !value.Any(char.IsControl);
    private static bool ValidLanguage(string? value) => Clean(value) is not { } language || language.Length <= 35 && LanguageCode().IsMatch(language);
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static bool IsFileId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);

    [GeneratedRegex("^[A-Za-z]{2,8}(?:-[A-Za-z0-9]{1,8})*$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageCode();
}
