namespace MangaOrganizer.Server;

internal static class AniListArtworkUrls
{
    internal static string? Validate(string? value)
    {
        return value is { Length: <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var url) &&
            url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
            url.Host is "s4.anilist.co" or "s3.anilist.co" &&
            url.AbsolutePath.StartsWith("/file/anilistcdn/media/manga/cover/", StringComparison.Ordinal)
            ? url.AbsoluteUri : null;
    }
}
