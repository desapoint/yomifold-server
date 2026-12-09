namespace MangaOrganizer.Server;

internal sealed record ArchiveChapterRange(string Chapter, int FirstPage, int LastPage);

internal sealed record DetectedVolumeChapters(string[] Chapters, string Source);

internal static class VolumeChapterDetection
{
    private const int MaxChapters = NumericPublicationLabel.MaxDeclaredMembers;
    private const int MaxCachedComponents = 1024;

    public static DetectedVolumeChapters? Read(Stream file, string relativePath, CancellationToken cancellationToken)
    {
        using var archive = ArchivePages.Open(file);
        if (archive is null) return null;
        var pages = ArchivePages.Entries(archive).ToArray();
        if (pages.Length == 0) return null;

        var filename = ReleaseNameParser.ExplicitChapterRangeForPath(relativePath);
        var volume = BookNumbers.FromPath(relativePath).Volume;
        var folders = ReadFolders(pages.Select(page => page.FullName), volume, cancellationToken, scan: true)
            .Select(range => range.Chapter).OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).ToArray();
        if (folders.Length == 0) return filename is null ? null : new(filename, "filename");
        if (filename is not null && !filename.SequenceEqual(folders)) return null;

        return new(folders, "archive");
    }

    internal static IReadOnlyList<ArchiveChapterRange> ReadFolders(IEnumerable<string> names, string? volume,
        CancellationToken cancellationToken, bool scan = false)
    {
        if (volume is null) return [];
        var ranges = new List<ArchiveChapterRange>();
        var folders = new HashSet<string>(StringComparer.Ordinal);
        // Many pages share a directory. Reuse typed component decisions
        // within this read; bound the cache for adversarial archive layouts.
        var parsedComponents = new Dictionary<string, PublicationCoverageMember?>(StringComparer.Ordinal);
        var index = 0;
        string? previous = null;
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = ReadChapterFolder(name, volume, out var chapter, parsedComponents);
            if (folder is null)
            {
                if ((scan || index == 0) && CoverArt.IsNamedCover(Path.GetFileName(name)))
                {
                    index++;
                    continue;
                }
                return [];
            }
            if (folder == previous)
                ranges[^1] = ranges[^1] with { LastPage = index };
            else
            {
                if (!folders.Add(chapter!) || ranges.Count == MaxChapters) return [];
                ranges.Add(new(chapter!, index, index));
                previous = folder;
            }
            index++;
        }
        return ranges;
    }

    internal static string? ReadChapterFolder(string path, string? volume, out string? chapter,
        Dictionary<string, PublicationCoverageMember?>? parsedComponents = null)
    {
        chapter = null;
        if (path.Length > 32768) return null;
        string? folder = null;
        var start = 0;
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', start))
        {
            var component = path[start..slash];
            start = slash + 1;
            if (parsedComponents is null || !parsedComponents.TryGetValue(component, out var member))
            {
                member = ReleaseNameParser.LegacyArchiveFolderMember(component);
                if (parsedComponents is not null && parsedComponents.Count < MaxCachedComponents)
                    parsedComponents[component] = member;
            }
            if (member is null) continue;
            if ((member.Volume is not null && volume is not null && member.Volume != volume) ||
                (chapter is not null && chapter != member.Chapter)) return null;
            chapter = member.Chapter;
            folder ??= path[..slash];
        }
        return folder;
    }

}
