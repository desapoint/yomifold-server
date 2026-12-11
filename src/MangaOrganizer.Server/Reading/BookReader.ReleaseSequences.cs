using System.Security.Cryptography;
using System.Text;

namespace MangaOrganizer.Server;

internal sealed record ReleaseSequenceKey(Guid Root, string Series, string Release, long Revision, string? Node, bool Extras)
{
    public string Id => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes($"release-sequence:{Release}:{Node}:{Extras}")).AsSpan(0, 16));
}

internal sealed record ReleaseSequenceIndex(int PageCount, bool Current, IReadOnlyList<string> ContentIds);
internal sealed record ReleaseSequenceManifest(string Id, long Revision, int PageCount, bool Available);
internal sealed record ReleasePosition(int Index, string? Occurrence, PhysicalReleasePage Page);

internal sealed partial class BookReader
{
    public ReleaseSequenceManifest? OpenReleaseSequence(ReleaseSequenceKey key, CancellationToken cancellationToken)
    {
        if (store.ReadReleaseSequence(key) is not { } index) return null;
        if (!index.Current) return new(key.Id, key.Revision, index.PageCount, false);
        var assets = store.ReadReleaseAssets(key.Root, key.Series, index.ContentIds);
        return new(key.Id, key.Revision, index.PageCount,
            index.ContentIds.All(content => assets[content].Any(source => SourcePresent(source, content, cancellationToken))));
    }

    internal Dictionary<int, string> ReadLayoutSourceRoles(ReaderBook book, string content)
    {
        if (store.ReadReaderArchiveExtraction(book.Source, content) is not
            { State: ArchiveExtractionState.Complete, Structure.ComicInfo: { } info } evidence ||
            evidence.PageCount != book.Pages.Count) return [];
        return info.Pages.Where(page => page.ReaderPage >= 0 && page.ReaderPage < book.Pages.Count)
            .GroupBy(page => page.ReaderPage)
            .Where(pages => pages.Count() == 1)
            .Select(pages => (Index: pages.Key, Role: pages.First().Type?.ToLowerInvariant() switch
            {
                "frontcover" => "front-cover",
                "backcover" => "back-cover",
                "tableofcontents" => "contents",
                "credits" => "credits",
                "story" => "story",
                _ => null,
            }))
            .Where(page => page.Role is not null)
            .ToDictionary(page => page.Index, page => page.Role!);
    }

    private bool SourcePresent(ReaderSource source, string content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = MediaFiles.Resolve(source.RootPath, source.RelativePath);
        if (file is null) return false;
        if (source.Format == LooseImagePages.Format)
            return LooseImagePages.Describe(file, source.RelativePath) is { } loose &&
                loose.Size == source.Size && loose.ModifiedAt == source.ModifiedAt;
        try
        {
            // Stat and open unchanged sources without hashing. A moved or restored archive can have a new stamp
            // and still contain the same bytes. Verify that change once through the regular reader cache.
            var stamp = RegularFile.Read(file, source.Size, source.ModifiedAt.UtcDateTime,
                handle => RegularFile.ScanStamp(handle) ?? "");
            return stamp is not null && (stamp.Length == 0 || stamp == source.ScanStamp ||
                verifiedStamps.TryGetValue((content, stamp), out _) ||
                ReadVerified(file, source, content, cancellationToken, _ => source) is not null);
        }
        catch (Exception error) when (ArchivePages.IsUnreadable(error))
        {
            return false;
        }
    }
}
