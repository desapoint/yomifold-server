using System.Text;

namespace MangaOrganizer.Server;

internal sealed record ChapterTitleSource(string Kind, string ReleasePath, string? MemberPath, string? Language);
internal sealed record ChapterTitleOption(string Title, ChapterTitleSource[] Sources);
internal sealed record ChapterTitleReview(string Revision, ChapterTitleOption[] Options, bool Incomplete);
internal sealed record ChapterTitleSelection(string? Revision, int Option);

internal static class ChapterTitleEvidence
{
    internal static void AddObservations(List<(string Title, ChapterTitleSource Source)> observations, string path, string? seriesTitle,
        string? language, string volume, string chapter, bool standalone, bool multipleVolumes, ArchiveExtractionEvidence? archive)
    {
        var filename = ReleaseNameParser.ParsePathStem(path, seriesTitle);
        language ??= Language(filename);
        var archiveStructure = archive?.Structure;
        const ArchiveStructureIssue contradictory = ArchiveStructureIssue.ConflictingVolume | ArchiveStructureIssue.CompetingChapters;
        var issues = archiveStructure?.Issues ?? ArchiveStructureIssue.None;
        if ((issues & contradictory) != 0) return;
        var usableSpans = archiveStructure is not null && (archiveStructure.Issues & ~(ArchiveStructureIssue.InvalidComicInfo |
            ArchiveStructureIssue.AmbiguousComicInfo)) == ArchiveStructureIssue.None;
        var folders = archive?.Folders.Where(folder => folder.FirstPage.HasValue).ToArray() ?? [];
        var pages = archiveStructure?.PageLabels ?? [];
        var hasOtherChapters = folders.Select(folder => folder.Numbering).Concat(pages.Select(page => page.Numbering))
            .Any(parsed => ChapterLabel(parsed) is { } observed && observed != chapter);
        if (standalone && !hasOtherChapters)
        {
            AddParsed(filename, "Filename", null);
            if (archiveStructure is { ComicInfo: { } comicInfo } &&
                (issues & (ArchiveStructureIssue.InvalidComicInfo | ArchiveStructureIssue.AmbiguousComicInfo)) == 0 &&
                comicInfo.Number is { } number && BookNumbers.IsChapter(number) && BookNumbers.ChapterLabel(number) == chapter &&
                (comicInfo.Volume is null || NumericPublicationLabel.Parse(comicInfo.Volume)?.Value == volume) &&
                !SameTitle(comicInfo.Title, comicInfo.Series))
                Add(comicInfo.Title, "ComicInfo", comicInfo.Path, language);
        }
        // The cached page run verifies its chapter number. Its first filename can contain page-specific text.
        if (usableSpans)
            foreach (var folder in folders)
                AddParsed(folder.Numbering, "Archive folder", folder.Path, ReleaseNameParser.ParsePathStem(folder.Path + ".cbz"));

        void AddParsed(ParsedReleaseName parsed, string kind, string? member, ParsedReleaseName? context = null)
        {
            var scoped = context ?? parsed;
            var volumes = scoped.Claims.Where(claim => claim.Kind == NumberingKind.Volume).ToArray();
            if (ChapterLabel(parsed) != chapter || scoped.VolumeContextConflict is not null || multipleVolumes && volumes.Length == 0 ||
                volumes.Any(claim => claim.Interval is not null || claim.Label?.Value != volume)) return;
            Add(parsed.ChapterTitleCandidate, kind, member, Language(parsed) ?? language);
        }

        void Add(string? candidate, string kind, string? member, string? sourceLanguage)
        {
            if (candidate?.Trim() is not { Length: > 0 and <= 300 } title || title.Any(char.IsControl) ||
                SameTitle(title, seriesTitle) || BookNumbers.IsNumber(title) ||
                BookNumbers.IsChapter(title) && BookNumbers.ChapterLabel(title) == chapter) return;
            observations.Add((title.Normalize(NormalizationForm.FormC), new(kind, path, member, sourceLanguage)));
        }
    }

    private static string? ChapterLabel(ParsedReleaseName parsed) => parsed.Diagnostics.Length == 0 &&
        parsed.Claims.Where(claim => claim.Kind == NumberingKind.Chapter).Take(2).ToArray() is [{ Interval: null } claim]
        ? claim.Label is { } label ? label.Value + claim.Part?.CanonicalSuffix : claim.Extra?.CanonicalLabel : null;

    private static bool SameTitle(string? left, string? right) => string.Equals(left?.Trim().Normalize(), right?.Trim().Normalize(),
        StringComparison.OrdinalIgnoreCase);

    private static string? Language(ParsedReleaseName parsed) => parsed.ReleaseAnnotations
        .Where(annotation => annotation.Kind == ReleaseAnnotationKind.Language).Select(annotation => annotation.Value)
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray() is [var value] ? value : null;
}
