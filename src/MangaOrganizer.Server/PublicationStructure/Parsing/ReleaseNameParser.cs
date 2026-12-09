using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

// Pure filename/component parsing: no catalog, archive or filesystem access.
internal static partial class ReleaseNameParser
{
    internal const string VolumeMarker = "volume|vol|v|tome|t";
    internal const string ChapterMarker = "chapter|chapitre|chap|ch|c|capítulo|capitulo|cap|kapitel|episode|ep";
    private const string NumericToken = @"[0-9]+(?:\.[0-9]+)*";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const int MatchTimeoutMs = 100;

    public static ParsedReleaseName ParseStem(string stem, NumberingBasis basis = NumberingBasis.Filename)
    {
        if (stem.Length > NumericPublicationLabel.MaxInputLength)
            return new(stem, [], null, [new(ParseDiagnosticCode.InputTooLong, 0, stem.Length)]);
        try
        {
            var claims = new List<NumberingClaim>();
            var diagnostics = new List<ParseDiagnostic>();
            string? chapterTitle = null;
            foreach (Match match in MarkedNumber().Matches(stem))
            {
                // Preserve the existing marker boundary; T1.1920px is not a
                // volume. Expanded bracket/part grammar is a later T02 slice.
                var token = match.Groups["number"];
                if (!IsBoundary(stem.AsSpan(token.Index + token.Length))) continue;
                var kind = match.Groups["volume"].Success ? NumberingKind.Volume : NumberingKind.Chapter;
                claims.Add(ReadClaim(stem, match.Index, token, kind, basis, diagnostics, out var title));
                if (kind == NumberingKind.Chapter && title is not null) chapterTitle = title;
            }
            if (claims.Count == 0 && basis == NumberingBasis.Filename &&
                NumericPublicationLabel.Parse(stem) is { } bare)
                claims.Add(new(NumberingKind.Chapter, NumberingNamespace.Unknown, basis,
                    NumberingConfidence.Explicit, stem, 0, stem.Length, stem, bare, null));

            foreach (var group in claims.GroupBy(claim => claim.Kind).Where(group => group.Count() > 1))
            {
                var first = group.First();
                var last = group.Last();
                diagnostics.Add(new(ParseDiagnosticCode.MultipleClaims, first.Offset,
                    Math.Max(first.Length, last.Offset + last.Length - first.Offset)));
                if (group.Key == NumberingKind.Chapter) chapterTitle = null;
            }
            return new(stem, claims.ToArray(), chapterTitle, diagnostics.ToArray());
        }
        catch (RegexMatchTimeoutException)
        {
            // Never return partially parsed input as a safe single hint.
            return new(stem, [], null, [new(ParseDiagnosticCode.TimedOut, 0, stem.Length)]);
        }
    }

    private static NumberingClaim ReadClaim(string stem, int offset, Group token, NumberingKind kind,
        NumberingBasis basis, List<ParseDiagnostic> diagnostics, out string? title)
    {
        title = null;
        var tokenEnd = token.Index + token.Length;
        var suffix = stem[tokenEnd..];
        var ns = kind == NumberingKind.Volume ? NumberingNamespace.Edition : NumberingNamespace.Unknown;
        NumberingClaim Claim(NumberingConfidence confidence, int end, NumericPublicationLabel? label = null,
            PublicationNumberInterval? interval = null) =>
            new(kind, ns, basis, confidence, stem[offset..end], offset, end - offset, token.Value, label, interval);
        NumberingClaim Unresolved(ParseDiagnosticCode code, int end)
        {
            diagnostics.Add(new(code, offset, end - offset));
            return Claim(NumberingConfidence.Unresolved, end);
        }
        var first = NumericPublicationLabel.Parse(token.Value);
        if (first is null || MalformedDecimalTail(suffix.AsSpan()))
            return Unresolved(ParseDiagnosticCode.InvalidLabel, stem.Length);
        if (StartsCompound(suffix.AsSpan())) return Unresolved(ParseDiagnosticCode.CompoundExpression, stem.Length);

        var trimmed = suffix.AsSpan().TrimStart();
        if (trimmed.IsEmpty || !IsDash(trimmed[0]) ||
            trimmed[1..].TrimStart().IsEmpty || !char.IsAsciiDigit(trimmed[1..].TrimStart()[0]))
            return Claim(NumberingConfidence.Explicit, tokenEnd, first);

        // T02A numeric subtitle classifier, shared by both hints and ranges.
        // A fully spaced dash followed by numeric lexical text is a title.
        if (kind == NumberingKind.Chapter && NumericTitleTail().Match(suffix) is { Success: true } text)
        {
            var body = text.Groups["text"].Value;
            if (!MarkedNumber().Matches(body).Cast<Match>().Any(marker =>
                    IsBoundary(body.AsSpan(marker.Index + marker.Length))) &&
                text.Groups["before"].Success && text.Groups["after"].Success)
            {
                title = trimmed[1..].TrimStart().ToString();
                return Claim(NumberingConfidence.Explicit, tokenEnd, first);
            }
            return Unresolved(ParseDiagnosticCode.AmbiguousNumericSuffix, stem.Length);
        }

        var endpoint = RangeTail().Match(suffix);
        if (!endpoint.Success)
            return Unresolved(ParseDiagnosticCode.AmbiguousNumericSuffix, stem.Length);
        var endToken = endpoint.Groups["last"];
        var rangeEnd = tokenEnd + endpoint.Length;
        var tail = stem.AsSpan(rangeEnd);
        if (MalformedDecimalTail(tail)) return Unresolved(ParseDiagnosticCode.InvalidLabel, stem.Length);
        if (StartsCompound(tail)) return Unresolved(ParseDiagnosticCode.CompoundExpression, stem.Length);
        if (!IsBoundary(tail)) return Unresolved(ParseDiagnosticCode.AmbiguousNumericSuffix, stem.Length);
        var rest = tail.TrimStart();
        if (!rest.IsEmpty && IsDash(rest[0]) && !rest[1..].TrimStart().IsEmpty &&
            char.IsAsciiDigit(rest[1..].TrimStart()[0]))
            return Unresolved(ParseDiagnosticCode.ChainedRange, stem.Length);
        var last = NumericPublicationLabel.Parse(endToken.Value);
        if (last is null) return Unresolved(ParseDiagnosticCode.InvalidLabel, rangeEnd);
        if (last.CompareTo(first) <= 0) return Unresolved(ParseDiagnosticCode.ReversedOrEmptyRange, rangeEnd);
        if (last.WholePart - first.WholePart + 1 > NumericPublicationLabel.MaxDeclaredMembers)
            return Unresolved(ParseDiagnosticCode.RangeTooLarge, rangeEnd);
        return Claim(NumberingConfidence.Declared, rangeEnd, interval: new(token.Value, first, endToken.Value, last));
    }

    private static bool MalformedDecimalTail(ReadOnlySpan<char> value) =>
        value.Length > 1 && value[0] == '.' && (value[1] == '.' || char.IsAsciiDigit(value[1]));

    // Until full compound parsing lands, do not flatten list expressions.
    private static bool StartsCompound(ReadOnlySpan<char> value)
    {
        value = value.TrimStart();
        return !value.IsEmpty && value[0] is ',' or '+' or '&';
    }

    private static bool IsDash(char value) => value is '-' or '–' or '—';

    private static bool IsBoundary(ReadOnlySpan<char> value) => value.IsEmpty ||
        char.IsWhiteSpace(value[0]) || value[0] is '.' or '[' or '(' or ')' or '_' or '-' or '–' or '—' or ',' or '+' or '&';

    private static bool CannotProject(ParsedReleaseName result) => result.Diagnostics.Any(diagnostic =>
        diagnostic.Code is ParseDiagnosticCode.InputTooLong or ParseDiagnosticCode.TimedOut);

    private static NumberingClaim[] OfKind(ParsedReleaseName result, NumberingKind kind) =>
        result.Claims.Where(claim => claim.Kind == kind).ToArray();

    private static string? Hint(NumberingClaim[] claims, bool useRangeStart) =>
        claims.Length == 1 && claims[0].Confidence != NumberingConfidence.Unresolved
            ? claims[0].Label?.Value ?? (useRangeStart ? claims[0].Interval?.First.Value : null)
            : null;

    // BookNumbers delegates scan/cover/legacy consumers here. Intervals only
    // have a start hint for explicit sorting, not for single-volume coverage.
    internal static (string? Volume, string? Chapter) CompatibilityHints(string path, bool useRangeStart)
    {
        if (path.Length > 32768) return (null, null);
        var parts = path.Split('/');
        var parsed = ParseStem(Path.GetFileNameWithoutExtension(parts[^1]));
        if (CannotProject(parsed)) return (null, null);
        var volumeClaims = OfKind(parsed, NumberingKind.Volume);
        var volume = Hint(volumeClaims, useRangeStart);
        var chapter = Hint(OfKind(parsed, NumberingKind.Chapter), useRangeStart);
        if (volumeClaims.Length == 0)
        {
            for (var index = parts.Length - 2; index >= 0; index--)
            {
                var ancestor = ParseStem(parts[index], NumberingBasis.AncestorFolder);
                if (CannotProject(ancestor)) break;
                var claims = OfKind(ancestor, NumberingKind.Volume);
                if (claims.Length == 0) continue;
                // A directory interval is context, not every child's volume.
                volume = Hint(claims, useRangeStart: false);
                break;
            }
        }
        return (volume, chapter);
    }

    internal static string[]? ExplicitChapterRange(string stem)
    {
        var chapters = OfKind(ParseStem(stem), NumberingKind.Chapter);
        if (chapters.Length != 1 || chapters[0].Interval is not { HasWholeNumberSyntax: true } range)
            return null;
        return range.DeclaredMembers().Select(label => label.Value).ToArray();
    }

    [GeneratedRegex(@"(?<![^\s._–—-])(?:(?<volume>" + VolumeMarker + ")|(?<chapter>" + ChapterMarker +
        @"))[\s._-]*(?<number>" + NumericToken + ")", Options, MatchTimeoutMs)]
    private static partial Regex MarkedNumber();

    [GeneratedRegex(@"^(?<before>\s+)?[-–—](?<after>\s+)?[0-9]+(?:\.[0-9]+)?(?:\s+|[-–—])(?<text>\p{L}.*)$",
        RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex NumericTitleTail();

    [GeneratedRegex(@"^\s*[-–—]\s*(?<last>" + NumericToken + ")", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex RangeTail();
}
