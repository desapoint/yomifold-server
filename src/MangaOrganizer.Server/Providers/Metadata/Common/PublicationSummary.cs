namespace MangaOrganizer.Server;

// Deliberately separate from a full series candidate: no title, artwork,
// chapter labels, volume membership or reading state are part of this result.
// Origin retains the provider, observed timestamp and listing identity.
internal sealed record PublicationSummary(string? Status, int? TotalChapters, int? TotalVolumes, MetadataFieldOrigin Origin)
{
    // The existing review/persistence workflow consumes field readings.
    // Only these three publication fields may be applied by that workflow.
    internal MetadataSourceReading ToReading() =>
        new(new SeriesMetadata("", "", null, null, Status, TotalChapters, TotalVolumes, null), Origin);
}
