using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed class LibraryComicInfoMetadata : IEmbeddedMetadataProvider, IDisposable
{
    private const string Source = "comicinfo";
    public string Id => ComicInfoProvider.Definition.Id;

    // Local archive evidence needs priority too, but has no upstream rate cap.
    private readonly ProviderRequestScheduler requests = new(ComicInfoProvider.Definition.Id,
        new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));

    // Keep bounded per-file extraction results across deferred attempts.
    // Only background work reuses them: explicit reviews and save validation
    // still reopen the actual archives.
    private readonly MemoryCache archiveSamples = new(new MemoryCacheOptions { SizeLimit = 32768 });
    private int disposed;

    public async Task<MetadataSourceReading?> ReadArchivesAsync(ReaderDetectionSource[] archives,
        CancellationToken cancellationToken, ProviderRequestPriority priority = ProviderRequestPriority.Interactive)
    {
        // Yield between archives, not just between whole series.
        var samples = new List<Embedded>();
        foreach (var source in archives)
        {
            using var lease = await requests.EnterRequestAsync(priority, cancellationToken);
            var sample = await Task.Run(() => priority == ProviderRequestPriority.Background
                ? ReadBackgroundArchive(source, cancellationToken)
                : ReadArchive(source, cancellationToken), cancellationToken);
            if (sample is not null) samples.Add(sample);
        }
        return CombineSamples(samples.ToArray());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        archiveSamples.Dispose();
        requests.Dispose();
    }
    public LibraryMetadataSourceInfo Info { get; } = new(Source, "ComicInfo", "Read embedded series title, creators, and genres from indexed archives.");

    public async ValueTask<MetadataSourceReading?> Read(LinkedMetadata current, CancellationToken cancellationToken, bool refresh = false,
        ProviderRequestPriority priority = ProviderRequestPriority.Interactive) =>
        await ReadArchivesAsync(current.Archives, cancellationToken, priority);

    internal static MetadataSourceReading? ReadArchives(ReaderDetectionSource[] archives, CancellationToken cancellationToken)
    {
        return CombineSamples(archives.Select(source => ReadArchive(source, cancellationToken)).OfType<Embedded>().ToArray());
    }

    private static MetadataSourceReading? CombineSamples(Embedded[] samples)
    {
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
        var details = new MetadataDetails(null, null, null, null, null, Split(genre), [], credits);
        var reference = samples.Length == 1 ? samples[0].Path : $"{samples.Length} sampled archives";
        return new(new(title ?? "", "", null, null, null, null, null, details),
            new(Source, DateTimeOffset.UtcNow, reference));
    }

    private sealed record Embedded(string Path, string? Series, string? Writer, string? Artist, string? Genre);

    private sealed record ArchiveSample(Embedded? Metadata);

    private Embedded? ReadBackgroundArchive(ReaderDetectionSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (source.RootPath, source.RelativePath, source.Size, source.ModifiedAt);
        var file = MediaFiles.Resolve(source.RootPath, source.RelativePath);
        if (file is null) return null;
        if (archiveSamples.TryGetValue<ArchiveSample>(key, out var saved) && saved is not null &&
            RegularFile.Read(file, source.Size, source.ModifiedAt.UtcDateTime, _ => saved) is { } validated)
            return validated.Metadata;
        var sample = ExtractArchive(source, cancellationToken);
        // A missing/unreadable/changed file is not a cacheable negative result.
        if (sample is not null)
            archiveSamples.Set(key, sample, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30),
            });
        return sample?.Metadata;
    }

    private static Embedded? ReadArchive(ReaderDetectionSource source, CancellationToken cancellationToken) =>
        ExtractArchive(source, cancellationToken)?.Metadata;

    private static ArchiveSample? ExtractArchive(ReaderDetectionSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var file = MediaFiles.Resolve(source.RootPath, source.RelativePath);
            return file is null ? null : MediaFiles.Read(file, source.Size, source.ModifiedAt, stream =>
            {
                using var archive = ArchivePages.Open(stream);
                if (archive is null) return null;
                if (ComicInfoXml.Read(archive) is not { } info) return new ArchiveSample(null);
                string? Field(string name) => info.Element(info.Name.Namespace + name)?.Value.Trim() is { Length: > 0 and <= 300 } value
                    && !value.Any(char.IsControl) ? value : null;
                return new ArchiveSample(new Embedded(source.RelativePath, Field("Series"), Field("Writer"), Field("Penciller"), Field("Genre")));
            });
        }
        catch (Exception error) when (error is UnauthorizedAccessException || ArchivePages.IsUnreadable(error))
        {
            return null;
        }
    }

    private static string[] Split(string? value) => (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static IEnumerable<MetadataCredit> People(string? value, string role) => Split(value).Select(name => new MetadataCredit(name, role));
}
