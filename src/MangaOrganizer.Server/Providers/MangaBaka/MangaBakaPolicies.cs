namespace MangaOrganizer.Server;

internal static class MangaBakaPolicies
{
    internal static string? ValidateCover(string? value) =>
        ProviderArtworkUrls.HttpsUrl(value) is { Host: "cdn.mangabaka.dev" or "images.mangabaka.dev" } url
            ? url.AbsoluteUri : null;
}
