using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private sealed record IndexedPublicationSource(PublicationSourceRevision Revision, string Path, string Extension, string? Folder,
        string RootState, string Source, string PathState, string? SeriesKey, string? SeriesTitle, string? VolumeHint, string? ChapterHint,
        bool AssociationReviewed, string? WorkKey);

    private const int MaxExtractionBytes = 1_048_576;
    private static readonly JsonSerializerOptions ExtractionJson = new() { Converters = { new NumericLabelConverter() } };

    private sealed class NumericLabelConverter : JsonConverter<NumericPublicationLabel>
    {
        public override NumericPublicationLabel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && NumericPublicationLabel.Parse(reader.GetString()!) is { } label
                ? label : throw new JsonException("Invalid publication number.");

        public override void Write(Utf8JsonWriter writer, NumericPublicationLabel value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value);
    }

    // The caller supplies the authorized root and the exact indexed location.
    internal PublicationSourceEvidence? ReadPublicationSourceEvidence(Guid root, string file)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        return ReadPublicationSourceEvidence(command, root, file);
    }

    private static PublicationSourceEvidence? ReadPublicationSourceEvidence(SqliteCommand command, Guid root, string file)
    {
        if (CurrentPublicationSource(command, root, file) is not { } source) return null;
        var legacy = ReadLegacyPublicationEvidence(command, source);
        return new(source.Revision, source.Path, source.Extension, source.Folder, source.RootState, source.Source, source.PathState,
            source.SeriesKey, source.SeriesTitle, source.VolumeHint, source.ChapterHint, source.AssociationReviewed,
            JsonSerializer.Deserialize<LegacyPublicationEvidence>(legacy)!, LegacyEvidenceRevision(legacy));
    }

    private static string LegacyEvidenceRevision(string evidence) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(evidence)));

    private static string ReadLegacyPublicationEvidence(SqliteCommand command, IndexedPublicationSource source)
    {
        command.Parameters.AddWithValue("$content", (object?)source.Revision.ContentId ?? DBNull.Value);
        command.Parameters.AddWithValue("$work", (object?)source.WorkKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$series", (object?)source.SeriesKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$volumeHint", (object?)source.VolumeHint ?? DBNull.Value);
        command.Parameters.AddWithValue("$chapterHint", (object?)source.ChapterHint ?? DBNull.Value);
        command.CommandText = """
            WITH work_keys(key) AS (
                SELECT $work WHERE $work IS NOT NULL
                UNION SELECT lower($root) || '/' || $series WHERE $series IS NOT NULL AND $work IS NOT NULL
                UNION SELECT previous_id FROM series_identity_alias WHERE series_id = $work
                UNION SELECT alias.work_key FROM catalog_work_alias current JOIN catalog_work_alias alias ON alias.work_id = current.work_id
                    WHERE current.work_key = $work
            ), editions AS (
                SELECT manifest.* FROM edition_volume_manifest manifest JOIN edition_volume_release release ON release.manifest_id = manifest.id
                WHERE manifest.work_key IN (SELECT key FROM work_keys) AND release.content_id = $content
            ), observed_labels(volume, chapter) AS (
                SELECT volume, chapter FROM content_chapter WHERE content_id = $content
                UNION SELECT observation.volume, member.value FROM inferred_volume_chapters observation, json_each(observation.chapters) member
                    WHERE observation.content_id = $content
                UNION SELECT COALESCE($volumeHint, ''), $chapterHint WHERE $chapterHint IS NOT NULL
                UNION SELECT edition.volume, member.value FROM editions edition, json_each(edition.chapters) member
            )
            SELECT json_object(
                'WorkKey', $work,
                'ManualVolume', (SELECT manual_volume FROM library_content WHERE id = $content),
                'Reviewed', json((SELECT json_group_array(json_object('Volume', volume, 'Chapter', chapter) ORDER BY volume, chapter)
                    FROM content_chapter WHERE content_id = $content)),
                'Inferred', json((SELECT json_object('Volume', observation.volume, 'Chapters', json(observation.chapters),
                    'Source', observation.source,
                    'Active', json(CASE WHEN EXISTS(SELECT 1 FROM active_inferred_volume_chapters WHERE content_id = $content)
                        THEN 'true' ELSE 'false' END))
                    FROM inferred_volume_chapters observation WHERE observation.content_id = $content)),
                'Editions', json((SELECT json_group_array(json_object('Id', id, 'Edition', edition, 'Volume', volume,
                    'Chapters', json(chapters), 'Absolute', json(CASE WHEN absolute_numbering THEN 'true' ELSE 'false' END))
                    ORDER BY edition, volume, id) FROM editions)),
                'VolumeLinks', json((SELECT json_group_array(json_object('Volume', volume, 'Chapter', chapter) ORDER BY volume, chapter)
                    FROM chapter_volume_link WHERE root_id = $root AND series_key = $series)),
                'Aliases', json((SELECT json_group_array(json_object('SourceId', ref.id, 'TargetId',
                    COALESCE(review.target_id, CASE WHEN excluded.reference_id IS NULL THEN auto.target_id END),
                    'NumberingSource', ref.source, 'Volume', ref.volume, 'Chapter', ref.label,
                    'Basis', CASE WHEN review.source_id IS NOT NULL THEN 'reviewed'
                        WHEN excluded.reference_id IS NOT NULL THEN 'excluded' ELSE auto.basis END,
                    'ReviewedAt', review.updated_at) ORDER BY ref.volume, ref.label, ref.id)
                    FROM canonical_chapter ref
                    LEFT JOIN canonical_chapter_mapping review ON review.source_id = ref.id
                    LEFT JOIN chapter_automatic_mapping auto ON auto.source_id = ref.id
                    LEFT JOIN chapter_mapping_exclusion excluded ON excluded.reference_id = ref.id
                    WHERE ref.work_key IN (SELECT key FROM work_keys)
                        AND (review.source_id IS NOT NULL OR auto.source_id IS NOT NULL OR excluded.reference_id IS NOT NULL)
                        AND EXISTS(SELECT 1 FROM observed_labels label WHERE label.volume = ref.volume AND label.chapter = ref.label))),
                'DraftCoverage', json((SELECT json_object('Volume', volume, 'Chapters', json(chapters),
                    'WholeVolume', json(CASE WHEN whole_volume THEN 'true' ELSE 'false' END))
                    FROM import_file_coverage WHERE file_id = $file AND content_id = $content)),
                'SeriesDraftRevision', (SELECT revision FROM import_series_draft WHERE root_id = $root AND series_key = $series));
            """;
        return (string)command.ExecuteScalar()!;
    }

    internal SavedArchiveExtraction? ReadArchiveExtraction(Guid root, string file, PublicationSourceRevision expected, int extractorRevision, int pageRevision)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        if (BindExtraction(command, root, file, expected, extractorRevision, pageRevision) is null) return null;
        return ReadBoundArchiveExtraction(command);
    }

    internal ArchiveExtractionEvidence? ReadReaderArchiveExtraction(ReaderSource source, string contentId)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        if (CurrentPublicationSource(command, source.RootId, source.FileId) is not { PathState: "indexed" } current ||
            current.Revision.ContentId != contentId || current.Revision.Sha256 != Convert.ToHexStringLower(source.Hash)) return null;

        command.Parameters.AddWithValue("$content", contentId);
        command.Parameters.AddWithValue("$extractor", ArchiveStructureExtractor.Revision);
        command.Parameters.AddWithValue("$page", BookReader.PageRevision);
        return ReadBoundArchiveExtraction(command)?.Evidence;
    }

    private static SavedArchiveExtraction? ReadBoundArchiveExtraction(SqliteCommand command)
    {
        command.CommandText = """
            SELECT observed_at, evidence FROM structure_archive_extraction
            WHERE content_id = $content AND extractor_revision = $extractor AND page_revision = $page;
            """;
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        try
        {
            var evidence = JsonSerializer.Deserialize<ArchiveExtractionEvidence>(rows.GetString(1), ExtractionJson);
            return evidence is not null && ValidExtraction(evidence) ? new(rows.GetDateTimeOffset(0), evidence) : null;
        }
        catch (JsonException) { return null; }
    }

    internal bool SaveArchiveExtraction(Guid root, string file, PublicationSourceRevision expected, int extractorRevision, int pageRevision,
        string observedSha256, ArchiveExtractionEvidence evidence)
    {
        // The extractor supplies the digest of the bytes it actually inspected.
        if (expected.Sha256 is null || !expected.Sha256.Equals(observedSha256, StringComparison.OrdinalIgnoreCase) ||
            SerializeArchiveExtraction(evidence) is not { } payload) return false;

        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        if (BindExtraction(command, root, file, expected, extractorRevision, pageRevision) is not { RootState: not "unavailable" }) return false;
        command.Parameters.AddWithValue("$observed", DateTimeOffset.UtcNow);
        command.Parameters.AddWithValue("$evidence", payload);
        command.CommandText = """
            INSERT INTO structure_archive_extraction(content_id, extractor_revision, page_revision, observed_at, evidence)
            VALUES ($content, $extractor, $page, $observed, $evidence)
            ON CONFLICT(content_id, extractor_revision, page_revision) DO NOTHING;
            """;
        if (command.ExecuteNonQuery() == 0)
        {
            command.CommandText = """
                SELECT evidence = $evidence FROM structure_archive_extraction
                WHERE content_id = $content AND extractor_revision = $extractor AND page_revision = $page;
                """;
            if (command.ExecuteScalar() is not long equal || equal != 1) return false;
        }
        transaction.Commit();
        return true;
    }

    private static string? SerializeArchiveExtraction(ArchiveExtractionEvidence evidence)
    {
        if (!ValidExtraction(evidence)) return null;
        var payload = JsonSerializer.Serialize(evidence, ExtractionJson);
        return Encoding.UTF8.GetByteCount(payload) <= MaxExtractionBytes ? payload : null;
    }

    private static IndexedPublicationSource? BindExtraction(SqliteCommand command, Guid root, string file, PublicationSourceRevision expected,
        int extractorRevision, int pageRevision)
    {
        if (extractorRevision <= 0 || pageRevision <= 0 || expected is not { ContentId: { } content, Sha256: not null } ||
            CurrentPublicationSource(command, root, file) is not { PathState: "indexed" } current || current.Revision != expected)
            return null;
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$extractor", extractorRevision);
        command.Parameters.AddWithValue("$page", pageRevision);
        return current;
    }

    private static IndexedPublicationSource? CurrentPublicationSource(SqliteCommand command, Guid root, string file)
    {
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$file", file);
        command.CommandText = """
            SELECT s.id, s.revision, s.observed_content_id, s.observed_sha256, s.relative_path, s.extension,
                folder.relative_path, s.root_state, s.source, s.path_state, s.legacy_series_key, s.legacy_series_title,
                s.legacy_volume_hint, s.legacy_chapter_hint, s.legacy_file_review, work.work_key
            FROM structure_current_path_snapshot s
            LEFT JOIN structure_folder_context folder ON folder.id = s.folder_id AND folder.root_id = s.root_id
            LEFT JOIN chapter_location_work work ON work.id = s.location_id AND work.root_id = s.root_id
            WHERE s.root_id = $root AND s.location_id = $file;
            """;
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var sha256 = rows.IsDBNull(3) ? null : Convert.ToHexStringLower((byte[])rows.GetValue(3));
        return new(new(rows.GetString(0), rows.GetInt64(1), ReadText(rows, 2), sha256), rows.GetString(4), rows.GetString(5),
            ReadText(rows, 6), rows.GetString(7), rows.GetString(8), rows.GetString(9), ReadText(rows, 10), ReadText(rows, 11),
            ReadText(rows, 12), ReadText(rows, 13), rows.GetBoolean(14), ReadText(rows, 15));
    }

    private static bool ValidExtraction(ArchiveExtractionEvidence evidence)
    {
        if (!Enum.IsDefined(evidence.State) || evidence.PageCount is < 0 || evidence.Folders is not { Length: <= 512 }) return false;
        if (evidence.State == ArchiveExtractionState.Complete && evidence.PageCount is null) return false;
        if (evidence.State is ArchiveExtractionState.Unreadable or ArchiveExtractionState.Unsupported &&
            (evidence.PageCount is > 0 || evidence.Folders.Length > 0)) return false;

        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in evidence.Folders)
        {
            if (folder is null || folder.Path is not { Length: > 0 and <= 4096 } path ||
                path.Any(char.IsControl) || path.Contains('\\') ||
                path.Split('/').Any(component => component is "" or "." or "..") ||
                !paths.Add(path) || !ValidNumbering(folder.Numbering, path.AsSpan(path.LastIndexOf('/') + 1), NumberingBasis.ArchiveFolder))
                return false;
            if (folder.FirstPage is not null || folder.LastPage is not null)
            {
                if (folder.FirstPage is not >= 0 || folder.LastPage is not { } last ||
                    last < folder.FirstPage || evidence.PageCount is not { } pages || last >= pages) return false;
            }
        }
        return evidence.Structure is null || ValidStructure(evidence, evidence.Structure);
    }

    private static bool ValidStructure(ArchiveExtractionEvidence evidence, ArchiveStructureDetails structure)
    {
        const ArchiveStructureIssue known = ArchiveStructureIssue.RejectedPagePath | ArchiveStructureIssue.DuplicatePageName |
            ArchiveStructureIssue.UnreadablePage | ArchiveStructureIssue.InspectionLimit | ArchiveStructureIssue.InvalidComicInfo |
            ArchiveStructureIssue.AmbiguousComicInfo | ArchiveStructureIssue.ConflictingVolume | ArchiveStructureIssue.CompetingChapters |
            ArchiveStructureIssue.DiscontinuousFolder;
        if ((structure.Issues & ~known) != 0 || evidence.PageCount > ArchivePages.MaxEntryCount ||
            evidence.State is not (ArchiveExtractionState.Complete or ArchiveExtractionState.Partial) ||
            (evidence.State == ArchiveExtractionState.Complete) != (structure.Issues == ArchiveStructureIssue.None) ||
            structure.Unassigned is not { Length: <= ArchivePages.MaxEntryCount } ||
            structure.PageLabels is not { Length: <= ArchiveStructureExtractor.MaxObservations }) return false;

        var last = -1;
        foreach (var span in structure.Unassigned)
        {
            if (!ValidSpan(span, evidence.PageCount) || span!.FirstPage <= last) return false;
            last = span.LastPage;
        }
        last = -1;
        foreach (var label in structure.PageLabels)
        {
            if (label is not { Path: { } path } || !ArchiveStructureExtractor.SafePath(path) || !ValidSpan(label.Span, evidence.PageCount) ||
                label.Span.FirstPage <= last || label.Span.FirstPage == label.Span.LastPage ||
                !ValidNumbering(label.Numbering, Path.GetFileNameWithoutExtension(path), NumberingBasis.Filename)) return false;
            last = label.Span.LastPage;
        }

        if (structure.ComicInfo is not { } info) return true;
        if (info.Path is not { } metadata || !ArchiveStructureExtractor.SafePath(metadata) ||
            !Path.GetFileName(metadata).Equals("ComicInfo.xml", StringComparison.OrdinalIgnoreCase) ||
            info.Pages is not { Length: <= ArchiveStructureExtractor.MaxObservations } ||
            !new[] { info.Series, info.Title, info.Volume, info.Number, info.Count, info.PageCount }.All(ArchiveComicInfoEvidence.SafeField)) return false;
        last = -1;
        var readerPages = new HashSet<int>();
        foreach (var page in info.Pages)
        {
            if (page is null || page.Image <= last || page.Image >= ArchivePages.MaxEntryCount || page.ReaderPage < 0 ||
                evidence.PageCount is not { } count || page.ReaderPage >= count || !readerPages.Add(page.ReaderPage) ||
                !ArchiveComicInfoEvidence.SafeField(page.Type) || !ArchiveComicInfoEvidence.SafeField(page.Bookmark)) return false;
            last = page.Image;
        }
        return true;
    }

    private static bool ValidSpan(ArchivePageSpan? span, int? pageCount) => span is { FirstPage: >= 0 } &&
        span.LastPage >= span.FirstPage && pageCount is { } count && span.LastPage < count;

    private static bool ValidNumbering(ParsedReleaseName? numbering, ReadOnlySpan<char> name, NumberingBasis basis)
    {
        if (numbering is not { OriginalStem: { } stem, Claims: { Length: <= 512 } claims, Diagnostics: { Length: <= 512 } diagnostics } ||
            !name.SequenceEqual(stem)) return false;
        return !claims.Any(claim => claim is null || claim.Basis != basis || !Enum.IsDefined(claim.Kind) ||
                   !Enum.IsDefined(claim.Namespace) || !Enum.IsDefined(claim.Confidence) || !WithinStem(stem, claim.Offset, claim.Length) ||
                   !stem.AsSpan(claim.Offset, claim.Length).SequenceEqual(claim.RawText)) &&
               !diagnostics.Any(diagnostic => diagnostic is null || !Enum.IsDefined(diagnostic.Code) ||
                   !WithinStem(stem, diagnostic.Offset, diagnostic.Length));
    }

    private static bool WithinStem(string stem, int offset, int length) => offset >= 0 && length >= 0 && offset <= stem.Length - length;
}
