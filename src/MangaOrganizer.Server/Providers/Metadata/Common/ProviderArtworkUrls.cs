namespace MangaOrganizer.Server;

// Validate only URLs from providers that explicitly declare an artwork policy.
// Resolution is also used for legacy saved URLs whose source is not recorded.
internal static class ProviderArtworkUrls
{
    internal static Uri? HttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == "https" && url.IsDefaultPort &&
        url.UserInfo.Length == 0 && url.Fragment.Length == 0 ? url : null;

    internal static string? Validate(string provider, string? value) =>
        ProviderModules.All.OfType<IMetadataProviderModule>()
            .FirstOrDefault(module => module.Descriptor.Id == provider)?.MetadataPolicy.CoverUrlValidator?.Invoke(value);

    internal static (string Provider, string Url)? Resolve(string? value)
    {
        foreach (var module in ProviderModules.All.OfType<IMetadataProviderModule>())
            if (module.MetadataPolicy.CoverUrlValidator?.Invoke(value) is { } url)
                return (module.Descriptor.Id, url);
        return null;
    }
}
