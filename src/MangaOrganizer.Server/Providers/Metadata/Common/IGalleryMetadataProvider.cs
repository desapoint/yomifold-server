namespace MangaOrganizer.Server;

internal sealed record GalleryMetadata(string Title, string? AlternateTitle, string? Category, string[] Tags);

// A gallery URL has its own identity and lookup requirements. Do not expose
// unsupported title search or series-ID lookup operations for gallery sources.
internal interface IGalleryMetadataProvider : IProviderCapability
{
    bool TryReadGalleryLink(string? input, out long id, out string token);
    Task<GalleryMetadata?> ReadGallery(long id, string token, CancellationToken cancellationToken,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive);
}
