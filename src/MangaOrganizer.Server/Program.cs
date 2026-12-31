using System.Security.Claims;
using System.Threading.RateLimiting;
using MangaOrganizer.Server;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;

const string sessionScheme = CookieAuthenticationDefaults.AuthenticationScheme;
const string bootstrapPasswordSetting = "MANGA_ORGANIZER_BOOTSTRAP_PASSWORD";
if (OperatingSystem.IsWindows() && WindowsAppLauncher.IsLauncher)
{
    Environment.ExitCode = WindowsAppLauncher.Run(args);
    return;
}
if (OperatingSystem.IsWindows() &&
    args is [WindowsInstallerUpdate.ApplyArgument, var installationPath, var serverPid, var updateData, var updateTag, .. var originalArgs] &&
    int.TryParse(serverPid, out var windowsParent) && windowsParent > 0 && ReleaseVersion.Parse(updateTag) is not null)
{
    try { await WindowsInstallerUpdate.ApplyAsync(installationPath, windowsParent, updateData, updateTag, originalArgs); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine($"Windows update failed: {error.Message}");
        Environment.ExitCode = 1;
    }
    return;
}
if (args is [PortableUpdate.ApplyArgument, var installPath, var parentId, .. var startupArguments] &&
    int.TryParse(parentId, out var pid) && pid > 0)
{
    try { await PortableUpdate.ApplyAsync(installPath, pid, startupArguments); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine($"Portable update failed: {error.Message}");
        Environment.ExitCode = 1;
    }
    return;
}
if (args is ["--reconcile-installed-payload", var previousManifest])
{
    try { PortableUpdate.ReconcileInstalledPayload(AppContext.BaseDirectory, previousManifest); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
    {
        Console.Error.WriteLine($"Installed payload validation failed: {error.Message}");
        Environment.ExitCode = 1;
    }
    return;
}
var migrationOnly = args is ["--migrate"];
var builder = WebUi.CreateBuilder(migrationOnly ? [] : args);

var dataDirectory = Path.GetFullPath(builder.Configuration["MANGA_ORGANIZER_DATA_DIR"] ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
    "MangaOrganizer"));
using var dataLease = AcquireDataLease(dataDirectory);
if (dataLease is null) return;
using var backgroundLog = WindowsAppLauncher.RedirectBackgroundLog(dataDirectory, out var backgroundLogPath);
try
{
    if (!migrationOnly) PortableUpdate.VerifyInstalledPayload(AppContext.BaseDirectory);
    var schemaVersion = DatabaseMigrations.Apply(dataDirectory);
    if (migrationOnly)
    {
        Console.WriteLine($"Database schema version {schemaVersion} is ready.");
        return;
    }
}
catch (Exception error) when (error is SqliteException or IOException or InvalidOperationException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Database migration failed: {error.Message}");
    Environment.ExitCode = 1;
    return;
}

var bootstrapPassword = builder.Configuration[bootstrapPasswordSetting];
var installation = WindowsInstallation.Detect();
var (identity, _) = ServerStore.Open(dataDirectory, bootstrapPassword);
if (identity is null)
{
    WebUi.ConfigureListener(builder, installation, setupOnly: true);
    if (!string.IsNullOrEmpty(bootstrapPassword) || !WebSetup.HasLoopbackUrls(builder.Configuration))
    {
        Console.Error.WriteLine($"For this server configuration, set {bootstrapPasswordSetting} to a password of 12–256 characters before first startup.");
        Environment.ExitCode = 1;
        return;
    }

    identity = await WebSetup.RunAsync(builder, dataDirectory, LibraryScanner.ReadRoots(builder.Configuration, dataDirectory), backgroundLogPath);
    if (identity is null)
    {
        return;
    }
    builder = WebUi.CreateBuilder(args);
}
WebUi.ConfigureListener(builder, installation);

builder.Services.AddSingleton(services => new LibraryStore(dataDirectory, () =>
{
    var configuredPaths = LibraryScanner.ReadRoots(builder.Configuration, dataDirectory);
    return configuredPaths.Count == 0 && identity.LibraryPath is { } libraryPath
        ? [LibraryScanner.NormalizeRoot(libraryPath, dataDirectory, configuredPaths)]
        : configuredPaths;
}, MetadataCompositionEndpoints.Protector(services.GetRequiredService<IDataProtectionProvider>())));
builder.Services.AddSingleton<LibraryScanQueue>();
builder.Services.AddSingleton(_ => new NativeExtensionStore(dataDirectory, builder.Configuration, builder.Environment,
    MangaDexDiscovery.Create(new NativeExtensionTransport(builder.Configuration, builder.Environment)), identity.OwnerId));
builder.Services.AddSingleton<BookReader>();
builder.Services.AddSingleton<ReaderProfileDetector>();
builder.Services.AddSingleton(services => new ManagedFileOperations(services.GetRequiredService<LibraryStore>(),
    services.GetRequiredService<BookReader>(), dataDirectory));
builder.Services.AddProviderModules();
builder.Services.AddMetadataProviderSources();
builder.Services.AddSingleton<LibraryMetadataRefresh>();
builder.Services.AddSingleton<PublicationSummaryRefresh>();
builder.Services.AddSingleton<GitHubReleaseFeed>();
builder.Services.AddSingleton(services => new ServerUpdater(services.GetRequiredService<GitHubReleaseFeed>(), installation, dataDirectory, args));
builder.Services.AddHostedService(services => services.GetRequiredService<LibraryScanQueue>());
builder.Services.AddHostedService<MetadataSuggestionWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<LibraryMetadataRefresh>());
builder.Services.AddHostedService<ReaderProfileDetectionWorker>();
builder.Services.AddHostedService<ReaderPageDeliveryWorker>();
builder.Services.AddHostedService<SimpleChapterMappingWorker>();

builder.Services.AddDataProtection()
    .SetApplicationName($"MangaOrganizer/{identity.InstanceId:D}")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
builder.Services.AddAuthentication(sessionScheme).AddCookie(options =>
{
    options.Cookie.Name = $"MangaOrganizer.Session.{identity.InstanceId:N}";
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(12);
    options.SlidingExpiration = false;
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.Name = $"MangaOrganizer.Csrf.{identity.InstanceId:N}";
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("sign-in", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 8, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
UpdateStaging.RegisterStartup(app.Lifetime, app.Logger);
app.Lifetime.ApplicationStarted.Register(() =>
{
    _ = Task.Run(() =>
    {
        try { BackupMaintenance.ApplyRetention(dataDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        { app.Logger.LogWarning(error, "Upgrade backup retention was not completed."); }
    });
});
app.UseWebUi();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/healthz", (HttpContext context, LibraryStore store) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Yomifold-Appearance-Revision"] = store.AppearanceRevision;
    return Results.Ok(new { status = "ok" });
});
var api = app.MapGroup("/api");
api.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery) =>
    Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken }));

api.MapPost("/session", async (SignIn request, HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await antiforgery.IsRequestValidAsync(context))
    {
        return Results.BadRequest();
    }
    var ownerId = identity.OwnerId.ToString("D");
    if (!ServerStore.IsValidPassword(request.Password) || new PasswordHasher<string>()
        .VerifyHashedPassword(ownerId, identity.PasswordHash, request.Password) == PasswordVerificationResult.Failed)
    {
        return Results.Unauthorized();
    }

    var owner = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, ownerId)], sessionScheme);
    await context.SignInAsync(sessionScheme, new ClaimsPrincipal(owner));
    return Results.NoContent();
}).RequireRateLimiting("sign-in").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4096));

api.MapGet("/server", () => Results.Ok(new { id = identity.InstanceId, metadataProviders = MetadataProviderPresentation.All })).RequireAuthorization();
api.MapLibrary(dataDirectory, identity.OwnerId);
api.MapReader();
api.MapYomiReading(identity.InstanceId);
api.MapFileOperations();
api.MapMetadataQueue();
api.MapMetadataProviders();
api.MapProviderRegistry();
api.MapMaintenance(dataDirectory);
api.MapReleases();
api.MapFileAssociations();
api.MapUpdates();
api.MapNativeExtensions(identity.OwnerId);
#if OFFLINE_CATALOGUE_FIXTURE
app.Services.GetRequiredService<NativeExtensionStore>().ConfigureOfflineCatalogues();
#endif
#if OFFLINE_EPISODE_FIXTURE
await app.Services.GetRequiredService<NativeExtensionStore>().SeedDisposableEpisode(
    app.Services.GetRequiredService<LibraryStore>(), identity.OwnerId);
#endif
#if DEBUG
api.MapNativeExtensionProbe(app.Environment, builder.Configuration);
#endif

api.MapDelete("/session", async (HttpContext context, IAntiforgery antiforgery) =>
{
    if (!await antiforgery.IsRequestValidAsync(context))
    {
        return Results.BadRequest();
    }
    await context.SignOutAsync(sessionScheme);
    return Results.NoContent();
}).RequireAuthorization();

if (OperatingSystem.IsWindows())
{
    await using (app)
    {
        await app.StartAsync();
        await using var control = new WindowsServerControl(WindowsServerControl.Name(AppContext.BaseDirectory),
            WindowsServerControl.BrowserAddress(app.Urls), backgroundLogPath, app.Lifetime.StopApplication);
        await app.WaitForShutdownAsync();
    }
}
else await app.RunAsync();

static FileStream? AcquireDataLease(string directory)
{
    try
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ".server.lock");
        UpgradeBackup.RequireOrdinaryPath(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine("Could not lock the server data directory. Check its permissions and stop any other Yomifold Server process using it.");
        Environment.ExitCode = 1;
        return null;
    }
}

internal sealed record SignIn(string? Password);
