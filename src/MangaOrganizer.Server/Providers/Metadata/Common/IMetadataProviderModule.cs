namespace MangaOrganizer.Server;

// Defaults and presentation policy belong to the metadata capability, not
// shared provider credentials or the operation capability list.
internal interface IMetadataProviderModule : IProviderModule
{
    MetadataProviderPolicy MetadataPolicy { get; }
}

internal sealed record MetadataProviderPolicy(bool DefaultEnabled = false, bool LinkOnly = false,
    string[]? ExternalLinks = null, Func<string?, string?>? CoverUrlValidator = null,
    Func<string, string?>? NormalizeIdentity = null, Func<string, bool>? RecognizesUnqualifiedIdentity = null, string? ListingUrlTemplate = null);
