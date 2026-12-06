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

builder.Services.AddSingleton(new LibraryStore(dataDirectory, () =>
{
    var configuredPaths = LibraryScanner.ReadRoots(builder.Configuration, dataDirectory);
    return configuredPaths.Count == 0 && identity.LibraryPath is { } libraryPath
        ? [LibraryScanner.NormalizeRoot(libraryPath, dataDirectory, configuredPaths)]
        : configuredPaths;
}));
builder.Services.AddSingleton<LibraryScanQueue>();
builder.Services.AddSingleton<BookReader>();
builder.Services.AddSingleton<ReaderProfileDetector>();
builder.Services.AddSingleton(services => new ManagedFileOperations(services.GetRequiredService<LibraryStore>(), dataDirectory));
builder.Services.AddSingleton(services => new MetadataAgent(builder.Configuration["MANGA_ORGANIZER_METADATA_SERVICE_URL"],
    services.GetRequiredService<ILogger<MetadataAgent>>()));
builder.Services.AddSingleton<ILibraryMetadataSource, LibraryComicInfoMetadata>();
builder.Services.AddSingleton<IRemoteMetadataProvider, AniListCatalogProvider>();
builder.Services.AddSingleton<IRemoteMetadataProvider>(_ =>
    new MangaUpdatesMetadataProvider(builder.Configuration["MANGA_ORGANIZER_MANGAUPDATES_SERVICE_URL"]));
builder.Services.AddSingleton<IRemoteMetadataProvider>(_ =>
    new MangaBakaMetadataProvider(builder.Configuration["MANGA_ORGANIZER_MANGABAKA_SERVICE_URL"]));
builder.Services.AddSingleton(_ => new MangaDexPersonalClient(
    builder.Configuration["MANGA_ORGANIZER_MANGADEX_USERNAME"],
    builder.Configuration["MANGA_ORGANIZER_MANGADEX_PASSWORD"],
    builder.Configuration["MANGA_ORGANIZER_MANGADEX_CLIENT_ID"],
    builder.Configuration["MANGA_ORGANIZER_MANGADEX_CLIENT_SECRET"]));
builder.Services.AddSingleton(services => new MangaDexMetadataProvider(
    builder.Configuration["MANGA_ORGANIZER_MANGADEX_SERVICE_URL"], services.GetRequiredService<MangaDexPersonalClient>()));
builder.Services.AddSingleton<IRemoteMetadataProvider>(services => services.GetRequiredService<MangaDexMetadataProvider>());
builder.Services.AddSingleton(_ =>
    new GalleryMetadataProvider(builder.Configuration["MANGA_ORGANIZER_GALLERY_SERVICE_URL"]));
builder.Services.AddSingleton<RankedMetadataCatalog>();
foreach (var (provider, label) in new[] { ("anilist", "AniList"), ("mangaupdates", "MangaUpdates"), ("mangabaka", "MangaBaka"), ("mangadex", "MangaDex") })
    builder.Services.AddSingleton<ILibraryMetadataSource>(services => new LinkedCatalogMetadata(
        services.GetRequiredService<RankedMetadataCatalog>().Find(provider)!, label, services.GetRequiredService<LibraryStore>()));
builder.Services.AddSingleton<ILibraryMetadataSource, CombinedLibraryMetadata>();
builder.Services.AddSingleton<LibraryMetadataRefresh>();
builder.Services.AddSingleton<ProviderProgressSync>();
builder.Services.AddSingleton<GitHubReleaseFeed>();
builder.Services.AddSingleton(services => new ServerUpdater(services.GetRequiredService<GitHubReleaseFeed>(), installation, dataDirectory, args));
builder.Services.AddHostedService(services => services.GetRequiredService<LibraryScanQueue>());
builder.Services.AddHostedService<MetadataSuggestionWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<LibraryMetadataRefresh>());
builder.Services.AddHostedService<ReaderProfileDetectionWorker>();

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
app.UseWebUi();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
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

api.MapGet("/server", () => Results.Ok(new { id = identity.InstanceId })).RequireAuthorization();
api.MapLibrary(dataDirectory);
api.MapReader();
api.MapYomiReading(identity.InstanceId);
api.MapFileOperations();
api.MapMetadataQueue();
api.MapMetadataProviders();
api.MapMaintenance();
api.MapVersions();
api.MapFileAssociations();
api.MapUpdates();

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
