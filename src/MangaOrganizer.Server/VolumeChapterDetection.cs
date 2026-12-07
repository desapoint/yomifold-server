using System.Globalization;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal sealed record ArchiveChapterRange(string Chapter, int FirstPage, int LastPage);

internal sealed record DetectedVolumeChapters(string[] Chapters, string Source);

internal static partial class VolumeChapterDetection
{
    private const int MaxChapters = 500;
    private const RegexOptions Parsing = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    public static DetectedVolumeChapters? Read(Stream file, string relativePath, CancellationToken cancellationToken)
    {
        using var archive = ArchivePages.Open(file);
        if (archive is null) return null;
        var pages = ArchivePages.Entries(archive).ToArray();
        if (pages.Length == 0) return null;

        var filename = FromFilename(Path.GetFileNameWithoutExtension(relativePath));
        var volume = BookNumbers.FromPath(relativePath).Volume;
        var folders = ReadFolders(pages.Select(page => page.FullName), volume, cancellationToken, scan: true)
            .Select(range => range.Chapter).OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).ToArray();
        if (folders.Length == 0) return filename is null ? null : new(filename, "filename");
        if (filename is not null && !filename.SequenceEqual(folders)) return null;

        return new(folders, "archive");
    }

    private static string[]? FromFilename(string name)
    {
        var matches = ExplicitRange().Matches(name);
        if (matches.Count != 1) return null;
        var range = matches[0];
        var start = int.Parse(range.Groups[1].Value, CultureInfo.InvariantCulture);
        var end = int.Parse(range.Groups[2].Value, CultureInfo.InvariantCulture);
        var count = end - start + 1;
        return count is >= 2 and <= MaxChapters
            ? Enumerable.Range(start, count).Select(number => number.ToString(CultureInfo.InvariantCulture)).ToArray() : null;
    }

    internal static IReadOnlyList<ArchiveChapterRange> ReadFolders(IEnumerable<string> names, string? volume,
        CancellationToken cancellationToken, bool scan = false)
    {
        if (volume is null) return [];
        var ranges = new List<ArchiveChapterRange>();
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        string? previous = null;
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = ReadChapterFolder(name, volume, out var chapter);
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

    internal static string? ReadChapterFolder(string path, string? volume, out string? chapter)
    {
        chapter = null;
        string? folder = null;
        var start = 0;
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', start))
        {
            var match = ChapterFolder().Match(path[start..slash]);
            start = slash + 1;
            if (!match.Success) continue;
            var label = BookNumbers.Canonical(match.Groups["chapter"].Value);
            var volumeText = match.Groups["volume"];
            if ((volumeText.Success && volume is not null && BookNumbers.Canonical(volumeText.Value) != volume) ||
                (chapter is not null && chapter != label)) return null;
            chapter = label;
            folder ??= path[..slash];
        }
        return folder;
    }

    [GeneratedRegex(@"(?:^|[\s._–—-])(?:" + BookNumbers.ChapterMarker +
        @")[\s._-]*(" + BookNumbers.WholeNumber + @")\s*[-–—]\s*(" + BookNumbers.WholeNumber +
        @")(?![0-9]|\.[0-9]|\s*[-–—]\s*[0-9])(?=$|[\s.\[()_–—-])", Parsing)]
    private static partial Regex ExplicitRange();

    [GeneratedRegex(@"^(?:(?:" + BookNumbers.VolumeMarker + @")[\s._-]*(?<volume>" + BookNumbers.Number +
        @")[\s._-]+)?(?:" + BookNumbers.ChapterMarker + @")[\s._-]*(?<chapter>" + BookNumbers.Number +
        @")(?:\s+[-–—]\s+\S.*)?$", Parsing)]
    private static partial Regex ChapterFolder();
}
