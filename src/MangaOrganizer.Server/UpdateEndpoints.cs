using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;

namespace MangaOrganizer.Server;

internal sealed record UpdateChannelChange(string? Channel);
internal sealed record InstallRelease(string? Tag);
internal sealed record UpdateConfiguration(string Channel, string Version, string Method, bool CanInstall, string? LastFailedTag);
internal sealed record UpdateAvailable(string Tag, string Title, string Url, DateTimeOffset? PublishedAt, bool Prerelease,
    string? Image, string? Changelog, bool HasChangelogAsset);
internal sealed record UpdateCheck(UpdateConfiguration Configuration, bool ChannelHasReleases, UpdateAvailable? Available);

internal sealed class ServerUpdater(GitHubReleaseFeed feed, WindowsInstallation? installation, string dataDirectory, string[] startupArguments) : IDisposable
{
    private readonly SemaphoreSlim downloadLock = new(1, 1);
    private bool updateStarted;
    private static readonly string Version = typeof(ServerUpdater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0] ?? "Unknown";
    private static readonly bool Container = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
        "true", StringComparison.OrdinalIgnoreCase);
    private string Method => Container ? "container" : installation is not null ? "installer" : "portable";
    private string Asset => Method switch
    {
        "container" => GitHubReleaseFeed.ContainerManifest,
        "installer" => GitHubReleaseFeed.WindowsInstaller,
        _ => PortableUpdate.AssetName ?? "",
    };

    internal UpdateConfiguration Configuration(string channel)
    {
        var failed = Method == "installer" ? WindowsInstallerUpdate.LastFailedTag(dataDirectory) : null;
        return new(channel, Version, Method, !Container && PortableUpdate.Supported,
            failed is not null && IsNewer(failed) ? failed : null);
    }

    internal async Task<UpdateCheck> CheckAsync(string channel, CancellationToken cancellationToken)
    {
        var configuration = Configuration(channel);
        var release = await feed.FindAsync(channel, Asset, cancellationToken);
        if (release?.Tag is not { } tag || !IsNewer(tag)) return new(configuration, release is not null, null);
        var image = Container ? await feed.ReadImageAsync(release, cancellationToken) : null;
        return new(configuration, true, new(tag, release.Name ?? tag,
            $"{GitHubReleaseFeed.Repository}/releases/tag/{Uri.EscapeDataString(tag)}", release.PublishedAt, release.Prerelease,
            image, release.Body, release.Asset(GitHubReleaseFeed.Changelog) is not null));
    }

    internal async Task<string?> ChangelogAsync(string channel, string tag, CancellationToken cancellationToken)
    {
        var release = await feed.FindAsync(channel, Asset, cancellationToken);
        return release?.Tag == tag && IsNewer(tag) ? await feed.ReadChangelogAsync(release, cancellationToken) : null;
    }

    internal async Task<string> InstallAsync(string channel, string tag, CancellationToken cancellationToken)
    {
        if (!await downloadLock.WaitAsync(TimeSpan.Zero, cancellationToken))
            throw new UpdateConflict("An update is already downloading.");
        DirectoryInfo? staging = null;
        try
        {
            if (updateStarted) throw new UpdateConflict("The server is already restarting to install an update.");
            var release = await feed.FindAsync(channel, Asset, cancellationToken);
            if (release?.Tag != tag || !IsNewer(tag) || release.Asset(Asset) is not { } asset)
                throw new UpdateConflict("The selected update changed. Check for updates again.");

            staging = Directory.CreateTempSubdirectory("MangaOrganizer-update-");
            var download = Path.Combine(staging.FullName, Asset);
            await using (var stream = new FileStream(download, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await feed.SaveVerifiedAsync(release, asset, stream, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            UpdateStaging.Mark(staging.FullName, installation?.Directory ?? AppContext.BaseDirectory);
            if (installation is not null)
            {
                WindowsInstallerUpdate.Start(staging.FullName, installation.Directory, dataDirectory, tag, startupArguments, cancellationToken);
            }
            else
            {
                var payload = Directory.CreateDirectory(Path.Combine(staging.FullName, "payload")).FullName;
                await PortableUpdate.ExtractAsync(download, payload, cancellationToken);
                File.Delete(download);
                cancellationToken.ThrowIfCancellationRequested();
                PortableUpdate.Start(payload, startupArguments);
            }
            updateStarted = true;
            staging = null; // The launched process still needs these files.
            return Method;
        }
        finally
        {
            downloadLock.Release();
            if (staging is not null)
            {
                try { staging.Delete(recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsNewer(string tag) =>
        ReleaseVersion.Parse(tag) is { } published && ReleaseVersion.Parse(Version) is { } current &&
        published.CompareTo(current) > 0;

    public void Dispose() => downloadLock.Dispose();
}

internal sealed class UpdateConflict(string message) : Exception(message);

internal static class UpdateEndpoints
{
    internal static void MapUpdates(this RouteGroupBuilder api)
    {
        var routes = api.MapGroup("/updates").RequireAuthorization();
        routes.MapGet("", (LibraryStore store, ServerUpdater updater) =>
            Results.Ok(updater.Configuration(store.ReadUpdateChannel())));

        routes.MapPut("/channel", async (UpdateChannelChange change, LibraryStore store, HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || change.Channel is not ("stable" or "prerelease"))
                return Results.BadRequest();
            store.SaveUpdateChannel(change.Channel);
            return Results.NoContent();
        });

        routes.MapGet("/check", async (LibraryStore store, ServerUpdater updater, CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await updater.CheckAsync(store.ReadUpdateChannel(), cancellationToken));
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                return Results.Json(new { message = "Could not check GitHub Releases. Try again later." }, statusCode: 502);
            }
        });

        routes.MapGet("/changelog", async (string tag, LibraryStore store, ServerUpdater updater, CancellationToken cancellationToken) =>
        {
            if (ReleaseVersion.Parse(tag) is null) return Results.BadRequest();
            try
            {
                return await updater.ChangelogAsync(store.ReadUpdateChannel(), tag, cancellationToken) is { } notes
                    ? Results.Text(notes, "text/plain") : Results.NotFound();
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }
        });

        routes.MapPost("/install", async (InstallRelease change, LibraryStore store, ServerUpdater updater, HttpContext context,
            IAntiforgery antiforgery, IHostApplicationLifetime lifetime, ILogger<ServerUpdater> log, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || ReleaseVersion.Parse(change.Tag) is null)
                return Results.BadRequest();
            var channel = store.ReadUpdateChannel();
            if (!updater.Configuration(channel).CanInstall)
                return Results.Json(new { message = "Use the installation or container manager for this server." }, statusCode: 409);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            try
            {
                var method = await updater.InstallAsync(channel, change.Tag!, deadline.Token);
                context.Response.OnCompleted(() =>
                {
                    lifetime.StopApplication();
                    return Task.CompletedTask;
                });
                return Results.Accepted(value: new { method });
            }
            catch (UpdateConflict error)
            {
                return Results.Conflict(new { message = error.Message });
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or JsonException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
            {
                log.LogWarning(error, "Could not stage a server update.");
                return Results.Json(new { message = "Could not verify and stage the update. The running installation was kept." }, statusCode: 502);
            }
        });
    }
}
