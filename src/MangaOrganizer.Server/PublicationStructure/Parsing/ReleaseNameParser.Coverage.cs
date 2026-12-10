namespace MangaOrganizer.Server;

// Explicit members only. A declaration is not proof of completeness or
// page coverage; callers decide whether the evidence is a review suggestion.
internal sealed record PublicationCoverageMember(string? Volume, string Chapter);

internal static partial class ReleaseNameParser
{
    internal static string? MatchingVerifiedTitle(string path, string? savedTitle, IEnumerable<string> alternateTitles)
    {
        if (path.Length > 32768) return null;
        var stem = Path.GetFileNameWithoutExtension(path.Split('/')[^1]);
        // Prefer the longest complete verified prefix, even if its numeric
        // expression is unresolved. Never fall through to a shorter alias
        // that would reinterpret digits in the actual work title.
        return alternateTitles.Prepend(savedTitle).OfType<string>()
            .OrderByDescending(title => title.Length)
            .FirstOrDefault(title => ParseForTitle(stem, title) is not null);
    }

    internal static PublicationCoverageMember[]? DeclaredCoverageForPath(string path, string? knownSeriesTitle = null)
    {
        if (path.Length > 32768) return null;
        var parsed = ParsePathStem(path, knownSeriesTitle);
        var volume = CompatibilityHints(path, false, knownSeriesTitle).Volume;
        if (parsed.VolumeContextConflict is not null) return null; // Review conflict before asserting membership.
        if (parsed.Claims.Any(claim => claim.IsContextualVolumeTag) && volume is null)
            return null; // Conflicting parent scope must not become a declaration.
        return DeclaredCoverage(parsed, volume);
    }

    // This deliberately has a stricter contract than a release filename:
    // coverage edits are exact member expressions, never subtitles, release
    // annotations, revisions, edition units or incomplete intervals.
    internal static PublicationCoverageMember[]? ParseCoverageExpression(string expression)
    {
        expression = expression.Trim();
        if (expression.Length == 0 || expression.Length > NumericPublicationLabel.MaxInputLength - 3)
            return null;
        var stem = char.IsAsciiDigit(expression[0]) ? "Ch." + expression : expression;
        var parsed = ParseStem(stem);
        if (parsed.Diagnostics.Length != 0 || parsed.Claims.Length == 0 ||
            parsed.ReleaseAnnotations.Length != 0 || parsed.AmbiguousVolumeTags.Length != 0 ||
            parsed.Claims[0].Offset != 0 ||
            parsed.Claims[^1].Offset + parsed.Claims[^1].Length != stem.Length)
            return null;
        for (var index = 1; index < parsed.Claims.Length; index++)
        {
            var previous = parsed.Claims[index - 1];
            var item = parsed.Claims[index];
            var previousEnd = previous.Offset + previous.Length;
            if (previousEnd > item.Offset) return null;
            var gap = stem[previousEnd..item.Offset];
            if (item.RawJoinBefore is { } delimiter)
            {
                if (gap != delimiter) return null;
            }
            else if (previous.Kind != NumberingKind.Volume || item.Kind != NumberingKind.Chapter ||
                !string.IsNullOrWhiteSpace(gap))
                return null;
        }
        return DeclaredCoverage(parsed, null);
    }

    private static PublicationCoverageMember[]? DeclaredCoverage(ParsedReleaseName parsed, string? inheritedVolume)
    {
        if (CannotProject(parsed) || parsed.SeasonAliases.Length != 0 || parsed.EditionContexts.Length != 0 ||
            parsed.Claims.Any(claim => claim.Confidence == NumberingConfidence.Unresolved ||
                claim.Kind == NumberingKind.EditionUnit) ||
            parsed.Diagnostics.Any(item => item.Code == ParseDiagnosticCode.MultipleClaims))
            return null;
        var chapters = OfKind(parsed, NumberingKind.Chapter);
        var volumes = OfKind(parsed, NumberingKind.Volume);
        if (chapters.Length == 0 || volumes.Any(item => item.Label is null) ||
            // A trailing volume joined as a separate member is not a
            // contextual suffix. Do not scope earlier chapters to it.
            volumes.Length == 1 && volumes[0].RawJoinBefore is not null &&
                chapters.Any(item => item.Offset < volumes[0].Offset) ||
            volumes.Length > 0 && (chapters.Any(item => item.VolumeScope is null) ||
                volumes.Any(volume => !chapters.Any(chapter => chapter.VolumeClaimOffset == volume.Offset))))
            return null; // Aggregate claims do not establish membership.
        var members = new List<PublicationCoverageMember>();
        var seen = new HashSet<PublicationCoverageMember>();
        foreach (var chapter in chapters)
        {
            var volume = chapter.VolumeScope?.Value ?? inheritedVolume;
            if (chapter.Extra is { } extra)
            {
                var member = new PublicationCoverageMember(volume, extra.CanonicalLabel);
                if (seen.Add(member)) members.Add(member);
            }
            else if (chapter.Label is { } label)
            {
                var member = new PublicationCoverageMember(volume, label.Value + (chapter.Part?.CanonicalSuffix ?? ""));
                if (seen.Add(member)) members.Add(member);
            }
            else if (chapter.Interval is { HasWholeNumberSyntax: true } interval && chapter.Part is null)
            {
                var labels = interval.DeclaredMembers();
                if (labels.Length == 0) return null;
                foreach (var labelInRange in labels)
                {
                    var member = new PublicationCoverageMember(volume, labelInRange.Value);
                    if (seen.Add(member)) members.Add(member);
                }
            }
            else return null; // A fractional interval does not give an exact list.
            if (members.Count > NumericPublicationLabel.MaxDeclaredMembers) return null;
        }
        return members.ToArray();
    }
}
