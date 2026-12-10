namespace MangaOrganizer.Server;

internal static partial class ReleaseNameParser
{
    // A plain numeric folder may be an order/wrapper/page partition. Only
    // a caller that has corroborated its meaning may ask for this candidate.
    // This is typed declaration evidence, not a verified physical span.
    internal static ParsedReleaseName ParseArchiveFolder(string component, bool corroboratedBareChapter = false)
    {
        var parsed = ParseStem(component, NumberingBasis.ArchiveFolder);
        if (!corroboratedBareChapter || parsed.Claims.Length != 0 || parsed.Diagnostics.Length != 0 ||
            NumericPublicationLabel.Parse(component) is not { } number)
            return parsed;
        return parsed with
        {
            Claims = [new(NumberingKind.Chapter, NumberingNamespace.Unknown, NumberingBasis.ArchiveFolder,
                NumberingConfidence.Declared, component, 0, component.Length, component, number, null)
                { IsContextualBare = true }]
        };
    }

    internal static bool MayContainMarkedChapter(string stem)
    {
        try
        {
            for (var match = MarkedNumber().Match(stem); match.Success; match = match.NextMatch())
                if (match.Groups["chapter"].Success) return true;
            return false;
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return true; }
    }

    // Existing coverage API accepts bare numeric part labels only, not a
    // compound expression deduplicated to one member. Share numeric limits,
    // suffix semantics and raw token validation with filename parsing.
    internal static bool IsBareChapterPartLabel(string value)
    {
        if (value.Length is 0 or > 100 || !char.IsAsciiDigit(value[0])) return false;
        var stem = "Ch." + value;
        var parsed = ParseStem(stem);
        return parsed.Diagnostics.Length == 0 && parsed.Claims is
            [{ Kind: NumberingKind.Chapter, Label: not null, Part: not null, Interval: null,
                Confidence: NumberingConfidence.Explicit, Offset: 0 } claim] &&
            claim.Length == stem.Length && parsed.ReleaseAnnotations.Length == 0;
    }

    // Compatibility adapter for the already shipped reader/scan folder
    // mapping. It deliberately does not widen physical slice eligibility.
    // The rich component parser above recognizes more forms, but validating
    // new shapes and physical bounds belongs to T04. No second numeric regex.
    internal static PublicationCoverageMember? LegacyArchiveFolderMember(string component)
    {
        try
        {
            var parsed = ParseArchiveFolder(component);
            if (CannotProject(parsed) || parsed.Diagnostics.Length != 0 ||
                parsed.LeadingOrdinal is not null || parsed.SeasonAliases.Length != 0 ||
                parsed.EditionContexts.Length != 0 || parsed.Claims.Length is < 1 or > 2 ||
                parsed.Claims[0].Offset != 0) return null;
            var chapter = parsed.Claims[^1];
            if (chapter.Kind != NumberingKind.Chapter || !PlainMarkedNumber(chapter)) return null;
            string? volume = null;
            if (parsed.Claims.Length == 2)
            {
                var first = parsed.Claims[0];
                if (first.Kind != NumberingKind.Volume || !PlainMarkedNumber(first)) return null;
                var end = first.Offset + first.Length;
                if (end >= chapter.Offset || !component[end..chapter.Offset].All(ch =>
                    char.IsWhiteSpace(ch) || ch is '.' or '_' or '-')) return null;
                volume = first.Label!.Value;
            }
            var tail = component[(chapter.Offset + chapter.Length)..];
            if (tail.Length > 0 && !ExplicitSubtitle().IsMatch(tail)) return null;
            return new(volume, chapter.Label!.Value);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return null; }
    }

    private static bool PlainMarkedNumber(NumberingClaim claim) =>
        claim.Confidence == NumberingConfidence.Explicit && claim.Label is not null &&
        claim.Part is null && claim.Extra is null && claim.Interval is null &&
        claim.RawJoinBefore is null && !claim.IsContextualBare && !claim.IsContextualVolumeTag &&
        claim.RawText.Length > claim.RawLabel.Length &&
        char.IsLetter(claim.RawText[0]) &&
        // The newly recognized plural wrapper syntax is declaration evidence,
        // not new physical eligibility for the legacy reader.
        !claim.RawText.StartsWith("chapters", StringComparison.OrdinalIgnoreCase) &&
        !claim.RawText.StartsWith("chapitres", StringComparison.OrdinalIgnoreCase) &&
        claim.RawText.EndsWith(claim.RawLabel, StringComparison.Ordinal);
}
