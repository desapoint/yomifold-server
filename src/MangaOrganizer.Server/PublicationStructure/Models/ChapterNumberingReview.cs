namespace MangaOrganizer.Server;

internal sealed record NumberingObservation(string Source, string Path, string? Volume, string[] Labels, string? Detail = null);

internal sealed record NumberingRelease(string? Volume, string? Edition, bool? VerifiedAbsolute, bool ConflictingScope,
    bool WholeNumberSequence, bool HasChapterOne, string[] PhysicalLabels, NumberingObservation[] Observations);

internal sealed record ChapterNumberingPreview(string Path, string? Volume, string? Edition, string Status,
    string Explanation, string? VerifiedScheme, string? ReviewedScheme, bool ReviewNeedsAttention, string? Revision, Guid OperationId,
    NumberingObservation[] Observations);

internal sealed record ChapterNumberingChange(string? Revision, string? Scheme, Guid OperationId);

internal static class ChapterNumberingEvidence
{
    internal const string Local = "volume-local";
    internal const string Absolute = "absolute";

    internal static NumberingRelease Describe(PublicationSourceEvidence source, ArchiveExtractionEvidence? archive)
    {
        var observations = new List<NumberingObservation>();
        var editions = source.Legacy.Editions;
        var edition = editions.Select(item => item.Edition).Distinct(StringComparer.Ordinal).SingleValue();
        var editionVolume = editions.Select(item => Volume(item.Volume)).OfType<string>().Distinct().SingleValue();
        var reviewedVolumes = source.Legacy.Reviewed.Select(item => Volume(item.Volume)).OfType<string>().Distinct().ToArray();
        var filenameVolume = Volume(source.VolumeHint);
        var manualVolume = Volume(source.Legacy.ManualVolume);
        if (filenameVolume is not null || source.ChapterHint is not null)
            observations.Add(new("File label", source.Path, filenameVolume, source.ChapterHint is { } chapter ? [chapter] : []));
        if (source.Legacy.Inferred is { Active: true, Source: "filename" } range)
            observations.Add(new("Declared file range", source.Path, range.Volume, range.Chapters));
        foreach (var group in source.Legacy.Reviewed.GroupBy(item => Volume(item.Volume)))
            observations.Add(new("Reviewed coverage", source.Path, group.Key, group.Select(item => item.Chapter).ToArray()));
        foreach (var manifest in editions)
            observations.Add(new("Verified edition", source.Path, manifest.Volume, manifest.Chapters,
                $"{manifest.Edition} · {(manifest.Absolute ? "Absolute numbering" : "Volume-local numbering")}"));

        var folders = archive?.Folders ?? [];
        var folderVolumes = folders.SelectMany(item => item.Numbering.Claims)
            .Where(claim => claim.Kind == NumberingKind.Volume && claim.Interval is null)
            .Select(claim => claim.Label?.Value).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var xml = archive?.Structure?.ComicInfo;
        var xmlVolume = Volume(xml?.Volume);
        var effective = editionVolume ?? manualVolume ?? (reviewedVolumes is [var one] ? one : null) ??
            filenameVolume ?? folderVolumes.SingleValue() ?? xmlVolume;
        var scopes = reviewedVolumes.Concat(folderVolumes).Concat(editions.Select(item => Volume(item.Volume)).OfType<string>())
            .Concat(new[] { manualVolume, filenameVolume, xmlVolume }.OfType<string>()).Distinct(StringComparer.Ordinal).ToArray();
        var issues = archive?.Structure?.Issues ?? ArchiveStructureIssue.None;
        var conflict = scopes.Length > 1 || editions.Length > 1 && edition is null ||
            (issues & (ArchiveStructureIssue.ConflictingVolume | ArchiveStructureIssue.CompetingChapters)) != 0;

        var spans = folders.Where(folder => folder.FirstPage.HasValue).Select(folder => (Page: folder.FirstPage!.Value, folder.Numbering))
            .Concat((archive?.Structure?.PageLabels ?? []).Select(page => (Page: page.Span.FirstPage, page.Numbering)))
            .OrderBy(item => item.Page).Select(item => ChapterClaim(item.Numbering)).OfType<NumberingClaim>().ToArray();
        var physical = spans.Select(ChapterLabel).ToArray();
        if (physical.Length != 0 || folderVolumes.Length != 0)
            observations.Add(new("Archive pages", source.Path, folderVolumes.SingleValue() ?? effective,
                spans.Select(claim => claim.RawLabel + claim.Part?.RawText).ToArray(),
                folderVolumes.Length > 1 ? "Observed volumes " + string.Join(", ", folderVolumes) :
                archive?.State == ArchiveExtractionState.Partial ? "Some archive structure could not be verified" : null));
        if (xml is not null && (xml.Number is not null || xml.Volume is not null))
            observations.Add(new("ComicInfo declaration", source.Path, xmlVolume, xml.Number is { } number ? [number] : []));

        var independentlyVerified = editions.Select(item => item.Absolute).Distinct().ToArray();
        var whole = archive is { State: ArchiveExtractionState.Complete, Structure.Unassigned: [] or [{ FirstPage: 0, LastPage: 0 }] } &&
            HasOrderedWholeNumbers(physical) && source.ChapterHint is null;
        var chapterOne = physical.Contains("1", StringComparer.Ordinal) || source.Legacy.Reviewed.Any(item =>
            Volume(item.Volume) == effective && NumericPublicationLabel.Parse(item.Chapter)?.Value == "1");
        if (!chapterOne && source.ChapterHint == "1" && filenameVolume == effective && archive?.PageCount is > 0 &&
            ChapterClaim(ReleaseNameParser.ParsePathStem(source.Path)) is { } claim)
            chapterOne = ChapterLabel(claim) == "1";
        return new(effective, edition, independentlyVerified is [var verified] ? verified : null,
            conflict || independentlyVerified.Length > 1, whole, chapterOne, physical, observations.ToArray());
    }

    internal static (string Status, string Explanation) Assess(NumberingRelease source, NumberingRelease[] siblings, bool incomplete)
    {
        if (source.ConflictingScope) return ("conflict", "Sources disagree about the volume, edition, or chapter labels. Review the original observations.");
        if (source.Volume is null) return ("unresolved", "A single volume could not be established for this release.");
        if (!IsLaterVolume(source.Volume)) return ("volume-one", "Earlier volumes alone cannot establish how volume 2 and later are numbered.");

        var comparable = siblings.Where(item => !item.ConflictingScope).ToArray();
        var scoped = comparable.Where(item => item.Volume == source.Volume).Prepend(source).ToArray();
        var startsAtOne = scoped.Any(item => item.HasChapterOne);
        var earlier = comparable.Where(item => item.Volume == PreviousVolume(source.Volume) && item.WholeNumberSequence).ToArray();
        var continues = !incomplete && source.WholeNumberSequence && earlier is [var previous] &&
            (previous.Volume == "1" ? previous.PhysicalLabels[0] == "1" : previous.VerifiedAbsolute == true) &&
            Number(previous.PhysicalLabels[^1]) + 1 == Number(source.PhysicalLabels[0]);

        if (siblings.Any(item => item.ConflictingScope) || scoped.Any(ConflictingClaims) ||
            source.WholeNumberSequence && scoped.Any(item => item.WholeNumberSequence && !item.PhysicalLabels.SequenceEqual(source.PhysicalLabels)) ||
            startsAtOne && (continues || source.VerifiedAbsolute == true) || continues && source.VerifiedAbsolute == false)
            return ("conflict", "The observed chapters disagree with another source or a verified edition. Review the evidence before choosing a scheme.");
        if (startsAtOne) return (Local, "The evidence records chapter 1 in this later volume. That suggests the numbering restarts.");
        if (continues) return (Absolute, source.Edition is null
            ? "The two local volume archives have consecutive labels. Confirm they belong to the same edition before using the suggestion."
            : "The observed labels continue from the preceding volume of this edition.");
        return ("unresolved", "There is not enough comparable chapter evidence to distinguish the two numbering schemes.");
    }

    internal static string? PreviousVolume(string volume) => int.TryParse(volume, out var whole) && whole > 1
        ? (whole - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    internal static bool IsLaterVolume(string? volume) => volume is not null && NumericPublicationLabel.Parse(volume)?.WholePart >= 2;

    private static bool ConflictingClaims(NumberingRelease item)
    {
        var declaration = item.Observations.Where(evidence => evidence.Source == "ComicInfo declaration")
            .SelectMany(evidence => evidence.Labels).Select(label => NumericPublicationLabel.Parse(label.Trim())?.Value).OfType<string>().SingleValue();
        var filename = item.Observations.Where(evidence => evidence.Source == "File label")
            .SelectMany(evidence => evidence.Labels).Select(label => NumericPublicationLabel.Parse(label.Trim())?.Value).OfType<string>().SingleValue();
        if (filename is not null && declaration is not null && filename != declaration) return true;
        return item.WholeNumberSequence && item.Observations.Where(evidence => evidence.Source is "ComicInfo declaration" or "Reviewed coverage" or "Verified edition")
            .SelectMany(evidence => evidence.Labels).Select(label => NumericPublicationLabel.Parse(label.Trim())?.Value).OfType<string>()
            .Any(label => !item.PhysicalLabels.Contains(label, StringComparer.Ordinal));
    }

    private static NumberingClaim? ChapterClaim(ParsedReleaseName parsed) => parsed.Diagnostics.Length == 0 ?
        parsed.Claims.SingleOrDefaultSafe(claim => claim.Kind == NumberingKind.Chapter && claim.Interval is null &&
            (claim.Label is not null || claim.Extra is not null)) : null;

    private static string ChapterLabel(NumberingClaim claim) => claim.Label is { } label
        ? label.Value + claim.Part?.CanonicalSuffix : claim.Extra!.CanonicalLabel;

    private static string? Volume(string? label) => label is null ? null : NumericPublicationLabel.Parse(label.Trim())?.Value;

    private static bool HasOrderedWholeNumbers(string[] labels) => labels.Length > 1 && Number(labels[0]) > 0 &&
        Enumerable.Range(1, labels.Length - 1).All(index => Number(labels[index]) == Number(labels[index - 1]) + 1);

    private static int Number(string label) => int.TryParse(label, out var result) ? result : -1;

    private static string? SingleValue(this IEnumerable<string> values)
    {
        using var cursor = values.GetEnumerator();
        if (!cursor.MoveNext()) return null;
        var value = cursor.Current;
        return cursor.MoveNext() ? null : value;
    }

    private static T? SingleOrDefaultSafe<T>(this IEnumerable<T> values, Func<T, bool> predicate) where T : class =>
        values.Where(predicate).Take(2).ToArray() is [var value] ? value : null;
}
