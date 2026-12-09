using System.Globalization;

namespace MangaOrganizer.Server;

// Equality is on the normalized number; raw spelling belongs to each claim.
internal sealed record NumericPublicationLabel : IComparable<NumericPublicationLabel>
{
    internal const int MaxInputLength = 4096;
    internal const int MaxDeclaredMembers = 500;
    internal const string WholeNumber = "0*[0-9]{1,6}";
    internal const string Number = WholeNumber + @"(?:\.[0-9]{1,6})?";

    private NumericPublicationLabel(string value) => Value = value;

    public string Value { get; }

    public static NumericPublicationLabel? Parse(string raw)
    {
        if (raw.Length is 0 or > MaxInputLength) return null;
        var dot = raw.IndexOf('.');
        var whole = dot < 0 ? raw.AsSpan() : raw.AsSpan(0, dot);
        var fraction = dot < 0 ? ReadOnlySpan<char>.Empty : raw.AsSpan(dot + 1);
        if (whole.IsEmpty || (dot >= 0 && (fraction.Length is 0 or > 6))) return null;
        foreach (var ch in whole)
            if (!char.IsAsciiDigit(ch)) return null;
        foreach (var ch in fraction)
            if (!char.IsAsciiDigit(ch)) return null;
        var first = 0;
        while (first < whole.Length && whole[first] == '0') first++;
        if (whole.Length - first > 6) return null;
        return new(NormalizeUnchecked(raw));
    }

    // Keep the original BookNumbers normalization for validated legacy callers.
    internal static string NormalizeUnchecked(string value)
    {
        var parts = value.Split('.', 2);
        var whole = parts[0].TrimStart('0');
        if (whole.Length == 0) whole = "0";
        var fraction = parts.Length == 2 ? parts[1].TrimEnd('0') : "";
        return fraction.Length == 0 ? whole : whole + "." + fraction;
    }

    internal int WholePart => int.Parse(Value.Split('.', 2)[0], CultureInfo.InvariantCulture);

    // Match the legacy BookNumbers ordering exactly for numeric labels.
    internal string SortKey
    {
        get
        {
            var digits = Value.Split('.', 2);
            return digits[0].PadLeft(7, '0') + "." +
                (digits.Length == 2 ? digits[1] : "").PadRight(6, '0');
        }
    }

    public int CompareTo(NumericPublicationLabel? other) =>
        other is null ? 1 : string.CompareOrdinal(SortKey, other.SortKey);
}


internal enum ChapterPartKind { Letter, Ordinal, HashOrdinal }

internal sealed record ChapterPart(ChapterPartKind Kind, string RawText, string Value, int? Ordinal)
{
    public string CanonicalSuffix => Kind switch
    {
        ChapterPartKind.Letter => Value.ToLowerInvariant(),
        ChapterPartKind.Ordinal => " Part " + Ordinal!.Value.ToString(CultureInfo.InvariantCulture),
        ChapterPartKind.HashOrdinal => "#" + Ordinal!.Value.ToString(CultureInfo.InvariantCulture),
        _ => RawText
    };
}

internal enum NamedExtraKind { Extra, Special, Prologue, Epilogue, Bonus, Omake, SideStory, Oneshot, Interlude, Afterword }

internal sealed record NamedExtra(NamedExtraKind Kind, string RawText, string CanonicalLabel, string? Title);

internal static class PublicationChapterOrdering
{
    public static string CanonicalLabel(string label)
    {
        var normalized = string.Join(' ', label.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var end = 0;
        while (end < normalized.Length && (char.IsAsciiDigit(normalized[end]) || normalized[end] == '.')) end++;
        var number = end == 0 ? null : NumericPublicationLabel.Parse(normalized[..end]);
        if (number is not null)
        {
            var suffix = normalized[end..].Trim();
            if (suffix.Length == 1 && char.IsAsciiLetter(suffix[0]))
                return number.Value + suffix.ToLowerInvariant();
            if (suffix.StartsWith('#') &&
                int.TryParse(suffix[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var hashOrdinal))
                return number.Value + "#" + hashOrdinal.ToString(CultureInfo.InvariantCulture);
            if (suffix.StartsWith("PART ", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(suffix[5..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var part))
                return number.Value + " Part " + part.ToString(CultureInfo.InvariantCulture);
            return suffix.Length == 0 ? number.Value : number.Value + " " + suffix;
        }

        if (normalized.StartsWith("Extra:", StringComparison.OrdinalIgnoreCase))
            return "Extra: " + normalized[6..].Trim();
        if (normalized.StartsWith("Extra - ", StringComparison.OrdinalIgnoreCase))
            return "Extra: " + normalized[8..].Trim();
        if (normalized.StartsWith("Extra ", StringComparison.OrdinalIgnoreCase))
            return "Extra: " + normalized[6..].Trim();
        var compact = new string(normalized.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return compact switch
        {
            "special" => "Special",
            "prologue" => "Prologue",
            "epilogue" => "Epilogue",
            "bonus" => "Bonus",
            "omake" => "Omake",
            "sidestory" => "Side Story",
            "oneshot" => "Oneshot",
            "interlude" => "Interlude",
            "afterword" => "Afterword",
            _ => normalized
        };
    }

    // Numeric base first; suffix parts are compared without coercing them to
    // decimals. Unknown named extras use a stable ordinal fallback.
    public static string SortKey(string label)
    {
        label = CanonicalLabel(label);
        var end = 0;
        while (end < label.Length && (char.IsAsciiDigit(label[end]) || label[end] == '.')) end++;
        var number = end == 0 ? null : NumericPublicationLabel.Parse(label[..end]);
        if (number is null) return "2" + label.ToUpperInvariant();

        var suffix = label[end..].Trim().ToUpperInvariant();
        if (suffix.StartsWith("PART ", StringComparison.Ordinal) &&
            int.TryParse(suffix[5..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var part))
            suffix = "PART " + part.ToString("D4", CultureInfo.InvariantCulture);
        else if (suffix.StartsWith('#') &&
            int.TryParse(suffix[1..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
            suffix = "#" + ordinal.ToString("D4", CultureInfo.InvariantCulture);
        return "1" + number.SortKey + "." + suffix;
    }
}

internal enum NumberingKind { Chapter, Volume, EditionUnit }
internal enum NumberingNamespace { Unknown, Edition, Absolute, Season }
internal enum EditionKind { Omnibus, Deluxe, Collector, Compilation }

internal sealed record EditionContext(EditionKind Kind, string RawText, int Offset, int Length);

internal enum ReleaseAnnotationKind
{
    Revision, AmbiguousVolumeOrRevision, Status, Year, Source, Language, Resolution, Unclassified, SubtitlePart
}

// Classification is filename evidence, not verified release metadata.
internal sealed record ReleaseAnnotation(ReleaseAnnotationKind Kind, string RawText, int Offset, int Length,
    string Value, int? ChapterClaimOffset = null);

// Keep a season-relative reference separate from the absolute chapter label.
// A link is evidence of the explicit paired syntax, not a global offset map.
internal sealed record SeasonEpisodeAlias(string RawText, int Offset, int Length,
    string RawSeason, NumericPublicationLabel? Season, string RawEpisode, NumericPublicationLabel? Episode,
    NumberingBasis Basis, NumberingConfidence Confidence)
{
    public NumberingNamespace Namespace => NumberingNamespace.Season;
    public int? AbsoluteChapterClaimOffset { get; init; }
}
internal enum NumberingBasis { Filename, AncestorFolder, ArchiveFolder }
internal enum NumberingConfidence { Explicit, Declared, Unresolved }
internal enum ParseDiagnosticCode
{
    InputTooLong, TimedOut, InvalidLabel, AmbiguousNumericSuffix,
    ReversedOrEmptyRange, RangeTooLarge, ChainedRange, CompoundExpression, MultipleClaims, CompoundTooLarge, AmbiguousVolumeOrRevision,
    AmbiguousSeasonEpisode, AmbiguousVolumeMembership, ConflictingVolumeContext
}

internal sealed record PublicationNumberInterval(
    string RawFirst, NumericPublicationLabel First, string RawLast, NumericPublicationLabel Last)
{
    public bool HasWholeNumberSyntax => !RawFirst.Contains('.') && !RawLast.Contains('.');

    // Declared interval evidence is not a verified publication list or pages.
    // Fractional intervals identify only their endpoints, never a decimal step.
    public NumericPublicationLabel[] DeclaredMembers()
    {
        var count = Last.WholePart - First.WholePart + 1;
        if (Last.CompareTo(First) <= 0 || count > NumericPublicationLabel.MaxDeclaredMembers) return [];
        return !HasWholeNumberSyntax ? [First, Last] :
            Enumerable.Range(First.WholePart, count)
                .Select(number => NumericPublicationLabel.Parse(number.ToString(CultureInfo.InvariantCulture))!)
                .ToArray();
    }
}

internal sealed record NumberingClaim(
    NumberingKind Kind,
    NumberingNamespace Namespace,
    NumberingBasis Basis,
    NumberingConfidence Confidence,
    string RawText,
    int Offset,
    int Length,
    string RawLabel,
    NumericPublicationLabel? Label,
    PublicationNumberInterval? Interval)
{
    // The exact join belongs to the following member. The original stem and
    // offsets retain its position without normalizing punctuation or spacing.
    public string? RawJoinBefore { get; init; }

    public bool IsContextualVolumeTag { get; init; }

    // A bare token interpreted only after an independently supplied work prefix.
    public bool IsContextualBare { get; init; }

    public ChapterPart? Part { get; init; }
    public NamedExtra? Extra { get; init; }
    public EditionKind? EditionKind { get; init; }

    // Explicit single volume scope, not inferred edition membership. Keep
    // the originating volume claim's offset so duplicate labels stay distinct.
    public NumericPublicationLabel? VolumeScope { get; init; }
    public int? VolumeClaimOffset { get; init; }
}

internal sealed record ParseDiagnostic(ParseDiagnosticCode Code, int Offset, int Length);

internal sealed record AmbiguousVolumeTag(string RawText, int Offset, int Length, string RawLabel);

// Independent path observations; neither is a verified canonical mapping.
internal sealed record VolumeContextConflict(NumberingClaim Ancestor, NumberingClaim Filename);

internal sealed record ReleaseOrdinal(string RawText, int Offset, int Length, NumericPublicationLabel Label);

internal sealed record ParsedReleaseName(
    string OriginalStem,
    NumberingClaim[] Claims,
    string? ChapterTitleCandidate,
    ParseDiagnostic[] Diagnostics)
{
    public AmbiguousVolumeTag[] AmbiguousVolumeTags { get; init; } = [];
    public SeasonEpisodeAlias[] SeasonAliases { get; init; } = [];
    public EditionContext[] EditionContexts { get; init; } = [];
    public ReleaseAnnotation[] ReleaseAnnotations { get; init; } = [];
    public string? VolumeTitleCandidate { get; init; }
    public string? BundleTitleCandidate { get; init; }
    public VolumeContextConflict? VolumeContextConflict { get; init; }
    public string? SeriesTitleCandidate { get; init; }
    public ReleaseOrdinal? LeadingOrdinal { get; init; }
}
