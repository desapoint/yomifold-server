using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal static partial class SeriesSuggestions
{
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string MarkedNumber = "(?:" + BookNumbers.VolumeMarker + "|" + BookNumbers.ChapterMarker +
        @"|pages?|pg|p)[\s._-]*\d+(?:\.\d+)?(?:[a-z]|#[0-9]{1,4}|\s+part\s+[0-9]{1,4})?(?:\s*[-–—]\s*\d+(?:\.\d+)?)?";

    public static string? CandidateTitle(string relativePath, string rootPath) =>
        CandidateTitle(relativePath, rootPath, out _);

    private static string? CandidateTitle(string relativePath, string rootPath, out string? folder)
    {
        var parts = relativePath.Split('/');
        var fileName = Path.GetFileNameWithoutExtension(parts[^1]);
        var release = ReleasePrefix().Replace(fileName.Trim(), "");
        var doujin = DoujinFilename.Parse(release);
        // A leading season marker is not a creator prefix or a work title.
        var title = ReleaseNameParser.CompoundTitle(release) == "" ? "" : ParseTitle(doujin?.Title ?? release);
        folder = FindSeriesFolder(parts, rootPath);
        if (title.Length == 0 || IsNumberOnlyRelease(doujin?.Title ?? release))
        {
            return folder;
        }

        var normalized = Normalize(title);
        if (folder is not null)
        {
            var normalizedFolder = Normalize(folder);
            var contextual = ReleaseNameParser.ParseForTitle(CleanReleaseStem(doujin?.Title ?? release), folder);
            if (normalized == normalizedFolder || contextual is { Claims.Length: > 0 } ||
                Normalize(BracketPrefix().Replace(title, "")) == normalizedFolder)
            {
                return folder;
            }
        }

        return normalized.Length > 0 ? title : null;
    }

    // Preserve the exact scan staging projections while sharing only results
    // from the same path and interpretation context within this operation.
    internal static (string Key, string? Title, string? Volume, string? Chapter,
        (string Key, string Title, string Chapter)? CreatorRelease,
        (string Stem, string Title, string? BareChapter)? LocalName) ScanName(string namingPath, string rootPath)
    {
        var title = CandidateTitle(namingPath, rootPath, out var folderContext);
        var key = Key(namingPath, title);
        var hints = BookNumbers.FromPath(namingPath, out var parsed, knownSeriesTitle: folderContext);
        // These guards historically use the context-free interpretation,
        // not the compatibility result with a selected title.
        var blocksBareChapter = folderContext is null
            ? ReleaseNameParser.BlocksBareChapter(parsed)
            : ReleaseNameParser.BlocksBareChapter(namingPath);
        var sameFolderTitle = hints.Chapter is null && folderContext is not null && title is not null &&
            Normalize(title) == Normalize(folderContext);
        var creatorRelease = hints.Volume is null && hints.Chapter is null && !sameFolderTitle
            ? NumberedCreatorRelease(namingPath, blocksBareChapter) : null;
        var chapter = hints.Chapter ?? (creatorRelease is null && sameFolderTitle
            ? ChapterForSelectedTitle(namingPath, folderContext!) : null);
        var localName = FolderChapterName(namingPath, hints, folderContext, blocksBareChapter);
        return (key, title, hints.Volume, chapter, creatorRelease, localName);
    }

    public static string Key(string relativePath, string? candidateTitle)
    {
        var input = string.IsNullOrEmpty(candidateTitle) ? "file\0" + relativePath : "series\0" + Normalize(candidateTitle);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    public static (string Key, string Title, string Chapter)? NumberedCreatorRelease(string relativePath) =>
        NumberedCreatorRelease(relativePath, ReleaseNameParser.BlocksBareChapter(relativePath));

    private static (string Key, string Title, string Chapter)? NumberedCreatorRelease(string relativePath, bool blocksBareChapter)
    {
        if (blocksBareChapter) return null;
        var stem = Path.GetFileNameWithoutExtension(relativePath);
        var prefix = CreatorPrefix().Match(stem);
        if (!prefix.Success) return null;
        var creator = prefix.Groups["name"].Value;
        var alias = CreatorAlias().Match(creator);
        if (alias.Success) creator = alias.Groups["alias"].Value;

        var release = stem[prefix.Length..].TrimEnd();
        var annotations = ReleaseAnnotations().Match(release);
        if (annotations.Success) release = release[..annotations.Index];
        if (ReleaseNameParser.BareSuffixCandidate(release) is not { } candidate ||
            candidate.Claim.Label is not { } chapter) return null;
        var title = candidate.Title;
        var normalizedTitle = Normalize(title);
        if (normalizedTitle.Length == 0 || Normalize(creator).Length == 0) return null;

        var key = Key("creator-series/" + Normalize(creator) + "/" + normalizedTitle, null);
        return (key, title, chapter.Value + (candidate.Claim.Part?.CanonicalSuffix ?? ""));
    }

    public static (string Stem, string Title, string? BareChapter)? FolderChapterName(string path, BookNumbers hints,
        string? corroboratedTitle = null) =>
        FolderChapterName(path, hints, corroboratedTitle, ReleaseNameParser.BlocksBareChapter(path));

    private static (string Stem, string Title, string? BareChapter)? FolderChapterName(string path, BookNumbers hints,
        string? corroboratedTitle, bool blocksBareChapter)
    {
        // A compound or unresolved expression is not an unnumbered first release.
        if (blocksBareChapter) return null;
        var stem = ChapterReleaseStem(path);
        string? chapter = null;
        if (corroboratedTitle is not null &&
            Normalize(DoujinFilename.Parse(stem)?.Title ?? stem) == Normalize(corroboratedTitle))
            return (Normalize(stem), corroboratedTitle, null);
        if (hints.Volume is not null || hints.Chapter is not null)
        {
            stem = ReleaseNameParser.CompoundTitle(stem) ?? RemoveNumberSuffix(stem);
        }
        else if (ReleaseNameParser.BareSuffixCandidate(stem) is { } candidate)
        {
            // A range is typed declaration evidence, never a single sibling
            // chapter. Single bare candidates still need sibling corroboration.
            if (candidate.Claim.Label is not { } label) return null;
            chapter = label.Value + (candidate.Claim.Part?.CanonicalSuffix ?? "");
            stem = candidate.Title;
        }

        var title = DoujinFilename.Parse(stem)?.Title ?? stem;
        return Normalize(title).Length == 0 || IsNumberOnlyRelease(title) ? null : (Normalize(stem), title, chapter);
    }

    public static string? ChapterForSelectedTitle(string path, string title)
    {
        var stem = ChapterReleaseStem(path);
        var primary = DoujinFilename.Parse(stem)?.Title ?? stem;
        var expected = DoujinFilename.Parse(title)?.Title ?? CleanReleaseStem(title);
        // The caller supplies the selected title. The shared parser protects
        // it before interpreting the unmarked suffix (including a part).
        return ReleaseNameParser.ContextualChapter(primary, expected) ??
            (primary != stem ? ReleaseNameParser.ContextualChapter(stem, expected) : null);
    }

    public static (string? Chapter, bool ExactTitle) GroupedChapter(string path, string title)
    {
        var stem = DoujinFilename.Parse(Path.GetFileNameWithoutExtension(path))?.Title ?? ChapterReleaseStem(path);
        var expected = Normalize(DoujinFilename.Parse(title)?.Title ?? CleanReleaseStem(title));
        if (ReleaseNameParser.BlocksBareChapter(path)) return (null, false);
        if (Normalize(stem) == expected) return (null, true);

        if (ChapterForSelectedTitle(path, title) is { } trailing) return (trailing, false);
        // Retain the legacy bilingual/repeated-installment review heuristic,
        // but use the typed numeric label for the candidate and comparison.
        // It is a review suggestion only, not a scan-time identity rule.
        var ending = ReleaseNameParser.BareSuffixCandidate(stem);
        foreach (Match number in GroupedInstallment().Matches(stem))
        {
            var label = NumericPublicationLabel.Parse(number.Groups["chapter"].Value);
            if (label is null || ReleaseYear().IsMatch(label.Value)) continue;
            if (ending is { } terminal && terminal.Claim.Label == label && terminal.Claim.Part is null &&
                terminal.Claim.Offset > number.Index &&
                Normalize(stem[..number.Index] + stem[(number.Index + number.Length)..terminal.Claim.Offset]) == expected)
                return (label.Value, false);
        }
        return (null, false);
    }

    public static string? ChapterForKnownTitles(string path, string? savedTitle, IReadOnlyList<string> alternateTitles, string? scannedTitle)
    {
        var titles = alternateTitles.Prepend(savedTitle).OfType<string>().ToArray();
        var stem = ChapterReleaseStem(path);
        var release = Normalize(DoujinFilename.Parse(stem)?.Title ?? stem);
        // A complete verified title (including meaningful final digits)
        // overrides a shorter scanned candidate or another prefix alias.
        if (titles.Any(title => Normalize(DoujinFilename.Parse(title)?.Title ?? title) == release)) return null;
        return titles.OrderByDescending(title => Normalize(title).Length).Append(scannedTitle).OfType<string>()
            .Select(title => ChapterForSelectedTitle(path, title)).FirstOrDefault(chapter => chapter is not null);
    }

    [GeneratedRegex(@"^\[(?<name>[^\[\]]+)\]\s*", MatchOptions)]
    private static partial Regex CreatorPrefix();

    [GeneratedRegex(@"\((?<alias>[^()]+)\)\s*$", MatchOptions)]
    private static partial Regex CreatorAlias();

    // Retain the former dated-digital grouping signal, but use it only
    // together with multiple distinct sibling releases (never by itself).
    internal static bool HasDatedReleaseContext(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path.Split('/')[^1]);
        var annotations = ReleaseAnnotations().Match(stem);
        if (!annotations.Success) return false;
        var tags = annotations.Groups["tag"].Captures;
        return tags.Any(tag => ReleaseYear().IsMatch(tag.Value)) && tags.Any(tag => KnownReleaseTag().IsMatch(tag.Value));
    }

    internal static string? SeriesContext(string path, string rootPath) => FindSeriesFolder(path.Split('/'), rootPath);

    internal static string? YearQualifiedFolderTitle(string path)
    {
        var folder = Path.GetFileName(path).Trim();
        if (FolderYearSuffix().Match(folder) is not { Success: true } year) return null;
        var title = folder[..year.Index].TrimEnd();
        return title.Any(char.IsLetter) && !ReleaseNameParser.IsGenericSeriesFolder(title) && !IsNumberOnlyRelease(title)
            ? title : null;
    }

    private static string ChapterReleaseStem(string relativePath) =>
        CleanReleaseStem(Path.GetFileNameWithoutExtension(relativePath.Split('/')[^1]));

    public static bool IsNumberOnlyRelease(string stem)
    {
        var title = CleanReleaseStem(stem);
        return NumberOnly().IsMatch(title) || OnlyMarkedNumbers().IsMatch(title) ||
            ReleaseNameParser.CompoundTitle(title) == "";
    }

    private static string CleanReleaseStem(string stem)
    {
        var title = ReleaseStatusSuffix().Replace(ReleasePrefix().Replace(stem.Trim(), ""), "");
        var annotations = ReleaseAnnotations().Match(title);
        if (annotations.Success) title = title[..annotations.Index];
        return TrimReleaseTags(title);
    }

    private static string? FindSeriesFolder(string[] parts, string rootPath)
    {
        for (var index = parts.Length - 2; index >= 0; index--)
        {
            if (SeriesFolderTitle(parts[index]) is { } title)
            {
                return title;
            }
        }

        return SeriesFolderTitle(Path.GetFileName(rootPath));
    }

    private static string? SeriesFolderTitle(string folder)
    {
        if (ReleaseNameParser.CompoundTitle(folder) == "") return null;
        // Collection folder date ranges are release context, not work-title
        // suffixes or publication numbering. Preserve ordinary parenthetical
        // title wording (the filename parser still has the raw component).
        var folderName = FolderYearRange().Replace(folder.Trim(), "");
        var title = DoujinFilename.Parse(folderName)?.Title ?? ParseTitle(folderName);
        var normalized = Normalize(title);
        return normalized.Length == 0 || ReleaseNameParser.IsGenericSeriesFolder(title) || IsNumberOnlyRelease(title) ? null : title;
    }

    private static string TrimReleaseTags(string title) => TrailingTags().Replace(title.Trim(), "").Trim();

    private static string ParseTitle(string name)
    {
        var title = ReleasePrefix().Replace(name.Trim(), "");
        if (ReleaseNameParser.CompoundTitle(title) is { } compoundTitle) return compoundTitle;
        if (NumberedSubtitle().IsMatch(title)) return "";
        if (NumberedRelease().Match(title) is { Success: true } releaseNumber)
        {
            return RemoveNumberSuffix(TrimReleaseTags(releaseNumber.Groups["title"].Value));
        }

        var release = ReleaseStatusSuffix().Replace(title, "");
        var annotations = ReleaseAnnotations().Match(release);
        if (annotations.Success)
        {
            var tags = annotations.Groups["tag"].Captures;
            var hasReleaseTag = tags.Any(tag => KnownReleaseTag().IsMatch(tag.Value));
            var hasYear = tags.Any(tag => ReleaseYear().IsMatch(tag.Value));
            if (hasReleaseTag || (hasYear && tags.Count == 1))
            {
                var stem = TrimReleaseTags(release[..annotations.Index]);
                var explicitTitle = RemoveNumberSuffix(stem);
                if (explicitTitle.Length != stem.Length)
                {
                    return explicitTitle;
                }

                // A year and Digital tag do not establish a chapter by
                // themselves. Sibling or independently known title context
                // must corroborate any unmarked number.
                if (hasReleaseTag) return stem;
            }
        }

        return RemoveNumberSuffix(TrimReleaseTags(title));
    }

    private static string RemoveNumberSuffix(string title)
    {
        while (ChapterOrVolumeSuffix().Match(title) is { Success: true } suffix)
        {
            title = title[..suffix.Index].TrimEnd();
        }

        return title;
    }

    internal static string Normalize(string title) => WordSeparator().Replace(title.Normalize(NormalizationForm.FormKC), " ")
        .Trim().ToLowerInvariant();

    [GeneratedRegex(@"(?:^|[\s._-]+)" + MarkedNumber + "$", MatchOptions)]
    private static partial Regex ChapterOrVolumeSuffix();

    [GeneratedRegex("^" + MarkedNumber + @"(?:[\s._-]+" + MarkedNumber + @")*\s+[-–—]\s+\S", MatchOptions)]
    private static partial Regex NumberedSubtitle();

    [GeneratedRegex(@"^(?<title>(?:\[[^\[\]]*\]|\([^()]*\)|[^\[\]()])+?)[\s._–—-]+" + MarkedNumber +
        @"(?=$|[\s._–—\[(\-])", MatchOptions)]
    private static partial Regex NumberedRelease();

    [GeneratedRegex(@"(?:\s*(?:\((?<tag>[^()\[\]]+)\)|\[(?<tag>[^()\[\]]+)\]))+$", MatchOptions)]
    private static partial Regex ReleaseAnnotations();

    [GeneratedRegex(@"^\s*(?:digital|cb[rz7]|zip|rar|7z|(?:group|scans?|scanlations?|fansubs?)\b.*|\d{3,5}\s*[x×]\s*\d{3,5})\s*$", MatchOptions)]
    private static partial Regex KnownReleaseTag();

    [GeneratedRegex(@"^\s*(?:18|19|20|21)[0-9]{2}\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseYear();

    [GeneratedRegex(@"\s*\((?:18|19|20|21)[0-9]{2}\s*[-–—]\s*(?:18|19|20|21)[0-9]{2}\)$", RegexOptions.CultureInvariant)]
    private static partial Regex FolderYearRange();

    [GeneratedRegex(@"\s+\((?:18|19|20|21)[0-9]{2}\)$", RegexOptions.CultureInvariant)]
    private static partial Regex FolderYearSuffix();

    [GeneratedRegex(@"^[\s._-]*#?\d+(?:\.\d+)?(?:\s*[-–]\s*\d+(?:\.\d+)?)?[\s._-]*$", MatchOptions)]
    private static partial Regex NumberOnly();

    [GeneratedRegex("^" + MarkedNumber + @"(?:[\s._-]+" + MarkedNumber + ")*$", MatchOptions)]
    private static partial Regex OnlyMarkedNumbers();

    [GeneratedRegex(@"[\s._-]+(?<chapter>" + BookNumbers.Number + @")(?=$|[\s_–—-])", MatchOptions)]
    private static partial Regex GroupedInstallment();

    [GeneratedRegex(@"(?<=[\])])[\s._-]+(?:fin|end|final|completed)$", MatchOptions)]
    private static partial Regex ReleaseStatusSuffix();

    [GeneratedRegex(@"(?:\s*(?:[\[(](?:ongoing|completed|hiatus)[\])]|\[Variant [0-9]+\]|\[Group\b[^\]]*\]|\[[^\]]*\b(?:scans?|scanlations?|fansubs?)\b[^\]]*\])|[\s._-]+ongoing)+$", MatchOptions)]
    private static partial Regex TrailingTags();

    [GeneratedRegex(@"^\[(?:Group\b[^\]]*|[^\]]*\b(?:scans?|scanlations?|fansubs?)\b[^\]]*)\]\s*", MatchOptions)]
    private static partial Regex ReleasePrefix();

    [GeneratedRegex(@"^\[[^\]]+\]\s*", MatchOptions)]
    private static partial Regex BracketPrefix();

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordSeparator();
}
