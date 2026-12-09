using System.Text;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal static partial class ReleaseNameParser
{
    private static readonly HashSet<string> GenericFolders = new(StringComparer.Ordinal)
    {
        "archive", "books", "chapters", "comics", "doujin", "doujinshi", "downloads", "import", "imports", "incoming",
        "intake", "library", "manga", "mangas", "misc", "new", "series", "unsorted", "volumes",
    };

    internal static bool IsGenericSeriesFolder(string title)
    {
        if (title.Length > NumericPublicationLabel.MaxInputLength) return true;
        try
        {
            var words = TitleWord().Matches(title.Normalize(NormalizationForm.FormKC));
            return words.Count == 1 && GenericFolders.Contains(words[0].Value.ToLowerInvariant());
        }
        catch (RegexMatchTimeoutException) { return true; }
        catch (ArgumentException) { return true; } // Invalid UTF-16 cannot corroborate a title.
    }

    // The title is supplied by the caller (reviewed title/alias or an
    // independently observed ancestor). Never manufacture it by stripping
    // an uncorroborated filename suffix and immediately trusting the result.
    internal static ParsedReleaseName? ParseForTitle(string stem, string title, NumberingBasis basis = NumberingBasis.Filename)
    {
        if (stem.Length > NumericPublicationLabel.MaxInputLength || title.Length > NumericPublicationLabel.MaxInputLength)
            return null;
        try
        {
            var end = TitlePrefixEnd(stem, title);
            if (end < 0)
            {
                // The default naming template may put a release group before
                // the verified work title. Preserve original source offsets
                // while matching the title after complete leading tags.
                var prefix = 0;
                foreach (System.Text.RegularExpressions.Match tag in Tag().Matches(stem))
                {
                    if (tag.Index != prefix) break;
                    prefix = tag.Index + tag.Length;
                    while (prefix < stem.Length && char.IsWhiteSpace(stem[prefix])) prefix++;
                    var matched = TitlePrefixEnd(stem[prefix..], title);
                    if (matched >= 0) { end = prefix + matched; break; }
                }
            }
            if (end < 0) return null;
            var start = SkipTitleSeparator(stem, end);
            var result = ParseCore(stem, basis, start, title);
            if (AnnotationsOnly().IsMatch(stem[start..])) return result;
            var firstOffset = result.Claims.FirstOrDefault()?.Offset ?? result.SeasonAliases.FirstOrDefault()?.Offset;
            // Numbering must be immediately after the protected work prefix
            // (allow a leading release ordinal before the explicit marker).
            return firstOffset == start || result.LeadingOrdinal?.Offset == start ? result : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
        catch (ArgumentException) { return null; } // Invalid UTF-16 comparison input.
    }

    private static int TitlePrefixEnd(string stem, string title)
    {
        title = title.Trim();
        if (title.Length == 0) return -1;
        if (stem.StartsWith(title, StringComparison.OrdinalIgnoreCase) &&
            (stem.Length == title.Length || IsTitleBoundary(stem[title.Length])))
            return title.Length;

        // Compare whole Unicode words without losing raw source offsets.
        // Exact punctuation wins above; a digit followed immediately by a
        // decimal point is never a separator for a new bare number.
        var expected = TitleWord().Matches(title.Normalize(NormalizationForm.FormKC)).Cast<Match>()
            .Select(word => word.Value).ToArray();
        if (expected.Length == 0) return -1;
        var actual = TitleWord().Matches(stem);
        if (actual.Count < expected.Length || actual[0].Index != 0) return -1;
        for (var i = 0; i < expected.Length; i++)
            if (!actual[i].Value.Normalize(NormalizationForm.FormKC).Equals(expected[i], StringComparison.OrdinalIgnoreCase))
                return -1;
        var last = actual[expected.Length - 1];
        var end = last.Index + last.Length;
        return end == stem.Length || IsTitleBoundary(stem[end]) ? end : -1;
    }

    private static bool IsTitleBoundary(char ch) =>
        char.IsWhiteSpace(ch) || ch is '-' or '–' or '—' or '_' or '(' or '[';

    private static int SkipTitleSeparator(string stem, int offset)
    {
        while (offset < stem.Length && (char.IsWhiteSpace(stem[offset]) || stem[offset] is '-' or '–' or '—' or '_'))
            offset++;
        return offset;
    }

    private static bool ValidContextualBare(string stem, NumberingClaim claim, int end)
    {
        if (ReleaseYear().IsMatch(claim.Label?.Value ?? claim.Interval?.First.Value ?? claim.RawLabel) ||
            (claim.Interval is { } interval && ReleaseYear().IsMatch(interval.Last.Value))) return false;
        if (end == stem.Length) return true;
        if (ListJoin().IsMatch(stem, end)) return true;
        var tail = stem[end..];
        if (AnnotationsOnly().IsMatch(tail)) return true;
        // A following exact volume marker is allowed by the existing scope
        // classifier. Do not turn resolution tokens or broken hash parts into
        // a truncated single chapter.
        var next = MarkedNumber().Match(stem, end);
        if (next.Success && IsDirectGap(stem.AsSpan(end, next.Index - end))) return true;
        return ExplicitSubtitle().IsMatch(tail) || LexicalSubtitle().IsMatch(tail);
    }

    private static ReleaseOrdinal? ReadLeadingOrdinal(string stem, int start)
    {
        var order = LeadingOrder().Match(stem, start);
        if (!order.Success || NumericPublicationLabel.Parse(order.Groups["number"].Value) is not { } label) return null;
        var end = order.Index + order.Length;
        var marked = MarkedNumber().Match(stem, end);
        if (!marked.Success || marked.Index != end) return null;
        return new(order.Value, order.Index, order.Length, label);
    }

    // A sibling-grouping candidate is not a publication claim on its own.
    // Its numeric interpretation uses the same core lexer as verified titles.
    // Only terminal expressions qualify here; lexical subtitles require an
    // independent title instead of guessing where the work name ends.
    internal static (string Title, NumberingClaim Claim)? BareSuffixCandidate(string stem)
    {
        if (stem.Length > NumericPublicationLabel.MaxInputLength) return null;
        try
        {
            var plain = ParseStem(stem);
            if (plain.Claims.Length != 0 || IsComplex(plain)) return null;
            foreach (Match match in BareCandidateStart().Matches(stem).Cast<Match>().Take(32))
            {
                var offset = match.Index;
                var title = stem[..offset].TrimEnd().TrimEnd('-', '–', '—', '_').TrimEnd();
                if (!title.Any(char.IsLetter)) continue;
                var parsed = ParseCore(stem, NumberingBasis.Filename, offset, title);
                if (parsed.Claims is not [var claim] || !claim.IsContextualBare) continue;
                if (claim.Confidence == NumberingConfidence.Unresolved) return null;
                if (!AnnotationsOnly().IsMatch(stem[(claim.Offset + claim.Length)..])) continue;
                return (title, claim);
            }
            return null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    internal static string? ContextualChapter(string stem, string title)
    {
        var parsed = ParseForTitle(stem, title);
        if (parsed is null || parsed.SeasonAliases.Length != 0 || parsed.EditionContexts.Length != 0 ||
            parsed.Claims is not [var claim] || !claim.IsContextualBare) return null;
        return Hint(parsed.Claims, false);
    }

    // Filename and ancestor interpretations remain separate. A collection
    // ancestor may corroborate the work prefix, but does not supply its
    // range members as individual chapter or volume hints.
    internal static ParsedReleaseName ParsePathStem(string path, string? knownSeriesTitle = null)
    {
        if (path.Length > 32768) return new(path, [], null, [new(ParseDiagnosticCode.InputTooLong, 0, path.Length)]);
        var parts = path.Split('/');
        var stem = Path.GetFileNameWithoutExtension(parts[^1]);
        if (knownSeriesTitle is not null && ParseForTitle(stem, knownSeriesTitle) is { } known)
            return ApplyAncestorVolumeContext(known, parts);
        ParsedReleaseName? contextual = null;
        for (var index = parts.Length - 2; index >= 0; index--)
        {
            var title = AncestorTitle(parts[index]);
            if (title is null || IsGenericSeriesFolder(title) ||
                (contextual?.SeriesTitleCandidate?.Length ?? -1) >= title.Length) continue;
            var candidate = ParseForTitle(stem, title);
            if (candidate is not null) contextual = candidate;
        }
        return ApplyAncestorVolumeContext(contextual ?? ParseStem(stem), parts);
    }

    private static NumberingClaim[] NearestAncestorVolumeClaims(string[] parts)
    {
        for (var index = parts.Length - 2; index >= 0; index--)
        {
            var ancestor = ParseStem(parts[index], NumberingBasis.AncestorFolder);
            if (CannotProject(ancestor) || ancestor.EditionContexts.Length > 0 ||
                ancestor.Claims.Any(item => item.Kind == NumberingKind.EditionUnit)) break;
            var claims = OfKind(ancestor, NumberingKind.Volume);
            if (claims.Length != 0) return claims;
        }
        return [];
    }

    private static ParsedReleaseName ApplyAncestorVolumeContext(ParsedReleaseName parsed, string[] parts)
    {
        if (OfKind(parsed, NumberingKind.Volume) is not [{ IsContextualVolumeTag: true, Label: not null } suffix] ||
            NearestAncestorVolumeClaims(parts) is not [{ Label: not null, Confidence: NumberingConfidence.Explicit } ancestor] ||
            ancestor.Label == suffix.Label) return parsed;
        // Retain both raw observations; prefer the parent only as a hint.
        return parsed with
        {
            Claims = parsed.Claims.Where(c => c != suffix).Select(c => c.VolumeClaimOffset == suffix.Offset
                ? c with { VolumeScope = null, VolumeClaimOffset = null } : c).ToArray(),
            VolumeContextConflict = new(ancestor, suffix),
            AmbiguousVolumeTags = [.. parsed.AmbiguousVolumeTags, new(suffix.RawText, suffix.Offset, suffix.Length, suffix.RawLabel)],
            Diagnostics = [.. parsed.Diagnostics, new(ParseDiagnosticCode.ConflictingVolumeContext, suffix.Offset, suffix.Length)],
            ReleaseAnnotations = [.. parsed.ReleaseAnnotations, new(ReleaseAnnotationKind.AmbiguousVolumeOrRevision,
                suffix.RawText, suffix.Offset, suffix.Length, suffix.RawText[1..^1].Trim())]
        };
    }

    private static string? AncestorTitle(string component)
    {
        if (component.Length == 0 || component.Length > NumericPublicationLabel.MaxInputLength) return null;
        try
        {
            var parsed = ParseStem(component, NumberingBasis.AncestorFolder);
            if (CannotProject(parsed) || parsed.Claims.Any(claim => claim.Confidence == NumberingConfidence.Unresolved)) return null;
            if (parsed.Claims.Length > 0 || parsed.SeasonAliases.Length > 0)
            {
                var prefix = parsed.SeriesTitleCandidate;
                if (prefix is null && parsed.Claims.Length == 1)
                    prefix = component[..parsed.Claims[0].Offset].TrimEnd().TrimEnd('-', '–', '—', '_').TrimEnd();
                return string.IsNullOrWhiteSpace(prefix) ? null : prefix;
            }
            var tags = TrailingAnnotations(component, Tag().Matches(component).Cast<Match>().ToArray());
            var title = (tags.Length == 0 ? component : component[..tags[0].Index]).Trim();
            return title.Any(char.IsLetter) ? title : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex TitleWord();

    [GeneratedRegex(@"(?<=[\s_])(?=[0-9])", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex BareCandidateStart();

    [GeneratedRegex(@"\G(?<number>[0-9]+)\s+[-–—]\s+", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex LeadingOrder();
}
