using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace MangaOrganizer.Server;

internal sealed record NativeRepositoryRequest(string? Url, string? Signer = null);
internal sealed record NativeManagerSetting(bool? Enabled);
internal sealed record NativeInstallRequest(string? RepositoryId, string? PackageName, long VersionCode, string? Signer);

internal static class NativeExtensionEndpoints
{
    internal static void MapNativeExtensions(this RouteGroupBuilder api, Guid ownerId)
    {
        var group = api.MapGroup("/extensions").RequireAuthorization();
        bool IsOwner(HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier) == ownerId.ToString("D");
        group.MapGet("", (string? query, string? language, bool? installed, HttpContext context, NativeExtensionStore store, ILoggerFactory log) =>
            IsOwner(context) ? ExecuteAsync(() => Task.FromResult<IResult>(Results.Ok(store.Snapshot(query, language, installed))), log) :
                Task.FromResult<IResult>(Results.Forbid()));
        group.MapGet("/repositories/{id}/icons/{package}", (Guid id, string package, HttpContext context,
            NativeExtensionStore store, ILoggerFactory log) =>
            !IsOwner(context) || context.Request.Headers["Sec-Fetch-Site"] == "cross-site"
                ? Task.FromResult<IResult>(Results.Forbid())
                : ExecuteAsync(async () =>
                {
                    var png = await store.IconAsync(id.ToString("D"), package, context.RequestAborted);
                    return png == null ? Results.NoContent() : Results.File(png, "image/png");
                }, log));
        group.MapPost("/catalogue-consent", (CatalogueDecision decision, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.DecideCatalogueAsync(ownerId, decision, context.RequestAborted)), log))
            .WithMetadata(new RequestSizeLimitAttribute(2048));
        group.MapPost("/factory-approval", (FactoryDecision request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(new { approval = await store.DecideFactoryAsync(ownerId, request, context.RequestAborted) }), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/browse", (BrowseRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.BrowseAsync(request, context.RequestAborted, ownerId)), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/episodes/intake", (IntakeConfirmation request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, LibraryStore library, LibraryScanQueue scans, ILoggerFactory log) =>
            WriteAsync(context, csrf, IsOwner(context), async () =>
            {
                try { await store.ConfirmIntakeAsync(request, ownerId, library, scans, context.RequestAborted); }
                catch (InvalidDataException) { return Results.Conflict(); }
                catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                {
                    return Results.StatusCode(StatusCodes.Status408RequestTimeout);
                }
                return Results.NoContent();
            }, log)).WithMetadata(new RequestSizeLimitAttribute(1024));
        group.MapPost("/episodes/review", (TransferReviewRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context), () =>
                Task.FromResult<IResult>(Results.Ok(store.TransferReview(request, ownerId, context.RequestAborted))), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/episodes/revoke", (DestinationRevocation request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context), () =>
            {
                store.RevokeDestination(request, ownerId);
                return Task.FromResult<IResult>(Results.NoContent());
            }, log)).WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/episodes", (EpisodeRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.EpisodeAsync(request, ownerId, context.RequestAborted)), log))
            .WithMetadata(new RequestSizeLimitAttribute(1024));
        group.MapPost("/direct/approval", (ReaderDecision decision, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.DecideReader(ownerId, decision, context.RequestAborted)), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/direct", (DirectRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.DirectAsync(request, context.RequestAborted, ownerId)), log))
            .WithMetadata(new RequestSizeLimitAttribute(1024));
        group.MapGet("/direct/{session:guid}/{index:int}", (Guid session, int index, HttpContext context,
            NativeExtensionStore store, ILoggerFactory log) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            return !IsOwner(context) || context.Request.Headers["Sec-Fetch-Site"] == "cross-site"
                ? Task.FromResult<IResult>(Results.Forbid())
                : ExecuteAsync(() => Task.FromResult<IResult>(Results.File(store.DirectPage(session, index, ownerId), "image/jpeg")), log);
        });
        group.MapPost("/review", (ReviewRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                () => Task.FromResult<IResult>(Results.Ok(store.Review(request))), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapGet("/chapters/review", (string workId, string package, string sourceId, string remoteId,
            HttpContext context, NativeExtensionStore store, ILoggerFactory log) =>
            IsOwner(context) ? ExecuteAsync(() => Task.FromResult<IResult>(
                Results.Ok(store.ReviewReleases(new(workId, package, sourceId, remoteId), ownerId))), log)
                : Task.FromResult<IResult>(Results.Forbid()));
        group.MapPost("/chapters/match", (ReleaseMatch request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.MatchReleaseAsync(request, ownerId, context.RequestAborted)), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/link/identity", (StockDecision request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.DecideStockAsync(request, ownerId, context.RequestAborted)), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapGet("/link/identity", (string workId, string package, string sourceId, string remoteId,
            HttpContext context, NativeExtensionStore store, ILoggerFactory log) =>
            IsOwner(context) ? ExecuteAsync(() => Task.FromResult<IResult>(
                Results.Ok(store.ReviewStockLink(new(workId, package, sourceId, remoteId), ownerId))), log)
                : Task.FromResult<IResult>(Results.Forbid()));
        group.MapGet("/chapters", (string workId, string package, string sourceId, string remoteId,
            HttpContext context, NativeExtensionStore store, ILoggerFactory log) =>
            IsOwner(context) ? ExecuteAsync(() => Task.FromResult<IResult>(
                Results.Ok(store.Chapters(new(workId, package, sourceId, remoteId), ownerId))), log)
                : Task.FromResult<IResult>(Results.Forbid()));
        group.MapPost("/chapters/refresh", (ChapterRefreshRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ProviderArtworkService artwork, LibraryStore library, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.RefreshChaptersAsync(new(request.WorkId, request.Package, request.SourceId, request.RemoteId), context.RequestAborted,
                    new(artwork, request.SaveSourceCover, id => MetadataProviderSettings.AllowsAutomatic(library, id)))), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapGet("/sources", (HttpContext context, NativeExtensionStore store, ILoggerFactory log) =>
            IsOwner(context) ? ExecuteAsync(() => Task.FromResult<IResult>(Results.Ok(store.BrowseSources())), log)
                : Task.FromResult<IResult>(Results.Forbid()));
        group.MapGet("/series", (int? page, string? query, string? work, bool? queued, HttpContext context, NativeExtensionStore store, ILoggerFactory log) =>
            IsOwner(context) ? ExecuteAsync(() => Task.FromResult<IResult>(Results.Ok(store.SourceSeries(page ?? 1, query, work, queued == true ? ownerId : null))), log)
                : Task.FromResult<IResult>(Results.Forbid()));
        group.MapPost("/series", (AddSeriesRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ProviderArtworkService artwork, LibraryStore library, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.AddSeriesAsync(request, context.RequestAborted,
                    new(artwork, request.SaveSourceCover, id => MetadataProviderSettings.AllowsAutomatic(library, id)))), log))
            .WithMetadata(new RequestSizeLimitAttribute(65536));
        group.MapPost("/metadata", (ExtensionMetadataRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.ReviewMetadataAsync(request, context.RequestAborted)), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/link", (LinkRequest request, HttpContext context, IAntiforgery csrf,
            NativeExtensionStore store, ILoggerFactory log) => WriteAsync(context, csrf, IsOwner(context),
                async () => Results.Ok(await store.LinkAsync(request, context.RequestAborted)), log))
            .WithMetadata(new RequestSizeLimitAttribute(4096));
        group.MapPost("/settings", (NativeManagerSetting request, HttpContext context, IAntiforgery csrf, NativeExtensionStore store, ILoggerFactory log) =>
            WriteAsync(context, csrf, IsOwner(context), async () =>
            {
                if (request.Enabled is not bool enabled) throw new NativeExtensionFailure(400, "Choose enabled or disabled.");
                await store.SetEnabledAsync(enabled, context.RequestAborted);
                return Results.NoContent();
            }, log)).WithMetadata(new RequestSizeLimitAttribute(1024));
        group.MapPost("/repositories/inspect", (NativeRepositoryRequest request, HttpContext context, IAntiforgery csrf, NativeExtensionStore store, ILoggerFactory log) =>
            WriteAsync(context, csrf, IsOwner(context), async () =>
            {
                var inventory = await store.InspectAsync(request.Url, context.RequestAborted);
                return Results.Ok(new { inventory.Url, inventory.Name, inventory.Signer, extensionCount = inventory.Entries.Count });
            }, log)).WithMetadata(new RequestSizeLimitAttribute(8192));
        group.MapPost("/repositories", (NativeRepositoryRequest request, HttpContext context, IAntiforgery csrf, NativeExtensionStore store, ILoggerFactory log) =>
            WriteAsync(context, csrf, IsOwner(context), async () => Results.Ok(await store.AddAsync(request.Url, request.Signer, context.RequestAborted)), log))
            .WithMetadata(new RequestSizeLimitAttribute(8192));
        group.MapPost("/repositories/{id}/refresh", (Guid id, HttpContext context, IAntiforgery csrf, NativeExtensionStore store, ILoggerFactory log) =>
            WriteAsync(context, csrf, IsOwner(context), async () => Results.Ok(await store.RefreshAsync(id.ToString("D"), context.RequestAborted)), log));
        group.MapDelete("/repositories/{id}", (Guid id, HttpContext context, IAntiforgery csrf, NativeExtensionStore store, ILoggerFactory log) =>
            WriteAsync(context, csrf, IsOwner(context), async () => { await store.RemoveAsync(id.ToString("D"), context.RequestAborted); return Results.NoContent(); }, log));
        group.MapPost("/install", (NativeInstallRequest request, HttpContext context, IAntiforgery csrf, NativeExtensionStore store, ILoggerFactory log) =>
            WriteAsync(context, csrf, IsOwner(context), async () =>
            {
                if (!Guid.TryParse(request.RepositoryId, out var id)) throw new NativeExtensionFailure(400, "Invalid repository identity.");
                return Results.Ok(await store.InstallAsync(id.ToString("D"), request.PackageName, request.VersionCode, request.Signer, context.RequestAborted));
            }, log)).WithMetadata(new RequestSizeLimitAttribute(8192));
        group.MapDelete("/installed/{packageName}", (string packageName, HttpContext context, IAntiforgery csrf, NativeExtensionStore store, ILoggerFactory log) =>
            WriteAsync(context, csrf, IsOwner(context), async () =>
            { await store.UninstallAsync(packageName, context.RequestAborted); return Results.NoContent(); }, log));
    }
    private static async Task<IResult> WriteAsync(HttpContext context, IAntiforgery antiforgery, bool isOwner,
        Func<Task<IResult>> action, ILoggerFactory logs)
    {
        if (!isOwner) return Results.Forbid();
        if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
        return await ExecuteAsync(action, logs);
    }
    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action, ILoggerFactory logs)
    {
        try { return await action(); }
        catch (NativeExtensionFailure e) { return Results.Problem(e.Message, statusCode: e.Status); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or System.Text.Json.JsonException)
        {
            logs.CreateLogger("NativeExtensionRepositories").LogWarning("Extension repository operation failed ({Type}).", e.GetType().Name);
            return Results.Problem("Extension operation failed.", statusCode: 503);
        }
    }
}
