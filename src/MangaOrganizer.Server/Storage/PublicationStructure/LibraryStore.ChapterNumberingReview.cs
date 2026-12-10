using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private const int NumberingSiblingLimit = 24;
    private static readonly PublicationArchiveDependency NumberingArchiveRevision = new(ArchiveStructureExtractor.Revision, BookReader.PageRevision);

    private sealed record NumberingReviewContext(string Group, ChapterNumberingPreview Preview, PublicationCandidateProposal Proposal,
        PublicationCandidateGeneration? Generation, PublicationCandidateReview? Decision);

    internal ChapterNumberingPreview? PreviewChapterNumbering(Guid root, string series, string file, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        return ReadNumberingReview(database, transaction, root, series, file, published)?.Preview;
    }

    internal bool SaveChapterNumbering(Guid root, string series, string file, bool published, Guid owner, ChapterNumberingChange change)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        if (ReadNumberingReview(database, transaction, root, series, file, published) is not { } review || review.Preview.Revision is null)
            return false;
        if (review.Decision is { } existing && existing.OperationId == change.OperationId && existing.ActorId == owner)
            return existing.CandidateId == change.Scheme;
        if (change.Revision != review.Preview.Revision) return false;

        var generation = SavePublicationCandidates(database, transaction, root, file, review.Group, review.Generation?.Revision ?? 0, review.Proposal);
        if (generation is null) return false;
        var version = review.Decision?.GenerationId == generation.Id ? review.Decision!.Version : 0;
        var action = change.Scheme is null ? PublicationReviewAction.Clear : PublicationReviewAction.Select;
        if (ReviewPublicationCandidates(database, transaction, owner, root, file, review.Group, generation.Revision,
            new(change.OperationId, version, action, change.Scheme)) is null) return false;
        transaction.Commit();
        return true;
    }

    private static NumberingReviewContext? ReadNumberingReview(SqliteConnection database, SqliteTransaction transaction,
        Guid root, string series, string file, bool published)
    {
        using var scope = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(scope, published)) return null;
        scope.Parameters.AddWithValue("$selectedFile", file);
        scope.CommandText = $$"""
            SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.id = $selectedFile AND {{GroupSeriesKeys}}{{SeriesVisibility(published)}};
            """;
        if (scope.ExecuteScalar() is null || ReadNumberingSource(database, transaction, root, file) is not { } selected) return null;

        var (source, archive) = selected;
        var release = ChapterNumberingEvidence.Describe(source, archive?.Evidence);
        var dependencies = new List<PublicationCandidateDependency> { NumberingDependency(file, source, archive) };
        var siblings = new List<NumberingRelease>();
        var incomplete = false;
        if (ChapterNumberingEvidence.IsLaterVolume(release.Volume))
        {
            var candidateIds = NumberingSiblingIds(scope, root, source, release, published);
            incomplete = candidateIds.Length > NumberingSiblingLimit;
            var seenContent = new HashSet<string?> { source.Revision.ContentId };
            var signature = release.Edition is null ? ReleaseSignature(source.Path) : null;
            foreach (var candidate in candidateIds.Take(NumberingSiblingLimit))
            {
                if (ReadNumberingSource(database, transaction, root, candidate) is not { } other) continue;
                var sibling = ChapterNumberingEvidence.Describe(other.Source, other.Archive?.Evidence);
                if (!string.Equals(sibling.Edition, release.Edition, StringComparison.OrdinalIgnoreCase) ||
                    signature is not null && signature != ReleaseSignature(other.Source.Path) ||
                    !seenContent.Add(other.Source.Revision.ContentId)) continue;
                dependencies.Add(NumberingDependency(candidate, other.Source, other.Archive));
                siblings.Add(sibling);
            }
        }

        var (status, explanation) = ChapterNumberingEvidence.Assess(release, siblings.ToArray(), incomplete);
        var work = source.Legacy.WorkKey;
        var group = "chapter-numbering/" + LegacyEvidenceRevision(JsonSerializer.Serialize(new { Work = work ?? series, release.Edition, release.Volume }));
        var choices = new[] { ChapterNumberingEvidence.Local, ChapterNumberingEvidence.Absolute }.Select(scheme => new PublicationCandidate(scheme,
            new(PublicationCandidateKind.NumberingScheme, scheme == ChapterNumberingEvidence.Absolute ? NumberingNamespace.Absolute : NumberingNamespace.Edition,
                scheme, work, release.Edition, release.Volume), PublicationCandidateBasis.Reconciliation, file, explanation)).ToArray();
        var proposal = new PublicationCandidateProposal(source.Revision, choices, dependencies.ToArray());
        if (!TryPrepareProposal(file, proposal, out var normalized, out _)) return null;

        using var command = CandidateCommand(database, transaction, root, file, group);
        var generation = LatestCandidateGeneration(command);
        var decision = ReadOneCandidateReview(command, "1", "g.revision DESC, r.version DESC");
        var inherited = decision is null ? ReadMovedNumberingDecision(command, file, source.Revision.ContentId) : null;
        var displayed = decision ?? inherited;
        var reviewedScheme = displayed?.CandidateId;
        var changed = reviewedScheme is not null && (displayed?.GenerationId != generation?.Id ||
            JsonSerializer.Serialize(generation?.Proposal) != JsonSerializer.Serialize(normalized));
        var verified = release.VerifiedAbsolute is { } absolute ? absolute ? ChapterNumberingEvidence.Absolute : ChapterNumberingEvidence.Local : null;
        var revision = !ChapterNumberingEvidence.IsLaterVolume(release.Volume) || source.RootState is not "complete" ? null :
            LegacyEvidenceRevision(JsonSerializer.Serialize(new { normalized, generation = generation?.Id, displayed?.GenerationId, displayed?.Version, status }));
        var observations = release.Observations.Concat(siblings.SelectMany(item => item.Observations)).ToArray();
        return new(group, new(source.Path, release.Volume, release.Edition, status, explanation, verified, reviewedScheme,
            changed, revision, Guid.NewGuid(), observations), normalized, generation, decision);
    }

    private static (PublicationSourceEvidence Source, SavedArchiveExtraction? Archive)? ReadNumberingSource(
        SqliteConnection database, SqliteTransaction transaction, Guid root, string file)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        if (ReadPublicationSourceEvidence(command, root, file) is not { PathState: "indexed", Revision.ContentId: { } content } source)
            return null;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$extractor", NumberingArchiveRevision.ExtractorRevision);
        command.Parameters.AddWithValue("$page", NumberingArchiveRevision.PageRevision);
        return (source, ReadBoundArchiveExtraction(command));
    }

    private static PublicationCandidateDependency NumberingDependency(string file, PublicationSourceEvidence source, SavedArchiveExtraction? archive) =>
        new(file, source.Revision, source.LegacyRevision, archive is null ? null : NumberingArchiveRevision);

    private static string[] NumberingSiblingIds(SqliteCommand command, Guid root, PublicationSourceEvidence source,
        NumberingRelease release, bool published)
    {
        if (release.Edition is null && string.IsNullOrEmpty(source.Folder)) return [];
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$observedVolume", release.Volume!);
        command.Parameters.AddWithValue("$previousVolume", (object?)ChapterNumberingEvidence.PreviousVolume(release.Volume!) ?? DBNull.Value);
        command.Parameters.AddWithValue("$edition", (object?)release.Edition ?? DBNull.Value);
        command.Parameters.AddWithValue("$sourceFolder", (object?)source.Folder ?? DBNull.Value);
        command.Parameters.AddWithValue("$sourceSeries", (object?)source.SeriesKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$siblingLimit", NumberingSiblingLimit + 1);
        command.CommandText = $$"""
            SELECT f.id FROM library_file f
            JOIN structure_current_path_snapshot s ON s.root_id = f.root_id AND s.location_id = f.id
            JOIN structure_folder_context folder ON folder.id = s.folder_id
            JOIN library_content content ON content.id = f.content_id
            WHERE f.root_id = $root AND f.id <> $selectedFile AND {{GroupSeriesKeys}}{{SeriesVisibility(published)}}
                AND (f.chapter_hint IS NULL OR f.chapter_hint = '1')
                AND (($edition IS NULL AND f.series_key = $sourceSeries AND folder.relative_path = $sourceFolder
                    AND COALESCE(content.manual_volume, f.volume_hint) IN ($observedVolume, $previousVolume))
                  OR ($edition IS NOT NULL AND EXISTS (
                    SELECT 1 FROM edition_volume_release linked JOIN edition_volume_manifest manifest ON manifest.id = linked.manifest_id
                    WHERE linked.content_id = f.content_id AND manifest.edition = $edition COLLATE NOCASE
                        AND manifest.work_key IN (SELECT value FROM json_each($workKeys))
                        AND manifest.volume IN ($observedVolume, $previousVolume))))
            ORDER BY f.relative_path, f.id LIMIT $siblingLimit;
            """;
        using var rows = command.ExecuteReader();
        var ids = new List<string>();
        while (rows.Read()) ids.Add(rows.GetString(0));
        return ids.ToArray();
    }

    private static PublicationCandidateReview? ReadMovedNumberingDecision(SqliteCommand command, string file, string? content)
    {
        if (content is null) return null;
        command.Parameters.AddWithValue("$movedContent", content);
        command.CommandText = """
            SELECT DISTINCT s.location_id FROM structure_path_snapshot s
            JOIN structure_candidate_group g ON g.root_id = s.root_id AND g.location_id = s.location_id AND g.group_key = $group
            JOIN structure_candidate_review r ON r.root_id = g.root_id AND r.group_id = g.id
            WHERE s.root_id = $root AND s.observed_content_id = $movedContent AND s.live_file_id IS NULL AND s.location_id <> $file
              AND NOT EXISTS(SELECT 1 FROM structure_path_snapshot latest WHERE latest.root_id = s.root_id
                AND latest.location_id = s.location_id AND latest.revision > s.revision)
              AND NOT EXISTS(SELECT 1 FROM structure_current_path_snapshot copy WHERE copy.root_id = $root
                AND copy.observed_content_id = $movedContent AND copy.location_id <> $file)
            LIMIT 2;
            """;
        string old;
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read()) return null;
            old = rows.GetString(0);
            if (rows.Read()) return null;
        }
        command.Parameters["$file"].Value = old;
        try { return ReadOneCandidateReview(command, "1", "g.revision DESC, r.version DESC"); }
        finally { command.Parameters["$file"].Value = file; }
    }

    private static string ReleaseSignature(string path)
    {
        var parsed = ReleaseNameParser.ParseStem(Path.GetFileNameWithoutExtension(path));
        return JsonSerializer.Serialize(new
        {
            Editions = parsed.EditionContexts.Select(item => item.Kind).Distinct().Order(),
            Tags = parsed.ReleaseAnnotations.Where(item => item.Kind is ReleaseAnnotationKind.Language or ReleaseAnnotationKind.Source or ReleaseAnnotationKind.Unclassified)
                .Select(item => item.Value.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal),
        });
    }
}
