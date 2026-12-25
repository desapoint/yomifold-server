using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record MetadataRefreshRequest(string? Mode, string?[]? SeriesKeys, string?[]? Sources, bool IncludeArtwork, bool Unattended, string? Lead,
    bool RefreshProviders = false, bool WaitForReview = false);
internal sealed record MetadataRefreshSelection(string? SeriesKey, Dictionary<string, string>? Fields, bool Link);
internal sealed record MetadataRefreshApply(MetadataRefreshSelection[]? Selections);
internal sealed record MetadataRefreshMatch(string? Provider, string? Id);

internal static class MetadataRefreshEndpoints
{
    public static void MapMetadataRefresh(this RouteGroupBuilder library)
    {
        var refresh = library.MapGroup("/{root:guid}/metadata-refresh");
        refresh.MapGet("/sources", (HttpContext context, LibraryMetadataRefresh batches) =>
            ReaderEndpoints.TryOwner(context, out _) ? Results.Ok(batches.Sources) : Results.Unauthorized());
        refresh.MapGet("", (Guid root, HttpContext context, LibraryMetadataRefresh batches) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            context.Response.Headers.CacheControl = "no-store";
            return batches.Read(owner, root) is { } status ? Results.Ok(status) : Results.NoContent();
        });
        refresh.MapPost("", async (Guid root, MetadataRefreshRequest request, HttpContext context,
            IAntiforgery antiforgery, LibraryStore store, LibraryMetadataRefresh batches) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || request.Mode is not ("missing" or "all") ||
                !LibraryEndpoints.TrySeriesKeys(request.SeriesKeys, out var keys) || !batches.ValidSources(request.Sources, request.Lead)) return Results.BadRequest();
            if (!store.TryGetRoot(root, out _)) return Results.NotFound();
            return await batches.StartAsync(owner, root, request.Mode, keys, request.Sources!.Select(id => id!).ToArray(),
                request.IncludeArtwork, request.Unattended, request.Lead, request.RefreshProviders, request.WaitForReview, context.RequestAborted) is { } status
                ? Results.Accepted(value: status) : Results.Conflict(new { message = "A metadata update is already running for this folder." });
        }).WithMetadata(new RequestSizeLimitAttribute(512 * 1024));
        refresh.MapPost("/{id:guid}/series/{key}/match", async (Guid root, Guid id, string key, MetadataRefreshMatch match,
            HttpContext context, IAntiforgery antiforgery, LibraryMetadataRefresh batches) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(key) ||
                match.Provider is not { Length: > 0 and <= 32 } provider || match.Id is not null &&
                ProviderIdentities.Normalize(provider, match.Id) != new ProviderIdentity(provider, match.Id)) return Results.BadRequest();
            return batches.ChangeMatch(owner, root, id, key.ToLowerInvariant(), provider, match.Id) is { } status ? Results.Accepted(value: status) :
                Results.Conflict(new { message = "The preview changed. Open the active review and try again." });
        }).WithMetadata(new RequestSizeLimitAttribute(4096));
        refresh.MapPost("/{id:guid}/sources/{sourceId}/refresh", async (Guid root, Guid id, string sourceId,
            HttpContext context, IAntiforgery antiforgery, LibraryMetadataRefresh batches) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
            return batches.RefreshSource(owner, root, id, sourceId) is { } status ? Results.Accepted(value: status) :
                Results.Conflict(new { message = "The preview or provider changed. Open the active review and try again." });
        });
        refresh.MapPost("/{id:guid}/apply", async (Guid root, Guid id, MetadataRefreshApply request,
            HttpContext context, IAntiforgery antiforgery, LibraryMetadataRefresh batches) =>
        {
            if (!ReaderEndpoints.TryOwner(context, out var owner)) return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || request.Selections is not { Length: >= 1 and <= 5000 }) return Results.BadRequest();
            return batches.Apply(owner, root, id, request.Selections) is { } status ? Results.Accepted(value: status) :
                Results.Conflict(new { message = "The preview or selected values changed. Review the current preview and try again." });
        }).WithMetadata(new RequestSizeLimitAttribute(4 * 1024 * 1024));
    }
}
