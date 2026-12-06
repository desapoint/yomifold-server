namespace MangaOrganizer.Server;

internal sealed record LibraryMetadataSourceInfo(string Id, string Label, string Description, bool CanLink = false, bool CanRefresh = false);
internal interface ILibraryMetadataSource
{
    LibraryMetadataSourceInfo Info { get; }
    ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, CancellationToken cancellationToken, bool refresh = false);
}

internal sealed class LibraryAniListMetadata(MetadataAgent agent, LibraryStore store) : ILibraryMetadataSource
{
    public LibraryMetadataSourceInfo Info { get; } = new("anilist", "AniList", "Use the linked AniList listing or choose a match during review.",
        CanLink: true, CanRefresh: true);

    public async ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, CancellationToken cancellationToken, bool refresh = false)
    {
        if (!int.TryParse(current.ProviderLinks?.FirstOrDefault(link => link.Provider == Info.Id)?.Id, out var id)) return null;
        if (!refresh && store.ReadRecentAniListMetadata(current.Id, id, DateTimeOffset.UtcNow) is { } cached)
            return ToReading(cached.Match, cached.FetchedAt);
        var match = await agent.Read(id, cancellationToken);
        if (match is null || match.ProviderId != id) throw new MetadataLookupException("AniList did not return the selected series.");
        var fetchedAt = store.CacheAniListMetadata(current.Id, match, DateTimeOffset.UtcNow);
        return ToReading(match, fetchedAt);
    }

    private static MetadataSourceReading ToReading(MetadataMatch match, DateTimeOffset fetchedAt)
    {
        var metadata = match.ToMetadata();
        if (match.ProviderDetails.Tags.Length == 0) metadata = metadata with { Kind = "" };
        var candidate = AniListCatalogProvider.ToCandidate(match) with { Origin = MetadataRefreshPlan.AniList(match.ProviderId, fetchedAt) };
        return new(metadata, candidate.ListingOrigin, ReviewedProviderCover.From(candidate));
    }
}

internal sealed class LibraryComicInfoMetadata : ILibraryMetadataSource
{
    private const string Source = "comicinfo";
    public LibraryMetadataSourceInfo Info { get; } = new(Source, "ComicInfo", "Read embedded series title, creators, and genres from indexed archives.");

    public ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, CancellationToken cancellationToken, bool refresh = false)
    {
        return ValueTask.FromResult(ReadArchives(current.Archives, cancellationToken));
    }

    internal static MetadataSourceReading? ReadArchives(ReaderDetectionSource[] archives, CancellationToken cancellationToken)
    {
        var samples = archives.Select(source => ReadArchive(source, cancellationToken)).OfType<Embedded>().ToArray();
        string? Agreed(Func<Embedded, string?> field)
        {
            var values = samples.Select(field).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            return values.Length == 1 ? values[0] : null;
        }

        var title = Agreed(sample => sample.Series);
        var writer = Agreed(sample => sample.Writer);
        var artist = Agreed(sample => sample.Artist);
        var genre = Agreed(sample => sample.Genre);
        if (title is null && writer is null && artist is null && genre is null) return null;
        var credits = People(writer, "Story").Concat(People(artist, "Art")).ToArray();
        var details = new AniListDetails(null, null, null, null, null, Split(genre), [], credits);
        var reference = samples.Length == 1 ? samples[0].Path : $"{samples.Length} sampled archives";
        return new(new(title ?? "", "", null, null, null, null, null, null, details),
            new(Source, DateTimeOffset.UtcNow, reference));
    }

    private sealed record Embedded(string Path, string? Series, string? Writer, string? Artist, string? Genre);

    private static Embedded? ReadArchive(ReaderDetectionSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var file = MediaFiles.Resolve(source.RootPath, source.RelativePath);
            return file is null ? null : MediaFiles.Read(file, source.Size, source.ModifiedAt, stream =>
            {
                using var archive = ArchivePages.Open(stream);
                if (archive is null || ComicInfoXml.Read(archive) is not { } info) return null;
                string? Field(string name) => info.Element(info.Name.Namespace + name)?.Value.Trim() is { Length: > 0 and <= 300 } value
                    && !value.Any(char.IsControl) ? value : null;
                return new Embedded(source.RelativePath, Field("Series"), Field("Writer"), Field("Penciller"), Field("Genre"));
            });
        }
        catch (Exception error) when (error is UnauthorizedAccessException || ArchivePages.IsUnreadable(error))
        {
            return null;
        }
    }

    private static string[] Split(string? value) => (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static IEnumerable<AniListCredit> People(string? value, string role) => Split(value).Select(name => new AniListCredit(name, role));
}

internal sealed class LinkedCatalogMetadata(IRemoteMetadataProvider provider, string label, LibraryStore store) : ILibraryMetadataSource
{
    public LibraryMetadataSourceInfo Info { get; } = new(provider.Id, label, "Use the linked listing or choose a match during review.", CanLink: true, CanRefresh: true);

    public async ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, CancellationToken cancellationToken,
        bool refresh = false)
    {
        if (!MetadataProviderSettings.IsEnabled(store, provider.Id) || current.ProviderLinks?.FirstOrDefault(link => link.Provider == provider.Id) is not { } linked ||
            !provider.IsValidId(linked.Id)) return null;
        var candidate = await provider.Read(linked.Id, cancellationToken);
        return candidate?.Id is { } id && ProviderIdentities.Normalize(candidate.Provider, id) == linked
            ? ToReading(candidate) : null;
    }

    internal static MetadataSourceReading ToReading(CatalogMetadataMatch candidate) =>
        new(candidate.Metadata, candidate.ListingOrigin, ReviewedProviderCover.From(candidate));
}

internal sealed class CombinedLibraryMetadata(LibraryStore store, RankedMetadataCatalog catalog) : ILibraryMetadataSource
{
    public LibraryMetadataSourceInfo Info { get; } =
        new("combined", "Combined metadata", "Use the enabled linked providers in Settings order.", CanRefresh: true);

    public ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, CancellationToken cancellationToken, bool refresh = false) =>
        ReadWithLead(current, null, cancellationToken);

    internal async ValueTask<MetadataSourceReading?> ReadWithLead(LinkedMetadata current, string? lead, CancellationToken cancellationToken)
    {
        var configuration = store.ReadMetadataProviderConfiguration();
        var sources = new List<MetadataSourceReading>();
        MetadataLookupException? failure = null;
        foreach (var preference in configuration.Providers.Where(item => item.AllowsManual).OrderByDescending(item => item.Id == lead))
        {
            if (preference.Id == "comicinfo")
            {
                if (LibraryComicInfoMetadata.ReadArchives(current.Archives, cancellationToken) is { } local) sources.Add(local);
                continue;
            }
            var link = current.ProviderLinks?.FirstOrDefault(link => link.Provider == preference.Id);
            if (link is null || catalog.Find(preference.Id) is not { } provider || !provider.IsValidId(link.Id)) continue;
            try
            {
                if (await provider.Read(link.Id, cancellationToken) is { Id: { } id } resolved &&
                    ProviderIdentities.Normalize(resolved.Provider, id) == link)
                    sources.Add(LinkedCatalogMetadata.ToReading(resolved));
            }
            catch (MetadataLookupException error) { failure ??= error; }
        }
        if (sources.Count == 0 && failure is not null) throw failure;
        return sources.Count == 0 ? null : Compose(sources.ToArray(), configuration.CombineLists);
    }

    internal static MetadataSourceReading Compose(MetadataSourceReading[] sources, bool combineLists) =>
        new(MetadataRefreshPlan.Compose(sources, combineLists), new("combined"),
            sources.Select(source => source.Cover).OfType<ReviewedProviderCover>().FirstOrDefault());
}
