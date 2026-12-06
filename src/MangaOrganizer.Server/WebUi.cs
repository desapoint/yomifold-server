namespace MangaOrganizer.Server;

internal static class WebUi
{
    public const string DefaultUrl = "http://127.0.0.1:8787";

    public static WebApplicationBuilder CreateBuilder(string[] args)
    {
        return WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });
    }

    internal static void ConfigureListener(WebApplicationBuilder builder, WindowsInstallation? installation, bool setupOnly = false)
    {
        var useDefaultListener = string.IsNullOrWhiteSpace(builder.Configuration["urls"]) &&
            !builder.Configuration.GetSection("Kestrel:Endpoints").Exists();
        if (builder.Configuration["AllowedHosts"] is null)
        {
            IEnumerable<string> hosts = ["localhost", "127.0.0.1", "[::1]"];
            if (useDefaultListener && !setupOnly && installation?.Lan == true)
                hosts = hosts.Concat(WindowsInstallation.LocalNetworkHosts());
            builder.Configuration["AllowedHosts"] = string.Join(';', hosts.Distinct(StringComparer.OrdinalIgnoreCase));
        }
        if (useDefaultListener)
            builder.WebHost.UseUrls(installation?.Listener(setupOnly) ?? DefaultUrl);
    }

    public static void UseWebUi(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' blob: https://s3.anilist.co https://s4.anilist.co https://uploads.mangadex.org https://cdn.mangaupdates.com https://cdn.mangabaka.dev https://images.mangabaka.dev; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            if (context.Request.Path.StartsWithSegments("/api") && context.Request.Path != "/api/csrf")
            {
                context.Response.Headers.CacheControl = "no-store";
            }
            await next(context);
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();

        // Missing API routes and assets must keep their normal HTTP status.
        const string root = "{rootId:guid:length(36)}";
        const string series = "{seriesKey:length(64):regex(^[0-9a-f]+$)}";
        const string content = "{contentId:length(32):regex(^[0-9a-f]+$)}";
        const string file = "{fileId:length(32):regex(^[0-9a-f]+$)}";
        foreach (var path in new[]
        {
            "/library", "/intake", "/collections", "/settings", "/setup",
            $"/series/{root}/{series}", $"/series/{root}/{series}/linked", $"/intake/{root}/{series}",
            $"/read/{content}", $"/read/{content}/intake", $"/read/{content}/intake/{root}/{series}", $"/read/{content}/series/{root}/{series}",
            "/tools", "/tools/metadata", "/tools/maintenance", "/tools/duplicates", "/tools/versions", "/tools/organize",
            $"/tools/organize/{root}", $"/tools/organize/{root}/{series}", $"/tools/versions/{root}/{series}",
            $"/tools/duplicates/{root}/{series}", $"/tools/duplicates/{root}/{series}/{file}",
            $"/tools/duplicates/{root}/{series}/folders", $"/tools/duplicates/{root}/{series}/overlaps",
        })
        {
            app.MapFallbackToFile(path, "index.html");
        }
    }
}
