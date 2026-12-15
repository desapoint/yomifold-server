using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record ReleaseLayoutSave(long Revision, ReleaseLayout? Layout);
internal sealed record ReleaseLayoutMutation(string Id, long Revision, ReleaseLayout? Layout)
{
    public bool IsValid() => ReleaseLayout.IsId(Id, 32) && Revision is >= 0 and < long.MaxValue && Layout?.IsValid() == true;
}
internal sealed record MihonExportChange(MihonReleaseExport? Export);
internal sealed record IntakeReleaseChange(string? MetadataId, IntakeReleaseChoice[]? Choices);
internal sealed record ReleaseDeletionRequest(string? Token, bool RemoveFiles = false);

internal static class ReleaseLayoutEndpoints
{
    public static void MapReleaseLayouts(this RouteGroupBuilder library)
    {
        var intake = library.MapGroup("/{root:guid}/series/{seriesKey}/intake-releases");
        intake.MapGet("", (Guid root, string seriesKey, string? metadataId, string? files, LibraryStore store) =>
        {
            var ids = files?.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || metadataId is not null && !ReleaseLayout.IsId(metadataId, 32) ||
                ids is { Length: > 250 } || ids?.Any(id => !ReleaseLayout.IsId(id, 32)) == true) return Results.BadRequest();
            return store.ReadIntakeReleaseChoices(root, seriesKey.ToLowerInvariant(), metadataId, ids) is { } view
                ? Results.Ok(view) : Results.NotFound();
        });
        intake.MapPut("", async (Guid root, string seriesKey, IntakeReleaseChange change, LibraryStore store, HttpContext context,
            IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                change.MetadataId is not null && !ReleaseLayout.IsId(change.MetadataId, 32) || change.Choices is not { Length: > 0 and <= 10_000 } choices ||
                choices.Any(choice => choice?.IsValid() != true) || choices.Select(choice => choice.FileId).Distinct().Count() != choices.Length)
                return Results.BadRequest();
            return store.SaveIntakeReleaseChoices(root, seriesKey.ToLowerInvariant(), change.MetadataId, owner, choices)
                ? Results.NoContent() : Results.Conflict(new { message = "The files or destination changed. Review the current release options." });
        }).WithMetadata(new RequestSizeLimitAttribute(4 * 1024 * 1024));

        var releases = library.MapGroup("/{root:guid}/series/{seriesKey}/release-layouts");
        releases.MapPageReview();
        releases.MapGet("/assigned-sources", (Guid root, string seriesKey, bool? includeDefault, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey)
                ? Results.Ok(store.ReadPublicationSourceAssignments(root, seriesKey.ToLowerInvariant(), includeDefault == true)) : Results.NotFound());
        releases.MapGet("", (Guid root, string seriesKey, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey) && store.ReadReleaseLayouts(root, seriesKey.ToLowerInvariant()) is { } layouts
                ? Results.Ok(layouts) : Results.NotFound());

        releases.MapGet("/mihon", (Guid root, string seriesKey, LibraryStore store) =>
            LibraryEndpoints.IsSeriesKey(seriesKey)
                ? Results.Ok(new { Export = store.ReadMihonReleaseExport(root, seriesKey.ToLowerInvariant()) }) : Results.NotFound());

        releases.MapPut("/mihon", async (Guid root, string seriesKey, MihonExportChange change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) || change.Export?.IsValid() == false)
                return Results.BadRequest();
            return store.SaveMihonReleaseExport(root, seriesKey.ToLowerInvariant(), change.Export)
                ? Results.NoContent() : Results.Conflict(new { message = "Choose a saved release layout with mapped pages." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));

        releases.MapGet("/source/{contentId}", (Guid root, string seriesKey, string contentId, string file,
            BookReader books, LibraryStore store, CancellationToken cancellationToken) =>
        {
            if (!LibraryEndpoints.IsSeriesKey(seriesKey) || !ReleaseLayout.IsId(contentId, 32) || !ReleaseLayout.IsId(file, 32))
                return Results.NotFound();
            var series = seriesKey.ToLowerInvariant();
            if (!store.IsLayoutSource(root, series, file, contentId)) return Results.NotFound();
            var book = books.Open(contentId, cancellationToken, file, root, series, root);
            if (book?.Source.FileId != file) return Results.NotFound();
            return Results.Ok(new { ManifestFingerprint = book.Manifest.Fingerprint, PageCount = book.Pages.Count,
                Spans = books.ReadLayoutSourceSpans(book, contentId, cancellationToken),
                Roles = books.ReadLayoutSourceRoles(book, contentId),
                Paths = book.Pages.Select(page => page.Name),
                Assignments = store.ReadReleaseSourceAssignments(root, series, contentId) });
        });

        releases.MapPost("/auto-map", async (Guid root, string seriesKey, ReleaseDraftRequest change,
            LibraryStore store, BookReader books, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) || !change.IsValid())
                return Results.BadRequest();
            var series = seriesKey.ToLowerInvariant();
            var mapping = new ReleaseDraftMapping(change);
            var total = 0L;
            foreach (var source in change.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!store.IsLayoutSource(root, series, source.FileId, source.ContentId)) return Results.NotFound();
                var book = books.Open(source.ContentId, cancellationToken, source.FileId, root, series, root);
                if (book?.Source.FileId != source.FileId || source.Manifest is not null && book.Manifest.Fingerprint != source.Manifest ||
                    source.Last >= book.Pages.Count)
                    return LayoutChanged();
                total += (source.Last ?? book.Pages.Count - 1) - (source.First ?? 0) + 1;
                if (total > ReleaseLayout.MaxItems) return Results.BadRequest(new { message = "Choose up to 16,000 source pages at a time." });
                var spans = books.ReadLayoutSourceSpans(book, source.ContentId, cancellationToken);
                mapping.Map(source, book, spans, books.ReadLayoutSourceRoles(book, source.ContentId),
                    store.ReadLayoutChapterTitles(spans.Select(span => span.ChapterId)));
            }
            return Results.Ok(mapping.Result());
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));

        releases.MapGet("/{id}", (Guid root, string seriesKey, string id, long? revision, LibraryStore store, BookReader books,
            CancellationToken cancellationToken) =>
        {
            if (!Valid(seriesKey, id) || revision < 0) return Results.NotFound();
            var series = seriesKey.ToLowerInvariant();
            var layout = store.ReadReleaseLayout(root, series, id, revision);
            if (layout is { IsDefault: true, Revision: 0 })
                layout = books.PreviewDefaultRelease(root, series, layout, cancellationToken);
            return layout is null ? Results.NotFound() : Results.Ok(layout);
        });

        releases.MapGet("/{id}/history", (Guid root, string seriesKey, string id, LibraryStore store) =>
            Valid(seriesKey, id) && store.ReadReleaseLayoutHistory(root, seriesKey.ToLowerInvariant(), id) is { } history
                ? Results.Ok(history) : Results.NotFound());

        releases.MapPost("/{id}/simple-edit", async (Guid root, string seriesKey, string id, SimpleReleaseEdit change,
            LibraryStore store, BookReader books, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellation) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !Valid(seriesKey, id) || change.Layout?.IsValid() != true ||
                !ReleaseLayout.IsId(change.File, 32) || !ReleaseLayout.IsId(change.Content, 32) || !ReleaseLayout.IsId(change.Manifest, 64) ||
                change.Index < 0 || change.Last < change.Index || change.Volume is not null && !BookNumbers.IsNumber(change.Volume) ||
                change.Action == "start" && !BookNumbers.IsNumber(change.Label ?? "") ||
                change.Action is not ("attach" or "start" or "remove" or "end" or "clear-end" or "hide" or "show" or "extras" or "restore-folder"))
                return Results.BadRequest();
            var series = seriesKey.ToLowerInvariant();
            if (!store.IsLayoutSource(root, series, change.File, change.Content)) return Results.NotFound();
            var book = books.ReadIndexedBook(change.Content, change.File, root);
            if (book is null || book.Manifest.Fingerprint != change.Manifest || change.Index >= book.Pages.Count || change.Last >= book.Pages.Count)
                return LayoutChanged();
            if (change.Action == "attach" && (book.Pages.Count + change.Layout.Items.Length >= ReleaseLayout.MaxItems ||
                !store.ReadPublicationSourceAssignments(root, series, includeDefault: true).Any(file => file.FileId == change.File && file.ReleaseId == id)))
                return Results.BadRequest(new { message = "Assign this file to the selected release and check the layout size before attaching it." });

            var editions = store.ReadMappingEditions(root, series, change.Layout.ReferencedPages().Select(page => page.ContentId).Append(change.Content));
            try
            {
                var result = new SimpleReleaseEditing(change.Layout, editions).Apply(change, book,
                    change.Action == "attach" ? books.ReadLayoutSourceRoles(book, change.Content) : new Dictionary<int, string>());
                if (result.Items.Length > ReleaseLayout.MaxItems)
                    return Results.BadRequest(new { message = $"This release layout has reached its {ReleaseLayout.MaxItems:N0}-item limit." });
                return result.IsValid() ? Results.Ok(result) : Results.BadRequest(new { message = "This edit conflicts with existing page assignments." });
            }
            catch (SimpleChapterNumberConflict failure)
            {
                return Results.BadRequest(new { code = "chapter-number-conflict", message = failure.Message });
            }
            catch (InvalidOperationException failure) { return Results.BadRequest(new { message = failure.Message }); }
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));

        releases.MapGet("/{id}/file-coverage", (Guid root, string seriesKey, string id, LibraryStore store, BookReader books,
            CancellationToken cancellation) =>
        {
            if (!Valid(seriesKey, id)) return Results.NotFound();
            var series = seriesKey.ToLowerInvariant();
            if (store.ReadReleaseLayout(root, series, id, null) is not { } edition) return Results.NotFound();
            if (edition is { IsDefault: true, Revision: 0 }) edition = books.PreviewDefaultRelease(root, series, edition, cancellation, indexedOnly: true);
            var nodes = edition.Layout.Items.Where(item => item.Page is null).ToDictionary(item => item.Id, StringComparer.Ordinal);
            var covered = edition.Layout.Items.Where(item => item.Page is not null && !item.Extra).GroupBy(item => item.Page!.ContentId)
                .ToDictionary(group => group.Key, group => group.Select(page =>
                {
                    var parent = page.ParentId is { } key ? nodes.GetValueOrDefault(key) : null;
                    var chapter = parent?.Kind == "chapter" ? parent : null;
                    var volume = chapter is null ? parent : chapter.ParentId is { } volumeId ? nodes.GetValueOrDefault(volumeId) : null;
                    return new ReleaseFileCoverage(volume?.Label, chapter?.Label, chapter?.Open == true);
                }).Distinct().ToList(), StringComparer.Ordinal);
            if (store.ReadVerifiedFileVolumeCoverage(root, series) is { Count: > 0 } verified)
            {
                var allocated = store.ReadPublicationSourceAssignments(root, series, includeDefault: true)
                    .Where(file => file.ReleaseId == id).Select(file => file.ContentId).ToHashSet(StringComparer.Ordinal);
                allocated.UnionWith(covered.Keys);
                foreach (var (content, volume, chapter) in verified.Where(row => allocated.Contains(row.Content)))
                {
                    if (!covered.TryGetValue(content, out var entries)) covered.Add(content, entries = []);
                    if (!entries.Any(entry => entry.Volume == volume && entry.Chapter == chapter))
                        entries.Add(new(volume, chapter, false, VerifiedVolume: true));
                }
            }
            return Results.Ok(covered);
        });

        releases.MapGet("/{id}/overview", (Guid root, string seriesKey, string id, bool? includeSources, LibraryStore store, BookReader books,
            CancellationToken cancellationToken) =>
        {
            if (!Valid(seriesKey, id)) return Results.NotFound();
            var series = seriesKey.ToLowerInvariant();
            if (store.ReadReleaseLayout(root, series, id, null) is not { } edition) return Results.NotFound();
            if (edition is { IsDefault: true, Revision: 0 }) edition = books.PreviewDefaultRelease(root, series, edition, cancellationToken);
            return Results.Ok(books.ReadReleaseOverview(root, series, edition, cancellationToken, includeAssignedSources: includeSources != false));
        });

        releases.MapPost("/{id}/overview", async (Guid root, string seriesKey, string id, ReleaseLayoutSave draft,
            LibraryStore store, BookReader books, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !Valid(seriesKey, id) ||
                draft.Revision < 0 || draft.Layout?.IsValid() != true) return Results.BadRequest();
            var series = seriesKey.ToLowerInvariant();
            if (store.ReadReleaseLayouts(root, series) is not { } releases) return Results.NotFound();
            var saved = releases.FirstOrDefault(release => release.Id == id);
            if ((saved?.Revision ?? 0) != draft.Revision) return LayoutChanged();
            var edition = new ReleaseLayoutEdition(id, draft.Revision, saved?.IsDefault == true, draft.Layout);
            return Results.Ok(books.ReadReleaseOverview(root, series, edition, cancellationToken, includeAssignedSources: true));
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));

        releases.MapPut("", async (Guid root, string seriesKey, ReleaseLayoutMutation?[] changes,
            LibraryStore store, BookReader books, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(seriesKey) ||
                changes.Length is < 1 or > 50 || changes.Any(change => change?.IsValid() != true) ||
                changes.Select(change => change!.Id).Distinct(StringComparer.Ordinal).Count() != changes.Length)
                return Results.BadRequest();
            var batch = changes.Select(change => change!).ToArray();
            var series = seriesKey.ToLowerInvariant();
            var reviewed = Review(root, series, batch, store, books, cancellationToken);
            return reviewed is not null && store.SaveReleaseLayouts(root, series, owner, reviewed) is { } saved
                ? Results.Ok(saved) : LayoutChanged();
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));

        releases.MapPut("/{id}", async (Guid root, string seriesKey, string id, ReleaseLayoutSave change,
            LibraryStore store, BookReader books, HttpContext context, IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !Valid(seriesKey, id) ||
                change.Revision < 0 || change.Revision == long.MaxValue || change.Layout?.IsValid() != true)
                return Results.BadRequest();
            ReleaseLayoutMutation[] batch = [new(id, change.Revision, change.Layout)];
            var series = seriesKey.ToLowerInvariant();
            var reviewed = Review(root, series, batch, store, books, cancellationToken);
            return reviewed is not null && store.SaveReleaseLayouts(root, series, owner, reviewed) is { } saved
                ? Results.Ok(saved[0]) : LayoutChanged();
        }).WithMetadata(new RequestSizeLimitAttribute(8 * 1024 * 1024));

        releases.MapGet("/{id}/deletion", (Guid root, string seriesKey, string id, ManagedFileOperations operations, HttpContext context) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            return Valid(seriesKey, id) && operations.PreviewReleaseDeletion(root, seriesKey.ToLowerInvariant(), id) is { } preview
                ? Results.Ok(preview) : Results.NotFound();
        });

        releases.MapPost("/{id}/deletion", async (Guid root, string seriesKey, string id, ReleaseDeletionRequest request,
            ManagedFileOperations operations, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !Valid(seriesKey, id) || !ReleaseLayout.IsId(request.Token, 64))
                return Results.BadRequest();
            try
            {
                return Results.Ok(await operations.DeleteRelease(root, seriesKey.ToLowerInvariant(), id, request.Token!,
                    request.RemoveFiles, context.RequestAborted));
            }
            catch (Exception error) when (error is FileOperationException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                return Results.Conflict(new { message = error is FileOperationException operation ? operation.Message :
                    "The selected folder or files could not be verified. Review a fresh deletion preview." });
            }
        });

        releases.MapDelete("/{id}", async (Guid root, string seriesKey, string id, long revision,
            LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out _)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !Valid(seriesKey, id) || revision <= 0)
                return Results.BadRequest();
            return store.RetireReleaseLayout(root, seriesKey.ToLowerInvariant(), id, revision)
                ? Results.NoContent() : Results.Conflict(new { message = "This release changed, is the current Default, or is selected for Mihon export." });
        });

        releases.MapGet("/{id}/sequence", ([AsParameters] ReleaseSequenceRequest query, BookReader books,
            CancellationToken cancellationToken) =>
            ValidSequence(query) && books.OpenReleaseSequence(query.ToKey(), cancellationToken) is { } sequence
                ? Results.Ok(sequence) : Results.NotFound());

        releases.MapGet("/{id}/sequence/positions/{occurrence}", ([AsParameters] ReleaseSequenceRequest query, string occurrence,
            LibraryStore store) =>
            ValidSequence(query) && ReleaseLayout.IsId(occurrence, 32) && store.ReadReleasePosition(query.ToKey(), null, occurrence) is { } position
                ? Results.Ok(position) : Results.NotFound());

        releases.MapGet("/{id}/sequence/{index:int}", ([AsParameters] ReleaseSequenceRequest query, int index,
            LibraryStore store, BookReader books, HttpContext context, CancellationToken cancellationToken) =>
        {
            return !ValidSequence(query) || index < 0 ? Results.NotFound()
                : ReaderEndpoints.ReadReleasePage(context, books, store, query.ToKey(), index, cancellationToken);
        });

        releases.MapGet("/{id}/cover", (Guid root, string seriesKey, string id, long revision, LibraryStore store,
            BookReader books, HttpContext context, CancellationToken cancellationToken) =>
            Valid(seriesKey, id) && revision > 0
                ? ReaderEndpoints.ReadReleasePage(context, books, store,
                    new(root, seriesKey.ToLowerInvariant(), id, revision, ReleaseLayout.CoverPages, false), 0, cancellationToken)
                : Results.NotFound());
    }

    private static ReleaseLayoutMutation[]? Review(Guid root, string series, IReadOnlyList<ReleaseLayoutMutation> batch,
        LibraryStore store, BookReader books, CancellationToken cancellationToken)
    {
        if (!batch.SelectMany(change => change.Layout!.ReferencedPages()).Select(page => page.ContentId).Distinct(StringComparer.Ordinal)
            .All(content => books.VerifyArchive(content, cancellationToken, root))) return null;
        var reviewed = new List<ReleaseLayoutMutation>(batch.Count);
        foreach (var change in batch)
        {
            var previous = change.Layout!.Correspondence is { Length: > 0 } ?
                store.ReadReleaseLayout(root, series, change.Id, null) : null;
            if (previous is { IsDefault: true, Revision: 0 })
                previous = books.PreviewDefaultRelease(root, series, previous, cancellationToken);
            var layout = books.ReviewReleaseCorrespondence(root, series, change.Layout, previous?.Layout, cancellationToken);
            if (layout is null) return null;
            reviewed.Add(change with { Layout = layout });
        }
        return [.. reviewed];
    }

    private static IResult LayoutChanged() => Results.Conflict(new
    {
        message = "A layout or one of its source files changed. Review the current layouts and source pages before saving.",
    });

    private static bool Valid(string series, string id) =>
        LibraryEndpoints.IsSeriesKey(series) && ReleaseLayout.IsId(id, 32);

    private static bool ValidSequence(ReleaseSequenceRequest query) =>
        Valid(query.SeriesKey, query.Id) && query.Revision > 0 && (query.Node is null || ReleaseLayout.IsId(query.Node, 32));
}

internal sealed record ReleaseSequenceRequest(Guid Root, string SeriesKey, string Id, long Revision, string? Node, bool? Extras)
{
    public ReleaseSequenceKey ToKey() => new(Root, SeriesKey.ToLowerInvariant(), Id, Revision, Node, Extras == true);
}

internal sealed record ReleaseFileCoverage(string? Volume, string? Chapter, bool StartOnly,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool VerifiedVolume = false);
