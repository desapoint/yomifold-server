namespace MangaOrganizer.Server;

// Shared normalization for provider adapters, separate from the transport.
internal static class MetadataCandidateFactory
{
    internal static CatalogMetadataMatch Create(string provider, string id, string url, DateTimeOffset observedAt, string title, string[] aliases,
        string? format, string? summary, string? status, int? chapters, int? volumes, int? startYear,
        string? thumbnail, string? large, string[] genres, SeriesTag[] tags, MetadataCredit[] credits,
        IReadOnlyDictionary<string, MetadataSourceIdentity>? upstream = null)
    {
        var origin = new MetadataFieldOrigin(provider, observedAt, id);
        var details = new MetadataDetails(thumbnail, format, null, startYear, null, genres, tags, credits, large);
        var metadata = new SeriesMetadata(title, format?.Equals("doujinshi", StringComparison.OrdinalIgnoreCase) == true ? "doujin" : "manga",
            aliases.FirstOrDefault(), MetadataDescriptions.ToPlainText(summary), status, chapters, volumes, details)
        {
            AlternateTitles = aliases,
            SavedStaff = credits.Select(credit => new SeriesStaffCredit(credit.Name, credit.Role, origin)).Distinct().ToArray(),
        };
        return new(provider, id, url, metadata, origin, upstream);
    }
}
