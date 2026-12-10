using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal static partial class ReleaseNameParser
{
    // Season/episode syntax is recognized before the ordinary number lexer
    // can mistake Ep.0 for a second absolute chapter.
    private static List<SeasonEpisodeAlias> ReadSeasonAliases(string stem, NumberingBasis basis, Match[] tags,
        List<ParseDiagnostic> diagnostics, int startAt)
    {
        var aliases = new List<SeasonEpisodeAlias>();
        foreach (Match match in SeasonEpisode().Matches(stem, startAt))
        {
            var start = match.Index;
            var end = start + match.Length;
            var containing = tags.FirstOrDefault(tag => tag.Index < start && start < tag.Index + tag.Length);
            if (containing is not null)
            {
                // A complete enclosing tag is fine; arbitrary group prose is not.
                if (!stem.AsSpan(containing.Index + 1, start - containing.Index - 1).Trim().IsEmpty ||
                    end > containing.Index + containing.Length - 1 ||
                    !stem.AsSpan(end, containing.Index + containing.Length - 1 - end).Trim().IsEmpty)
                    continue;
                start = containing.Index;
                end = containing.Index + containing.Length;
            }
            else if (tags.Any(tag => tag.Index < end && end < tag.Index + tag.Length))
                continue;

            var seasonRaw = match.Groups["season"].Value;
            var episodeRaw = match.Groups["episode"].Value;
            var season = NumericPublicationLabel.Parse(seasonRaw);
            var episode = NumericPublicationLabel.Parse(episodeRaw);
            var tail = stem[end..];
            var numericTitle = NumericTitleTail().Match(tail);
            // The observed season subtitle "1F.Headon's Floor" starts
            // with a floor designation, not a second numeric endpoint.
            // Require the explicit spaced separator and a lexical title
            // after the floor token; tight/malformed ranges stay unresolved.
            var numericSubtitle = (numericTitle.Success && numericTitle.Groups["before"].Success &&
                numericTitle.Groups["after"].Success) || FloorSubtitle().IsMatch(tail);
            var rangeTail = RangeTail().IsMatch(tail) && !numericSubtitle;
            var valid = season is not null && !seasonRaw.Contains('.') && episode is not null &&
                IsBoundary(tail.AsSpan()) && !MalformedDecimalTail(tail.AsSpan()) &&
                !rangeTail && !ListJoin().IsMatch(stem, end) && ReadChapterPart(stem, end, stem.Length) is null &&
                !AdjacentRevision().IsMatch(tail);
            if (!valid)
                diagnostics.Add(new(ParseDiagnosticCode.AmbiguousSeasonEpisode, start, end - start));
            aliases.Add(new(stem[start..end], start, end - start, seasonRaw, season, episodeRaw, episode,
                basis, valid ? NumberingConfidence.Explicit : NumberingConfidence.Unresolved));
        }
        return aliases;
    }

    private static bool IsEpisodeMarker(string marker) =>
        marker.Equals("ep", StringComparison.OrdinalIgnoreCase) ||
        marker.Equals("episode", StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectGap(ReadOnlySpan<char> gap)
    {
        var trimmed = gap.Trim();
        return trimmed.IsEmpty || (trimmed.Length == 1 && trimmed[0] is '-' or '–' or '—');
    }

    private static void LinkSeasonAliases(string stem, List<NumberingClaim> claims, List<SeasonEpisodeAlias> aliases,
        List<ParseDiagnostic> diagnostics)
    {
        if (aliases.Count == 0) return;
        if (aliases.Count > 1)
        {
            diagnostics.Add(new(ParseDiagnosticCode.AmbiguousSeasonEpisode, aliases[0].Offset,
                aliases[^1].Offset + aliases[^1].Length - aliases[0].Offset));
            return;
        }
        var alias = aliases[0];
        if (alias.Confidence == NumberingConfidence.Unresolved) return;
        var chapters = claims.Where(item => item.Kind == NumberingKind.Chapter).ToArray();
        if (chapters is not [var chapter] || chapter.Label is null || chapter.Part is not null ||
            chapter.Extra is not null || chapter.Confidence != NumberingConfidence.Explicit ||
            chapter.Offset + chapter.Length > alias.Offset ||
            !IsDirectGap(stem.AsSpan(chapter.Offset + chapter.Length, alias.Offset - chapter.Offset - chapter.Length)))
            return;
        // A plain marked chapter immediately followed by the explicit alias is
        // absolute in this syntax. Never equate labels across other releases.
        var index = claims.IndexOf(chapter);
        claims[index] = chapter with { Namespace = NumberingNamespace.Absolute };
        aliases[0] = alias with { AbsoluteChapterClaimOffset = chapter.Offset };
    }

    private static Match[] TrailingAnnotations(string stem, Match[] tags)
    {
        var start = stem.Length;
        var result = new List<Match>();
        for (var index = tags.Length - 1; index >= 0; index--)
        {
            var tag = tags[index];
            var end = tag.Index + tag.Length;
            if (end > start || !stem.AsSpan(end, start - end).Trim().IsEmpty) break;
            result.Add(tag);
            start = tag.Index;
        }
        result.Reverse();
        return result.ToArray();
    }

    private static EditionKind ReadEditionKind(string marker) =>
        marker.StartsWith("omnibus", StringComparison.OrdinalIgnoreCase) ? EditionKind.Omnibus :
        marker.StartsWith("deluxe", StringComparison.OrdinalIgnoreCase) ? EditionKind.Deluxe :
        marker.StartsWith("collector", StringComparison.OrdinalIgnoreCase) ? EditionKind.Collector :
        EditionKind.Compilation;

    private static void ClassifyEditionContext(string stem, Match[] tags, Match[] trailing,
        List<NumberingClaim> claims, List<EditionContext> contexts)
    {
        foreach (var tag in tags)
        {
            var body = tag.Value[1..^1].Trim();
            if (!ExactEdition().IsMatch(body)) continue;
            var adjacent = claims.Any(claim => claim.Kind is NumberingKind.Volume or NumberingKind.EditionUnit &&
                ((claim.Offset >= tag.Index + tag.Length &&
                    IsDirectGap(stem.AsSpan(tag.Index + tag.Length, claim.Offset - tag.Index - tag.Length))) ||
                 (claim.Offset + claim.Length <= tag.Index &&
                    IsDirectGap(stem.AsSpan(claim.Offset + claim.Length, tag.Index - claim.Offset - claim.Length)))));
            if (trailing.Contains(tag) || adjacent)
                contexts.Add(new(ReadEditionKind(body), tag.Value, tag.Index, tag.Length));
        }

        foreach (var volume in claims.Where(item => item.Kind == NumberingKind.Volume))
        {
            var prefix = EditionBeforeVolume().Match(stem[..volume.Offset]);
            if (prefix.Success)
            {
                var marker = prefix.Groups["edition"];
                if (!contexts.Any(item => item.Offset == marker.Index))
                    contexts.Add(new(ReadEditionKind(marker.Value), marker.Value, marker.Index, marker.Length));
            }
        }

        if (contexts.Count == 0) return;
        var kinds = contexts.Select(item => item.Kind).Distinct().ToArray();
        for (var index = 0; index < claims.Count; index++)
            if (claims[index].Kind == NumberingKind.Volume)
                claims[index] = claims[index] with
                {
                    Kind = NumberingKind.EditionUnit,
                    EditionKind = kinds.Length == 1 ? kinds[0] : null
                };
    }

    private static void ReadTrailingAnnotations(Match[] tags, List<NumberingClaim> claims,
        List<SeasonEpisodeAlias> aliases, List<EditionContext> editions, List<AmbiguousVolumeTag> ambiguous,
        List<ReleaseAnnotation> annotations)
    {
        foreach (var tag in tags)
        {
            if (claims.Any(item => item.Offset <= tag.Index && tag.Index + tag.Length <= item.Offset + item.Length) ||
                aliases.Any(item => item.Offset <= tag.Index && tag.Index + tag.Length <= item.Offset + item.Length) ||
                editions.Any(item => item.Offset == tag.Index)) continue;
            var body = tag.Value[1..^1].Trim();
            var kind = ambiguous.Any(item => item.Offset == tag.Index) ? ReleaseAnnotationKind.AmbiguousVolumeOrRevision :
                RevisionTag().IsMatch(body) ? ReleaseAnnotationKind.Revision :
                StatusTag().IsMatch(body) ? ReleaseAnnotationKind.Status :
                ReleaseYear().IsMatch(body) ? ReleaseAnnotationKind.Year :
                SourceTag().IsMatch(body) ? ReleaseAnnotationKind.Source :
                LanguageTag().IsMatch(body) ? ReleaseAnnotationKind.Language :
                ResolutionTag().IsMatch(body) ? ReleaseAnnotationKind.Resolution : ReleaseAnnotationKind.Unclassified;
            annotations.Add(new(kind, tag.Value, tag.Index, tag.Length, body));
        }
    }

    // A title-level "(Part 1)" is source evidence about the subtitle, not
    // a replacement for the numeric label or its explicit identity suffix.
    // Keep the narrative tag in the displayed title when it precedes release
    // metadata, and retain the exact raw observation independently.
    private static string? ReadSubtitlePartAnnotations(string stem, Match[] tags, List<NumberingClaim> claims,
        List<ReleaseAnnotation> annotations, string? title)
    {
        if (title is null || claims.Where(item => item.Kind == NumberingKind.Chapter).ToArray() is not [var chapter] ||
            chapter.Label is null || chapter.Confidence != NumberingConfidence.Explicit) return title;
        var atTitle = true;
        foreach (var tag in tags)
        {
            var body = " " + tag.Value[1..^1].Trim();
            var part = ReadChapterPart(body, 0, body.Length);
            if (part is not { Part.Kind: ChapterPartKind.Ordinal } observed || observed.End != body.Length)
            {
                atTitle = false;
                continue;
            }
            var index = annotations.FindIndex(annotation => annotation.Offset == tag.Index);
            if (index < 0 || annotations[index].Kind != ReleaseAnnotationKind.Unclassified)
            {
                atTitle = false;
                continue;
            }
            annotations[index] = new(ReleaseAnnotationKind.SubtitlePart, tag.Value, tag.Index, tag.Length,
                observed.Part.Value, chapter.Offset);
            if (atTitle)
            {
                // Preserve the source gap and punctuation, rather than
                // inventing a new title spelling from the part number.
                var previousEnd = tag.Index;
                while (previousEnd > 0 && char.IsWhiteSpace(stem[previousEnd - 1])) previousEnd--;
                title += stem[previousEnd..(tag.Index + tag.Length)];
            }
        }
        return title;
    }

    // A valid single numbering expression may be followed by lexical
    // title text without a dash. Terminal tags have already been separated.
    // A naked status/revision token is release evidence, not a subtitle.
    private static string? ReadSubtitle(string stem, int start, int end)
    {
        if (end <= start) return null;
        var suffix = stem[start..end];
        var match = ExplicitSubtitle().Match(suffix);
        if (match.Success) return match.Groups["title"].Value.TrimEnd();
        match = LexicalSubtitle().Match(suffix);
        if (!match.Success) return null;
        var title = match.Groups["title"].Value.TrimEnd();
        return RevisionTag().IsMatch(title) || StatusTag().IsMatch(title) ||
            SourceTag().IsMatch(title) || LanguageTag().IsMatch(title) || ResolutionTag().IsMatch(title)
            ? null : title;
    }

    private static string? ChapterSubtitle(string stem, int titleEnd, List<NumberingClaim> claims,
        List<SeasonEpisodeAlias> aliases)
    {
        var chapters = claims.Where(item => item.Kind == NumberingKind.Chapter).ToArray();
        if (aliases is [var alias] && alias.Confidence == NumberingConfidence.Explicit &&
            ((chapters.Length == 0 && claims.Count == 0) ||
             (chapters is [var chapter] && alias.AbsoluteChapterClaimOffset == chapter.Offset)) &&
            claims.All(item => item.Offset + item.Length <= alias.Offset))
            return ReadSubtitle(stem, alias.Offset + alias.Length, titleEnd);

        if (aliases.Count != 0 || chapters is not [var single] || single.Label is null ||
            single.Confidence != NumberingConfidence.Explicit ||
            claims.Any(item => item.Offset > single.Offset)) return null;
        return ReadSubtitle(stem, single.Offset + single.Length, titleEnd);
    }

    private static string? BundleSubtitle(string stem, int titleEnd, List<NumberingClaim> claims,
        List<SeasonEpisodeAlias> aliases)
    {
        var chapters = claims.Where(item => item.Kind == NumberingKind.Chapter).ToArray();
        if (aliases.Count != 0 || chapters is not [var bundle] || bundle.Interval is null ||
            bundle.Confidence != NumberingConfidence.Declared || claims.Any(item => item.Offset > bundle.Offset)) return null;
        var end = bundle.Offset + bundle.Length;
        if (titleEnd <= end) return null;
        var match = ExplicitSubtitle().Match(stem[end..titleEnd]);
        return match.Success ? match.Groups["title"].Value.TrimEnd() : null;
    }

    private static string? VolumeSubtitle(string stem, int titleEnd, List<NumberingClaim> claims,
        List<SeasonEpisodeAlias> aliases)
    {
        if (aliases.Count != 0 || claims is not [var volume] ||
            volume.Kind is not (NumberingKind.Volume or NumberingKind.EditionUnit) ||
            volume.Label is null || volume.Confidence != NumberingConfidence.Explicit) return null;
        return ReadSubtitle(stem, volume.Offset + volume.Length, titleEnd);
    }

    private static string? SeasonAliasTitle(string stem, ParsedReleaseName parsed)
    {
        if (parsed.SeasonAliases is not [var alias] || alias.Confidence != NumberingConfidence.Explicit) return null;
        var start = alias.Offset;
        if (parsed.Claims.Length > 0)
        {
            if (parsed.Claims is not [var chapter] || alias.AbsoluteChapterClaimOffset != chapter.Offset)
                return null;
            start = chapter.Offset;
        }
        if (!AnnotationsOnly().IsMatch(stem[(alias.Offset + alias.Length)..]) &&
            parsed.ChapterTitleCandidate is null) return null;
        var prefix = stem[..start];
        if (prefix.Length > 0 && !(char.IsWhiteSpace(prefix[^1]) || prefix[^1] is '.' or '_' or '-' or '–' or '—'))
            return null;
        return prefix.TrimEnd().TrimEnd('.', '_', '-', '–', '—').TrimEnd();
    }

    [GeneratedRegex(@"(?<![^\s._–—\[(,+&-])(?:\[\s*season\s+(?<season>" + NumericToken + @")\s*\]|\(\s*season\s+(?<season>" + NumericToken + @")\s*\)|season\s+(?<season>" + NumericToken + @"))\s+(?:episode|ep)[\s._-]*(?<episode>" + NumericToken + @")", Options, MatchTimeoutMs)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"^v(?<revision>[0-9]{1,4})(?=$|[\s._\[\](),+&–—-])", Options, MatchTimeoutMs)]
    private static partial Regex AdjacentRevision();

    [GeneratedRegex("^(?:" + EditionMarker + @"|digital[\s_-]+compilation)$", Options, MatchTimeoutMs)]
    private static partial Regex ExactEdition();

    [GeneratedRegex(@"(?<![^\s._–—-])(?<edition>" + EditionMarker + @")\s+$", Options, MatchTimeoutMs)]
    private static partial Regex EditionBeforeVolume();

    [GeneratedRegex(@"^(?:fixed|revised|corrected)$", Options, MatchTimeoutMs)]
    private static partial Regex RevisionTag();

    [GeneratedRegex(@"^(?:end|fin|final|completed|ongoing|hiatus)$", Options, MatchTimeoutMs)]
    private static partial Regex StatusTag();

    [GeneratedRegex(@"^(?:digital|raw|scan|scanlation|web|print)$", Options, MatchTimeoutMs)]
    private static partial Regex SourceTag();

    [GeneratedRegex(@"^(?:en|ja|fr|es|de|ko|zh|pt|english|japanese|french|spanish|german|korean|chinese|portuguese)$", Options, MatchTimeoutMs)]
    private static partial Regex LanguageTag();

    [GeneratedRegex(@"^(?:[0-9]{3,5}\s*[x×]\s*[0-9]{3,5}|[0-9]{3,5}p)$", Options, MatchTimeoutMs)]
    private static partial Regex ResolutionTag();

    [GeneratedRegex(@"^\s+[-–—]\s+[0-9]{1,6}F\.\s*\p{L}.*$", Options, MatchTimeoutMs)]
    private static partial Regex FloorSubtitle();

    [GeneratedRegex(@"^\s+[-–—]\s+(?<title>\S.*)$", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ExplicitSubtitle();

    [GeneratedRegex(@"^\s+(?<title>\p{L}.*)$", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex LexicalSubtitle();
}
