using System.Globalization;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal readonly partial record struct BookNumbers(string? Volume, string? Chapter)
{
    internal const string VolumeMarker = ReleaseNameParser.VolumeMarker;
    internal const string ChapterMarker = ReleaseNameParser.ChapterMarker;
    internal const string WholeNumber = NumericPublicationLabel.WholeNumber;
    internal const string Number = NumericPublicationLabel.Number;

    public static BookNumbers FromPath(string path, bool useRangeStart = false, string? knownSeriesTitle = null) =>
        FromPath(path, out _, useRangeStart, knownSeriesTitle);

    internal static BookNumbers FromPath(string path, out ParsedReleaseName parsed, bool useRangeStart = false,
        string? knownSeriesTitle = null)
    {
        var hints = ReleaseNameParser.CompatibilityHints(path, useRangeStart, knownSeriesTitle, out parsed);
        return new(hints.Volume, hints.Chapter);
    }

    public static bool IsNumber(string value) => NumericPublicationLabel.Parse(value) is not null;

    public static bool IsChapter(string value)
    {
        if (IsNumber(value)) return true;
        if (value.Length is 0 or > 100 || value.Any(char.IsControl)) return false;
        return char.IsAsciiDigit(value[0])
            ? ReleaseNameParser.IsBareChapterPartLabel(value)
            : NamedChapter().IsMatch(value);
    }

    public static string ChapterLabel(string value) => PublicationChapterOrdering.CanonicalLabel(value);

    public static string SortKey(string label) => PublicationChapterOrdering.SortKey(label);

    public static string[]? ExpandChapters(string[]? values)
    {
        const int limit = NumericPublicationLabel.MaxDeclaredMembers;
        if (values is null || values.Length > limit) return null;
        var chapters = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        bool Add(string chapter)
        {
            if (seen.Add(chapter)) chapters.Add(chapter);
            return chapters.Count <= limit;
        }

        foreach (var value in values)
        {
            if (value is null) return null;
            var label = value.Trim();
            // Keep legacy reviewed named labels (some have custom titles).
            // Numeric and compound expressions must use the shared bounded
            // parser instead of a second range grammar.
            if (label.Length == 0) return null;
            if (!char.IsAsciiDigit(label[0]) && IsChapter(label))
            {
                if (!Add(ChapterLabel(label))) return null;
                continue;
            }
            if (ReleaseNameParser.ParseCoverageExpression(label) is not { } members ||
                members.Any(member => member.Volume is not null)) return null;
            foreach (var member in members)
                if (!Add(member.Chapter)) return null;
        }
        return chapters.ToArray();
    }

    public static string Canonical(string value) => NumericPublicationLabel.NormalizeUnchecked(value);

    [GeneratedRegex(@"^(?:(?:extra(?:\s*:\s*|\s+-\s+|\s+)[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N} .’'&:-]{0,79}|bonus|special|prologue|epilogue|interlude|side[\s._-]*story|afterword|omake|one[\s._-]*shot)(?:[ :.-][\p{L}\p{N} .’'&:()!-]*)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedChapter();

    internal static string[]? ExplicitChapterRange(string name) => ReleaseNameParser.ExplicitChapterRange(name);

}

internal readonly record struct CoverOrder(decimal Number, decimal Chapter, string ChapterSortKey = "") : IComparable<CoverOrder>
{
    public static CoverOrder ForFile(string path, string? seriesTitle)
    {
        var numbers = BookNumbers.FromPath(path, out var parsed, useRangeStart: true, knownSeriesTitle: seriesTitle);
        var volume = Parse(numbers.Volume);
        var chapterLabel = numbers.Chapter ?? (seriesTitle is null ? null : SeriesSuggestions.ChapterForSelectedTitle(path, seriesTitle));
        var chapter = ParseChapter(chapterLabel);
        var editionUnit = Parse(ReleaseNameParser.EditionUnitForOrdering(parsed));
        return new(volume ?? editionUnit ?? chapter ?? decimal.MaxValue, volume.HasValue || editionUnit.HasValue ? chapter ?? -1 : -1,
            chapterLabel is null ? "" : BookNumbers.SortKey(chapterLabel));
    }

    public int CompareTo(CoverOrder other)
    {
        var number = Number.CompareTo(other.Number);
        if (number != 0) return number;
        var chapter = Chapter.CompareTo(other.Chapter);
        return chapter != 0 ? chapter : string.CompareOrdinal(ChapterSortKey, other.ChapterSortKey);
    }

    internal static decimal? Parse(string? number) =>
        decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;

    internal static decimal? ParseChapter(string? label)
    {
        if (label is null) return null;
        var end = 0;
        while (end < label.Length && (char.IsAsciiDigit(label[end]) || label[end] == '.')) end++;
        return end == 0 ? null : Parse(label[..end]);
    }
}

internal readonly record struct ArchiveCoverOrder(decimal? Volume, decimal? Chapter, bool WholeVolume)
{
    public string ChapterSortKey { get; init; } = "";
    public decimal? EditionUnit { get; init; }
    public static ArchiveCoverOrder ForFile(string path, string? title, string? volumeHint, string? chapterHint,
        string? manualVolume, string[][] assigned, string? inferredVolume, string[] inferred)
    {
        var filename = BookNumbers.FromPath(path, out var parsed, useRangeStart: true, knownSeriesTitle: title);
        var volume = CoverOrder.Parse(manualVolume ?? volumeHint ?? filename.Volume);
        if (assigned.Length > 0)
        {
            var assignedChapter = assigned.Select(pair => pair[1]).Where(label => !string.IsNullOrEmpty(label))
                .OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).FirstOrDefault();
            return new(assigned.Select(pair => CoverOrder.Parse(pair[0])).Min() ?? volume,
                CoverOrder.ParseChapter(assignedChapter),
                assigned.Length > 1 || volume.HasValue && filename.Chapter is null && chapterHint is null)
                { ChapterSortKey = assignedChapter is null ? "" : BookNumbers.SortKey(assignedChapter) };
        }
        if (manualVolume is not null) return new(volume, null, true);
        if (inferred.Length > 0)
        {
            var inferredChapter = inferred.OrderBy(BookNumbers.SortKey, StringComparer.Ordinal).First();
            return new(CoverOrder.Parse(inferredVolume) ?? volume, CoverOrder.ParseChapter(inferredChapter), true)
                { ChapterSortKey = BookNumbers.SortKey(inferredChapter) };
        }
        var chapterLabel = chapterHint ?? filename.Chapter ??
            (volume.HasValue || title is null ? null : SeriesSuggestions.ChapterForSelectedTitle(path, title));
        var chapter = CoverOrder.ParseChapter(chapterLabel);
        return new(volume, chapter, volume.HasValue && chapter is null)
        {
            ChapterSortKey = chapterLabel is null ? "" : BookNumbers.SortKey(chapterLabel),
            EditionUnit = volume is null ? CoverOrder.Parse(ReleaseNameParser.EditionUnitForOrdering(parsed)) : null
        };
    }

    public static CoverSource? First(List<(CoverSource cover, ArchiveCoverOrder order)> choices)
    {
        if (choices.Count == 0) return null;
        var compareChapters = choices.Any(choice => choice.order.Volume is null && choice.order.Chapter.HasValue);
        return choices.OrderBy(choice =>
        {
            var order = choice.order;
            return (order.WholeVolume && order.Volume == 1 ||
                    order.Volume is null && order.Chapter is null && order.EditionUnit == 1 ? 0 : 1,
                compareChapters && order.Chapter is null ? 1 : 0,
                (compareChapters ? order.Chapter ?? order.Volume ?? order.EditionUnit :
                    order.Volume ?? order.EditionUnit ?? order.Chapter) ?? decimal.MaxValue,
                order.WholeVolume ? 0 : 1, order.Chapter ?? decimal.MaxValue);
        }).ThenBy(choice => choice.order.ChapterSortKey, StringComparer.Ordinal).First().cover;
    }
}
