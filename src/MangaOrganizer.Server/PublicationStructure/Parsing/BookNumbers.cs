using System.Globalization;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal readonly partial record struct BookNumbers(string? Volume, string? Chapter)
{
    internal const string VolumeMarker = "volume|vol|v|tome|t";
    internal const string ChapterMarker = "chapter|chapitre|chap|ch|c|capítulo|capitulo|cap|kapitel|episode|ep";
    internal const string WholeNumber = "0*[0-9]{1,6}";
    internal const string Number = WholeNumber + @"(?:\.[0-9]{1,6})?";

    public static BookNumbers FromPath(string path, bool useRangeStart = false)
    {
        var parts = path.Split('/');
        var stem = Path.GetFileNameWithoutExtension(parts[^1]);
        var volume = Find(Volumes(), stem, useRangeStart);
        var chapter = FindChapter(stem, useRangeStart);
        if (volume is null && chapter is null && IsNumber(stem))
        {
            chapter = Canonical(stem);
        }
        for (var index = parts.Length - 2; volume is null && index >= 0; index--)
        {
            volume = Find(Volumes(), parts[index], useRangeStart);
        }
        return new(volume, chapter);
    }

    public static bool IsNumber(string value) => PlainNumber().IsMatch(value);

    public static bool IsChapter(string value) => IsNumber(value) || value.Length <= 80 && NamedChapter().IsMatch(value)
        && !value.Any(char.IsControl);

    public static string ChapterLabel(string value) => IsNumber(value) ? Canonical(value) :
        string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string SortKey(string label)
    {
        var end = 0;
        while (end < label.Length && (char.IsAsciiDigit(label[end]) || label[end] == '.')) end++;
        if (end == 0 || !IsNumber(label[..end])) return "2" + label.ToUpperInvariant();
        var digits = Canonical(label[..end]).Split('.', 2);
        var whole = digits[0];
        var fraction = digits.Length == 2 ? digits[1] : "";
        var part = label[end..].Trim().ToUpperInvariant();
        if (part.StartsWith("PART ", StringComparison.Ordinal))
            part = "PART " + part[5..].PadLeft(4, '0');
        return "1" + whole.PadLeft(7, '0') + "." + fraction.PadRight(6, '0') + "." + part;
    }

    public static string[]? ExpandChapters(string[]? values)
    {
        const int limit = 500;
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
            if (IsChapter(label))
            {
                if (!Add(ChapterLabel(label))) return null;
                continue;
            }
            var range = WholeNumberRange().Match(label);
            if (!range.Success) return null;
            var first = int.Parse(range.Groups[1].Value, CultureInfo.InvariantCulture);
            var last = int.Parse(range.Groups[2].Value, CultureInfo.InvariantCulture);
            if (last < first || last - first + 1 > limit) return null;
            for (var number = first; number <= last; number++)
            {
                if (!Add(number.ToString(CultureInfo.InvariantCulture))) return null;
            }
        }
        return chapters.ToArray();
    }

    public static string Canonical(string value)
    {
        var parts = value.Split('.', 2);
        var whole = parts[0].TrimStart('0');
        if (whole.Length == 0) whole = "0";
        var fraction = parts.Length == 2 ? parts[1].TrimEnd('0') : "";
        return fraction.Length == 0 ? whole : whole + "." + fraction;
    }

    [GeneratedRegex(@"^(?:[0-9]{1,7}(?:\.[0-9]{1,6})?(?:[a-z]|\s+part\s+[0-9]{1,4})|(?:extra|bonus|special|prologue|epilogue|interlude|side story|afterword)(?:[ :.-][\p{L}\p{N} .’'&:()!-]*)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedChapter();

    private static string? Find(Regex pattern, string value, bool useRangeStart)
    {
        var match = pattern.Match(value);
        if (!match.Success) return null;
        var remainder = value.AsSpan(match.Index + match.Length).TrimStart();
        if (!useRangeStart && !remainder.IsEmpty && remainder[0] is '-' or '–' or '—')
        {
            var end = remainder[1..].TrimStart();
            if (!end.IsEmpty && char.IsAsciiDigit(end[0])) return null;
        }
        return Canonical(match.Groups[1].Value);
    }

    // The first marked label is still the compatibility hint. Classify the suffix
    // once for both that hint and archive filename coverage.
    private static string? FindChapter(string name, bool useRangeStart)
    {
        var match = Chapters().Match(name);
        if (!match.Success) return null;
        var claim = ChapterClaim(name, match);
        return claim.Single ?? (useRangeStart && claim.Range is { } range ? range.First : null);
    }

    internal static string[]? ExplicitChapterRange(string name)
    {
        var matches = Chapters().Matches(name);
        if (matches.Count != 1 || ChapterClaim(name, matches[0]).Range is not { } range) return null;
        var start = int.Parse(range.First, CultureInfo.InvariantCulture);
        var end = int.Parse(range.Last, CultureInfo.InvariantCulture);
        return Enumerable.Range(start, end - start + 1)
            .Select(number => number.ToString(CultureInfo.InvariantCulture)).ToArray();
    }

    private static (string? Single, (string First, string Last)? Range) ChapterClaim(string name, Match match)
    {
        var first = Canonical(match.Groups[1].Value);
        var suffix = name[(match.Index + match.Length)..];
        var trimmed = suffix.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] is not ('-' or '–' or '—')) return (first, null);
        var afterDash = trimmed[1..].TrimStart();
        if (afterDash.IsEmpty || !char.IsAsciiDigit(afterDash[0])) return (first, null);

        // A spaced subtitle separator and a numeric word/phrase are strong title
        // evidence. A compact numeric dash is not that separator. Keep ambiguous
        // unseparated numeric text unresolved rather than inventing coverage.
        var text = NumericTitleTail().Match(suffix);
        if (text.Success)
        {
            var body = text.Groups["text"].Value;
            if (!Chapters().IsMatch(body) && !Volumes().IsMatch(body))
                return text.Groups["before"].Success && text.Groups["after"].Success ? (first, null) : (null, null);
            return (null, null);
        }

        var endpoint = ChapterRangeTail().Match(suffix);
        if (!endpoint.Success || match.Groups[1].Value.Contains('.') ||
            !int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
            !int.TryParse(endpoint.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var end) ||
            end - start + 1 is < 2 or > 500) return (null, null);
        return (null, (first, Canonical(endpoint.Groups[1].Value)));
    }

    [GeneratedRegex(@"^(?<before>\s+)?[-–—](?<after>\s+)?[0-9]+(?:\.[0-9]+)?(?:\s+|[-–—])(?<text>\p{L}.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex NumericTitleTail();

    [GeneratedRegex(@"^\s*[-–—]\s*(" + WholeNumber + @")(?![0-9]|\.[0-9]|\s*[-–—]\s*[0-9])(?=$|[\s.\[()_–—-])",
        RegexOptions.CultureInvariant)]
    private static partial Regex ChapterRangeTail();

    [GeneratedRegex(@"(?:^|[\s._–—-])(?:" + VolumeMarker + @")[\s._-]*(" + Number + @")(?![0-9]|\.[0-9])(?=$|[\s.\[()_–—-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Volumes();

    [GeneratedRegex(@"(?:^|[\s._–—-])(?:" + ChapterMarker + @")[\s._-]*(" + Number + @")(?![0-9]|\.[0-9])(?=$|[\s.\[()_–—-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Chapters();

    [GeneratedRegex("^" + Number + "$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainNumber();

    [GeneratedRegex("^(" + WholeNumber + @")\s*[-–—]\s*(" + WholeNumber + ")$", RegexOptions.CultureInvariant)]
    private static partial Regex WholeNumberRange();
}

internal readonly record struct CoverOrder(decimal Number, decimal Chapter) : IComparable<CoverOrder>
{
    public static CoverOrder ForFile(string path, string? seriesTitle)
    {
        var numbers = BookNumbers.FromPath(path, useRangeStart: true);
        var volume = Parse(numbers.Volume);
        var chapter = Parse(numbers.Chapter ?? (seriesTitle is null ? null : SeriesSuggestions.ChapterForSelectedTitle(path, seriesTitle)));
        return new(volume ?? chapter ?? decimal.MaxValue, volume.HasValue ? chapter ?? -1 : -1);
    }

    public int CompareTo(CoverOrder other)
    {
        var number = Number.CompareTo(other.Number);
        return number != 0 ? number : Chapter.CompareTo(other.Chapter);
    }

    internal static decimal? Parse(string? number) =>
        decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;
}

internal readonly record struct ArchiveCoverOrder(decimal? Volume, decimal? Chapter, bool WholeVolume)
{
    public static ArchiveCoverOrder ForFile(string path, string? title, string? volumeHint, string? chapterHint,
        string? manualVolume, string[][] assigned, string? inferredVolume, string[] inferred)
    {
        var filename = BookNumbers.FromPath(path, useRangeStart: true);
        var volume = CoverOrder.Parse(manualVolume ?? volumeHint ?? filename.Volume);
        if (assigned.Length > 0)
        {
            return new(assigned.Select(pair => CoverOrder.Parse(pair[0])).Min() ?? volume,
                assigned.Select(pair => CoverOrder.Parse(pair[1])).Min(),
                assigned.Length > 1 || volume.HasValue && filename.Chapter is null && chapterHint is null);
        }
        if (manualVolume is not null) return new(volume, null, true);
        if (inferred.Length > 0)
            return new(CoverOrder.Parse(inferredVolume) ?? volume, inferred.Select(CoverOrder.Parse).Min(), true);
        var chapter = CoverOrder.Parse(chapterHint ?? filename.Chapter ??
            (volume.HasValue || title is null ? null : SeriesSuggestions.ChapterForSelectedTitle(path, title)));
        return new(volume, chapter, volume.HasValue && chapter is null);
    }

    public static CoverSource? First(List<(CoverSource cover, ArchiveCoverOrder order)> choices)
    {
        if (choices.Count == 0) return null;
        var compareChapters = choices.Any(choice => choice.order.Volume is null && choice.order.Chapter.HasValue);
        return choices.MinBy(choice =>
        {
            var order = choice.order;
            return (order.WholeVolume && order.Volume == 1 ? 0 : 1,
                compareChapters && order.Chapter is null ? 1 : 0,
                (compareChapters ? order.Chapter ?? order.Volume : order.Volume ?? order.Chapter) ?? decimal.MaxValue,
                order.WholeVolume ? 0 : 1, order.Chapter ?? decimal.MaxValue);
        }).cover;
    }
}
