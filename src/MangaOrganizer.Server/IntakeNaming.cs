using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal sealed record IntakeNamingBlock(string? Field, string? Text = null, string? Prefix = null, string? Suffix = null,
    string? VolumeLabel = null, string? ChapterLabel = null, int VolumePadding = 0, int ChapterPadding = 0);
internal sealed record IntakeNamingPreview(string Example, string ExampleWithoutOptionalFields);

internal static partial class IntakeNaming
{
    public const string DefaultPattern = "{group}{title}{numbering}{language}";
    private const string BlockPatternPrefix = "blocks:";
    private const string InvalidNameCharacters = "<>:\"/\\|?*";
    private static readonly Dictionary<string, IntakeNamingBlock> FieldDefaults = new IntakeNamingBlock[]
    {
        new("group", Prefix: "[", Suffix: "] "), new("title"),
        new("numbering", Prefix: " - ", VolumeLabel: "Vol.", ChapterLabel: "Ch."),
        new("volume", Prefix: " ", VolumeLabel: "Vol."), new("chapter", Prefix: " ", ChapterLabel: "Ch."),
        new("language", Prefix: " (", Suffix: ")"), new("edition", Prefix: " (", Suffix: ")"),
        new("color", Prefix: " (", Suffix: ")"), new("censorship", Prefix: " (", Suffix: ")"),
        new("year", Prefix: " (", Suffix: ")"), new("original")
    }.ToDictionary(block => block.Field!, StringComparer.Ordinal);

    public static IReadOnlyList<IntakeNamingBlock> Fields { get; } = [.. FieldDefaults.Values];
    public static IReadOnlyList<IntakeNamingBlock> DefaultBlocks { get; } = FromPattern(DefaultPattern);

    public static bool ValidPattern(string? pattern) =>
        pattern is { Length: > 0 and <= 300 } && ValidText(pattern, 300) &&
        !Token().Replace(pattern, "").Any(character => character is '{' or '}') &&
        Token().Matches(pattern).All(token => FieldDefaults.ContainsKey(token.Groups[1].Value)) &&
        (pattern.Contains("{title}", StringComparison.Ordinal) || pattern.Contains("{original}", StringComparison.Ordinal));

    public static bool ValidBlocks(IntakeNamingBlock?[]? blocks) =>
        blocks is { Length: > 0 and <= 100 } && blocks.All(ValidBlock) &&
        blocks.Any(block => block?.Field is "title" or "original");

    private static bool ValidBlock(IntakeNamingBlock? block)
    {
        if (block is null) return false;
        var volume = block.Field is "numbering" or "volume";
        var chapter = block.Field is "numbering" or "chapter";
        return (block.Field is null ? block.Text is not null : FieldDefaults.ContainsKey(block.Field) && block.Text is null) &&
            ValidText(block.Text, 300) && ValidText(block.Prefix, 32) && ValidText(block.Suffix, 32) &&
            (block.Field is not null || (block.Prefix is null && block.Suffix is null)) &&
            (volume ? ValidText(block.VolumeLabel, 16) && block.VolumePadding is >= 0 and <= 8 : block.VolumeLabel is null && block.VolumePadding == 0) &&
            (chapter ? ValidText(block.ChapterLabel, 16) && block.ChapterPadding is >= 0 and <= 8 : block.ChapterLabel is null && block.ChapterPadding == 0);
    }

    private static bool ValidText(string? text, int maxLength) => text is null ||
        (text.Length <= maxLength && !text.Any(character => char.IsControl(character) || InvalidNameCharacters.Contains(character)));

    public static string EncodeBlocks(IntakeNamingBlock?[] blocks) =>
        BlockPatternPrefix + JsonSerializer.Serialize(blocks, JsonSerializerOptions.Web);

    public static IReadOnlyList<IntakeNamingBlock> ReadBlocks(string pattern)
    {
        if (ValidPattern(pattern)) return FromPattern(pattern);
        if (pattern.StartsWith(BlockPatternPrefix, StringComparison.Ordinal))
        {
            try
            {
                var blocks = JsonSerializer.Deserialize<IntakeNamingBlock[]>(pattern.AsSpan(BlockPatternPrefix.Length), JsonSerializerOptions.Web);
                if (ValidBlocks(blocks)) return blocks!;
            }
            catch (JsonException) { }
        }
        return DefaultBlocks;
    }

    private static IReadOnlyList<IntakeNamingBlock> FromPattern(string pattern)
    {
        var blocks = new List<IntakeNamingBlock>();
        var position = 0;
        foreach (Match token in Token().Matches(pattern))
        {
            if (token.Index > position) blocks.Add(new(null, Text: pattern[position..token.Index]));
            blocks.Add(FieldDefaults[token.Groups[1].Value]);
            position = token.Index + token.Length;
        }
        if (position < pattern.Length) blocks.Add(new(null, Text: pattern[position..]));
        return blocks;
    }

    public static IntakeNamingPreview Examples(IReadOnlyList<IntakeNamingBlock> blocks) => new(
        PathFor("Northbound v03.cbz", "Northbound", 2024, "3", "24", [], false,
            blocks, new("en", "full-color", "uncensored", "Digital", "Blue Harbor", 1)),
        PathFor("Northbound.cbz", "Northbound", null, null, null, [], true,
            blocks, new(null, "unknown", "unknown", null, null, 0)));

    public static string PathFor(string original, string title, int? year, string? volume, string? chapter,
        IReadOnlyList<string[]> assigned, bool oneShot, IReadOnlyList<IntakeNamingBlock> blocks, ReleaseTags tags,
        string[]? inferredChapters = null, string? manualVolume = null)
    {
        title = SafeTitle(title);
        if (title.Length == 0) return original;
        var folder = year is > 0 ? $"{title} ({year})" : title;
        // Reviewed membership overrides scanned hints, including an explicit
        // unscoped assignment or a whole-volume decision. Inferred members
        // must be supplied independently of the inventory's coverage toggle.
        var expected = assigned.Select(item => new PublicationCoverageMember(
            item[0].Length == 0 ? null : item[0], item[1])).Distinct().ToArray();
        var unreviewed = expected.Length == 0 && manualVolume is null;
        if (expected.Length == 0 && manualVolume is not null)
        {
            volume = manualVolume;
            chapter = null;
        }
        else if (expected.Length == 0 && !oneShot && (chapter is null || inferredChapters is { Length: > 0 }))
        {
            var declared = ReleaseNameParser.DeclaredCoverageForPath(original, title);
            if (inferredChapters is { Length: > 0 })
            {
                expected = inferredChapters.Select(label => new PublicationCoverageMember(volume, label)).Distinct().ToArray();
                // A conflicting declaration (including an extra absent from
                // inferred coverage) must not be silently discarded.
                if (declared is not null && !declared.ToHashSet().SetEquals(expected)) return original;
            }
            else if (declared is { Length: > 1 } && chapter is null)
                expected = declared;
            else if (chapter is null && ReleaseNameParser.ParsePathStem(original, title).Claims.Any(claim =>
                claim.Kind == NumberingKind.Chapter && (claim.Interval is not null || claim.Confidence == NumberingConfidence.Unresolved)))
                return original; // No exact member list for this declaration.
        }
        var assignedVolumes = expected.GroupBy(item => item.Volume)
            .OrderBy(part => part.Key is null ? "" : NumericPublicationLabel.Parse(part.Key)?.SortKey ?? part.Key,
                StringComparer.Ordinal).ToArray();
        var splitVolumeBlock = blocks.FirstOrDefault(block => block.Field == "volume");
        if (expected.Length > 0)
        {
            volume = assignedVolumes is [var onlyVolume] ? onlyVolume.Key : null;
            chapter = expected is [var single] ? single.Chapter : null;
            oneShot = false; // Explicit membership is not an implicit one-shot label.
        }

        var originalStem = Path.GetFileNameWithoutExtension(original);
        var filename = string.Concat(blocks.Select(Render));
        var stem = SafeComponent(filename);
        var extension = Path.GetExtension(original);
        if (stem.Length == 0 || Encoding.UTF8.GetByteCount(stem + extension) > 220) return original;
        var target = $"{folder}/{stem}{extension}";
        // Single legacy numeric/whole-volume patterns remain customizable.
        // Complex member sets and named labels must round-trip exactly; do
        // not offer a misleading rename if a template cannot encode them.
        if ((expected.Length > 1 || expected.Any(member => !char.IsAsciiDigit(member.Chapter[0]) ||
                NumericPublicationLabel.Parse(member.Chapter) is null)) &&
            (ReleaseNameParser.DeclaredCoverageForPath(target, title) is not { } roundTrip ||
                !roundTrip.ToHashSet().SetEquals(expected))) return original;
        if (unreviewed && !PreservesNumberingEvidence(original, target, title)) return original;
        return target;

        string Render(IntakeNamingBlock block)
        {
            if (block.Field is null) return block.Text ?? "";
            // Legacy patterns sanitize an unwrapped original stem together with its surrounding text.
            if (block.Field == "original" && string.IsNullOrEmpty(block.Prefix) && string.IsNullOrEmpty(block.Suffix))
                return originalStem;
            var value = block.Field switch
            {
                "group" => tags.Group,
                "title" => title,
                "numbering" => assignedVolumes.Length > 1
                    ? ScopedChapters(block)
                    : string.Join(' ', new[] { VolumeLabel(volume, block), Chapter(block) }.Where(HasValue)),
                // Split templates cannot separate qualified scopes without
                // losing membership. The chapter block owns the full groups.
                "volume" => assignedVolumes.Length > 1 ? null : VolumeLabel(volume, block),
                "chapter" => assignedVolumes.Length > 1 ? ScopedChapters(block) : Chapter(block),
                "language" => LanguageName(tags.Language),
                "edition" => tags.Edition,
                "color" => tags.Color == "unknown" ? null : tags.Color.Replace('-', ' '),
                "censorship" => tags.Censorship == "unknown" ? null : tags.Censorship,
                "year" => year?.ToString(CultureInfo.InvariantCulture),
                "original" => originalStem,
                _ => null,
            };
            return value is null || (value = SafeComponent(value)).Length == 0 ? "" : block.Prefix + value + block.Suffix;
        }

        string ScopedChapters(IntakeNamingBlock block) =>
            string.Join(" + ", assignedVolumes.Select(part => string.Join(' ',
                new[] { VolumeLabel(part.Key, block.Field == "chapter" ? splitVolumeBlock ?? block with { VolumeLabel = "Vol." } : block),
                    ChaptersLabel(part.Select(item => item.Chapter), block) }.Where(HasValue))));

        string? Chapter(IntakeNamingBlock block) =>
            oneShot ? null : expected.Length > 0 ? ChaptersLabel(expected.Select(item => item.Chapter), block) :
            chapter is null ? null : ChaptersLabel([chapter], block);
    }

    // Preserve rich unreviewed declarations before offering a rename.
    // Reviewed assignments and simple legacy custom templates stay authoritative.
    private static bool PreservesNumberingEvidence(string original, string target, string title)
    {
        var source = ReleaseNameParser.ParsePathStem(original, title);
        var hasPartsOrExtras = source.Claims.Any(c => c.Part is not null || c.Extra is not null);
        var hasMultipleVolumes = source.Claims.Count(c => c.Kind == NumberingKind.Volume) > 1;
        var sourceMembers = hasPartsOrExtras || hasMultipleVolumes
            ? ReleaseNameParser.DeclaredCoverageForPath(original, title) : null;
        // Explicitly qualified multi-volume sets may be rewritten as equivalent
        // sorted/compressed ranges. Unqualified volume collections still need
        // all their independent declarations preserved.
        var rich = source.SeasonAliases.Length > 0 || source.EditionContexts.Length > 0 ||
            source.AmbiguousVolumeTags.Length > 0 || source.VolumeContextConflict is not null ||
            source.ReleaseAnnotations.Any(a => a.Kind == ReleaseAnnotationKind.Revision && a.ChapterClaimOffset.HasValue) ||
            source.Claims.Any(c => c.Kind == NumberingKind.EditionUnit ||
                c.Kind == NumberingKind.Volume && c.Interval is not null ||
                c.Confidence == NumberingConfidence.Unresolved) ||
            hasMultipleVolumes && sourceMembers is null ||
            source.Diagnostics.Any(d => d.Code == ParseDiagnosticCode.AmbiguousVolumeMembership);
        if (!rich && !hasPartsOrExtras && !hasMultipleVolumes) return true;
        if (source.VolumeContextConflict is not null || source.Claims.Any(c => c.Confidence == NumberingConfidence.Unresolved) ||
            source.Diagnostics.Any(d => d.Code == ParseDiagnosticCode.AmbiguousVolumeMembership)) return original == target;
        if (hasPartsOrExtras || hasMultipleVolumes && sourceMembers is not null)
        {
            var roundTrip = ReleaseNameParser.DeclaredCoverageForPath(target, title);
            if (sourceMembers is null || roundTrip is null || !sourceMembers.ToHashSet().SetEquals(roundTrip)) return false;
        }
        if (!rich) return true;
        var candidate = ReleaseNameParser.ParsePathStem(target, title);
        return source.Claims.Select(ClaimKey).SequenceEqual(candidate.Claims.Select(ClaimKey)) &&
            source.EditionContexts.Select(c => c.Kind).SequenceEqual(candidate.EditionContexts.Select(c => c.Kind)) &&
            source.SeasonAliases.Select(AliasKey).SequenceEqual(candidate.SeasonAliases.Select(AliasKey)) &&
            source.AmbiguousVolumeTags.Select(t => t.RawLabel).SequenceEqual(candidate.AmbiguousVolumeTags.Select(t => t.RawLabel)) &&
            source.ReleaseAnnotations.Where(a => a.Kind == ReleaseAnnotationKind.Revision && a.ChapterClaimOffset.HasValue)
                .Select(a => a.Value).SequenceEqual(candidate.ReleaseAnnotations.Where(a => a.Kind == ReleaseAnnotationKind.Revision &&
                    a.ChapterClaimOffset.HasValue).Select(a => a.Value));

        static object ClaimKey(NumberingClaim c) => (c.Kind, c.Namespace, c.Confidence, c.Label?.Value,
            c.Interval?.First.Value, c.Interval?.Last.Value, c.Interval?.HasWholeNumberSyntax,
            c.Part?.CanonicalSuffix, c.Extra?.CanonicalLabel, c.EditionKind, c.VolumeScope?.Value);
        static object AliasKey(SeasonEpisodeAlias a) => (a.Season?.Value, a.Episode?.Value, a.Confidence,
            a.AbsoluteChapterClaimOffset.HasValue);
    }

    private static bool HasValue(string? value) => !string.IsNullOrEmpty(value);

    private static string? VolumeLabel(string? value, IntakeNamingBlock block) =>
        string.IsNullOrEmpty(value) ? null : (block.VolumeLabel ?? "") + Pad(value, block.VolumePadding);

    private static string ChaptersLabel(IEnumerable<string> items, IntakeNamingBlock block)
    {
        var labels = items.Where(item => item.Length > 0).Distinct(StringComparer.Ordinal)
            .OrderBy(PublicationChapterOrdering.SortKey, StringComparer.Ordinal).ToArray();
        var result = new List<string>();
        for (var index = 0; index < labels.Length; index++)
        {
            var label = labels[index];
            var number = NumericPublicationLabel.Parse(label);
            if (number is not null && !number.Value.Contains('.'))
            {
                var end = index;
                var last = number.WholePart;
                while (end + 1 < labels.Length && NumericPublicationLabel.Parse(labels[end + 1]) is { } next &&
                    !next.Value.Contains('.') && next.WholePart == last + 1)
                {
                    end++;
                    last++;
                }
                if (end > index)
                {
                    // Compress only complete contiguous integer membership.
                    // Do not fill holes or collapse fractional/part labels.
                    label += "-" + labels[end];
                    index = end;
                }
            }
            // The colon separating a named extra from its title is not legal
            // on Windows. The shared lexer recognizes this safe spelling.
            if (label.StartsWith("Extra: ", StringComparison.Ordinal))
                label = "Extra - " + label[7..];
            result.Add(char.IsAsciiDigit(label[0]) ?
                (block.ChapterLabel ?? "") + Pad(label, block.ChapterPadding) : label);
        }
        return string.Join('+', result);
    }

    private static string Pad(string value, int width) => width == 0 ? value : LeadingNumber().Replace(value,
        match => match.Groups[1].Value + match.Groups[2].Value.PadLeft(width, '0'));

    private static string? LanguageName(string? code)
    {
        if (code is null) return null;
        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            return culture.ThreeLetterISOLanguageName == "ivl" ? code : culture.EnglishName;
        }
        catch (CultureNotFoundException) { return code; }
    }

    private static string SafeTitle(string input)
    {
        var title = string.Concat(input.EnumerateRunes().Take(75).Select(character => character.ToString()));
        return SafeComponent(title);
    }

    private static string SafeComponent(string input)
    {
        var result = new StringBuilder();
        foreach (var character in input.EnumerateRunes())
        {
            if (Rune.IsControl(character) || character.IsAscii && InvalidNameCharacters.Contains((char)character.Value))
                result.Append(' ');
            else
                result.Append(character.ToString());
        }
        var safe = string.Join(' ', result.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');
        // Device names form reserved path components on Windows, even when followed by a dot.
        var stem = safe.Split('.', 2)[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && "0123456789¹²³".Contains(stem[3]))
            safe = "_" + safe;
        return safe.StartsWith(".manga-organizer-", StringComparison.OrdinalIgnoreCase) ? "_" + safe : safe;
    }

    [GeneratedRegex(@"{([a-z]+)}", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex(@"(^|[+\-])([0-9]+)", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingNumber();
}
