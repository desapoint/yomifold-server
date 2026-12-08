namespace MangaOrganizer.Server;

internal static class MangaDexPolicies
{
    internal static string? NormalizeIdentity(string id) =>
        Guid.TryParseExact(id, "D", out var uuid) && uuid != Guid.Empty ? uuid.ToString("D") : null;

    internal static bool RecognizesIdentity(string id) => Guid.TryParseExact(id, "D", out _);

    internal static string? ValidateCover(string? value) =>
        ProviderArtworkUrls.HttpsUrl(value) is { Host: "uploads.mangadex.org", Query.Length: 0 } url &&
        url.AbsolutePath.Split('/') is ["", "covers", var mangaId, var file] &&
        Guid.TryParseExact(mangaId, "D", out _) && MangaDexClient.IsCoverFilename(file) ? url.AbsoluteUri : null;
}
