using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed class ReaderProfileDetector(LibraryStore store)
{
    private sealed record Sample(string? Profile, int Pages, int TallPages);
    private const int SamplesPerArchive = 6;
    private const int SamplePageBytes = 16 * 1024 * 1024;

    public void Check(string workKey, CancellationToken cancellationToken)
    {
        if (store.ReadReaderDetection(workKey) is not { } work) return;
        var profile = Classify(work, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        store.FinishReaderDetection(work, profile);
    }

    private static string? Classify(ReaderDetectionWork work, CancellationToken cancellationToken)
    {
        var details = work.ProviderDetails is { } json ? JsonSerializer.Deserialize<MetadataDetails>(json) : null;
        var samples = work.Sources.Select(source => ReadSample(source, cancellationToken)).OfType<Sample>().ToArray();
        var labels = (details?.Tags ?? []).Select(tag => tag.Name).Append(details?.Format)
            .Select(DeclaredProfile).Concat(samples.Select(sample => sample.Profile)).OfType<string>().Distinct().ToArray();
        if (labels.Length > 1) return null;

        var substantial = samples.Where(sample => sample.Pages >= 3).ToArray();
        var tall = substantial.Any(sample => sample.TallPages * 4 >= sample.Pages * 3);
        var paged = substantial.Any(sample => sample.TallPages * 4 <= sample.Pages);
        var declared = labels.FirstOrDefault();
        if ((tall && paged) || (tall && declared is not (null or "webtoon")) || (paged && declared == "webtoon")) return null;
        if (declared is not null) return declared;
        if (tall) return "webtoon";
        return paged && details is { CountryOfOrigin: "JP", Format: "MANGA" or "ONE_SHOT" } ? "manga" : null;
    }

    private static string? DeclaredProfile(string? label) => label?.Trim().ToLowerInvariant() switch
    {
        "webtoon" or "web comic (vertical)" or "long strip" or "vertical scroll" => "webtoon",
        "western comic" or "western comics" or "american comic" or "european comic" or "bande dessinée" => "western",
        _ => null,
    };

    private static Sample? ReadSample(ReaderDetectionSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var file = MediaFiles.Resolve(source.RootPath, source.RelativePath);
            return file is null ? null : MediaFiles.Read(file, source.Size, source.ModifiedAt, stream =>
            {
                using var archive = ArchivePages.Open(stream);
                if (archive is null) return null;
                var info = ComicInfoXml.Read(archive);
                string? Field(string name) => info?.Element(info.Name.Namespace + name)?.Value;
                var format = Field("Format");
                var manga = Field("Manga")?.Trim();
                var profile = DeclaredProfile(format) ?? (string.Equals(format?.Trim(), "Manga", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(manga, "YesAndRightToLeft", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(manga, "Yes", StringComparison.OrdinalIgnoreCase) ? "manga" : null);

                var pages = ArchivePages.Entries(archive).ToArray();
                var coverNames = CoverArt.ArchiveCoverCandidates(archive, pages).Select(page => page.FullName).ToHashSet(StringComparer.Ordinal);
                var interior = pages.Skip(1).SkipLast(1).Where(page => !coverNames.Contains(page.FullName) && !IsSupplement(page)
                    && page.Length is > 0 and <= SamplePageBytes).ToArray();
                var count = 0;
                var tall = 0;
                var sampleCount = Math.Min(interior.Length, SamplesPerArchive);
                for (var index = 0; index < sampleCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = interior[index * interior.Length / sampleCount];
                    if (ArchivePages.ReadPageSize(entry, SamplePageBytes) is not { } image) continue;
                    count++;
                    if (image.Height * 2 >= image.Width * 5) tall++;
                }
                return new Sample(profile, count, tall);
            });
        }
        catch (Exception error) when (error is UnauthorizedAccessException || ArchivePages.IsUnreadable(error))
        {
            return null;
        }
    }

    private static bool IsSupplement(ComicEntry page)
    {
        var name = Path.GetFileNameWithoutExtension(page.Name);
        return name.Contains("credit", StringComparison.OrdinalIgnoreCase) || name.Contains("contents", StringComparison.OrdinalIgnoreCase)
            || name.Equals("toc", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class ReaderProfileDetectionWorker(LibraryStore store, ReaderProfileDetector detector, ILogger<ReaderProfileDetectionWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var workKey in store.PendingReaderDetections()) detector.Check(workKey, stoppingToken);
            }
            catch (SqliteException error)
            {
                logger.LogWarning("Could not check reader profiles (SQLite error {ErrorCode}).", error.SqliteErrorCode);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
