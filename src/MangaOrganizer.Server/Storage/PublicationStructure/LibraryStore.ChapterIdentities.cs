using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ChapterIdentity(string Id, string Label, string Kind, string? Edition, string? Volume, string CanonicalId,
    string CanonicalLabel, string? CanonicalVolume, string? CanonicalEdition, int Releases, bool? Completed, string? PreferredContentId,
    string WorkId, string Resolution, bool CompletionConflict, bool PreferenceConflict, int? EditionPosition,
    string PublicationEvidence);
internal sealed record ChapterMappingImpact(string Revision, int Releases, int CompletionRecords, int PreferenceRecords);
internal sealed record ChapterMapping(string? ReferenceId, string? ExpectedId, string? CanonicalId, string? Revision = null);

internal sealed partial class LibraryStore
{
    internal static void RecordLegacyChapterIdentities(SqliteConnection database, SqliteCommand command, string? workKeys = null)
    {
        database.CreateFunction<string, string>("chapter_label_kind", ChapterKind, isDeterministic: true);
        command.CommandText = """
            INSERT OR IGNORE INTO canonical_chapter(work_key, source, volume, label, kind)
            SELECT labels.work_key, labels.source, labels.volume, labels.label, chapter_label_kind(labels.label)
            FROM existing_chapter_labels labels WHERE labels.label IS NOT NULL AND labels.label <> ''
            """ + (workKeys is null ? "" : " AND labels.work_key IN (" + workKeys + ")") + """

            AND NOT EXISTS (SELECT 1 FROM canonical_chapter chapter WHERE chapter.work_key = labels.work_key
                AND chapter.source = labels.source AND chapter.volume = labels.volume AND chapter.label = labels.label);
            """;
        command.ExecuteNonQuery();
    }

    private static string ChapterKind(string label) => BookNumbers.IsNumber(label) ? "chapter" :
        label.Length > 0 && char.IsAsciiDigit(label[0]) ? "part" : "extra";

    public CatalogPage<ChapterIdentity>? ReadChapterIdentities(Guid root, string series, Guid owner, bool published, string search, int offset, int limit, bool currentOnly)
    {
        using var database = OpenDatabase();
        RegisterTitleSearch(database);
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return null;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$search", search);
        command.Parameters.AddWithValue("$currentOnly", currentOnly);
        const string where = """
             AND ($search = '' OR title_contains(c.label, $search) OR title_contains(c.source, $search) OR c.volume = $search)
                 AND (NOT $currentOnly OR c.resolution <> 'legacy alias')
            """;
        var scope = " WHERE c.work_key IN (" + GroupWorkKeys + ")" + where;
        command.CommandText = "SELECT COUNT(*) FROM chapter_reference c" + scope;
        var total = (long)command.ExecuteScalar()!;
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        command.CommandText = ChapterCatalog(published, progressOnly: true) + """
            SELECT c.id, c.label, c.kind, NULLIF(c.source, ''), NULLIF(c.volume, ''),
                c.canonical_id, target.label, NULLIF(target.volume, ''), NULLIF(target.source, ''),
                (SELECT COUNT(DISTINCT asset.content_id) FROM chapter_assets asset
                    JOIN readable USING(content_id) WHERE asset.canonical_id = c.canonical_id),
                state.completed, state.preference, c.work_id, c.resolution, state.completion_conflict, state.preference_conflict,
                (SELECT MIN(ordinal) FROM chapter_edition_member WHERE reference_id = c.id) AS edition_position,
                CASE WHEN EXISTS(SELECT 1 FROM chapter_publication_declaration d WHERE d.reference_id = c.id AND d.active)
                    THEN 'user-declared'
                    WHEN EXISTS(SELECT 1 FROM catalog_logical current WHERE current.identity = c.canonical_id AND current.resolved)
                    THEN 'identified'
                    WHEN state.completed IS NOT NULL OR state.preference IS NOT NULL OR state.completion_conflict OR state.preference_conflict
                    THEN 'history-only'
                    WHEN EXISTS(SELECT 1 FROM identified label WHERE label.volume = c.volume AND label.chapter = c.label)
                    THEN 'unresolved'
                    ELSE 'retained-reference' END AS publication_evidence
            FROM chapter_refs c JOIN canonical_chapter target ON target.id = c.canonical_id
            JOIN chapter_state state ON state.canonical_id = c.canonical_id
            """ + scope + """

            ORDER BY CASE WHEN $currentOnly THEN c.resolution = 'unresolved' OR state.completion_conflict OR state.preference_conflict ELSE 0 END DESC,
                c.source <> '', c.source COLLATE NOCASE, chapter_sort(c.volume), edition_position NULLS LAST, chapter_sort(c.label), c.id LIMIT $limit OFFSET $offset;
            """;
        var items = new List<ChapterIdentity>(limit);
        using var rows = command.ExecuteReader();
        while (rows.Read())
            items.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), ReadText(rows, 3), ReadText(rows, 4),
                rows.GetString(5), rows.GetString(6), ReadText(rows, 7), ReadText(rows, 8), rows.GetInt32(9),
                rows.IsDBNull(10) ? null : rows.GetBoolean(10), ReadText(rows, 11), rows.GetString(12), rows.GetString(13),
                rows.GetBoolean(14), rows.GetBoolean(15), ReadInt(rows, 16), rows.GetString(17)));
        return new(total, items);
    }

    public ChapterMappingImpact? PreviewChapterMapping(Guid root, string series, string reference, string expected, string? target,
        Guid owner, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return null;
        AddWorkKey(command, root);
        return ReadChapterMappingImpact(command, reference, expected, target, owner, published);
    }

    private static ChapterMappingImpact? ReadChapterMappingImpact(SqliteCommand command, string reference, string expected,
        string? target, Guid owner, bool published)
    {
        command.Parameters.AddWithValue("$reference", reference);
        command.Parameters.AddWithValue("$expected", expected);
        command.Parameters.AddWithValue("$target", (object?)target ?? DBNull.Value);
        command.Parameters.AddWithValue("$owner", owner);
        command.CommandText = "WITH coverage AS (" + ScopedGroupCoverage(published) + "), " + ChapterStateQueries
            + ", covered AS (SELECT * FROM coverage), volume_archives AS (" + GroupVolumeArchives + "), " + ChapterAssets + """
            , affected AS (
                SELECT id, work_key, source, volume, label, canonical_id, resolution FROM chapter_refs
                WHERE canonical_id IN ($expected, $target) OR id = $reference
            ), member_state AS (
                SELECT ref.id AS ref_id, NULL AS content_id, state.imported_completed AS completed,
                    state.imported_preferred_content_id AS preference,
                    CASE WHEN state.imported_preferred_content_id IS NOT NULL THEN 1 END AS preference_set
                FROM affected ref JOIN canonical_chapter_state state ON state.owner_id = $owner AND state.chapter_id = ref.id
                WHERE state.imported_completed IS NOT NULL OR state.imported_preferred_content_id IS NOT NULL
                UNION ALL
                SELECT id, NULL, state.completed, state.preferred_content_id, state.preference_set
                FROM affected ref JOIN canonical_chapter_state state ON state.owner_id = $owner AND state.chapter_id = ref.id
                UNION ALL
                SELECT canonical_id, content_id, NULL, NULL, NULL FROM chapter_assets WHERE canonical_id IN ($expected, $target)
            )
            SELECT
                (SELECT json_group_array(json_array(id, canonical_id, resolution) ORDER BY id) FROM affected),
                json_group_array(json_array(ref_id, content_id, completed, preference, preference_set)
                    ORDER BY ref_id, content_id, completed, preference, preference_set),
                COUNT(DISTINCT content_id), COUNT(completed), COUNT(CASE WHEN preference_set = 1 THEN 1 END)
            FROM member_state
            HAVING EXISTS (SELECT 1 FROM affected WHERE id = $reference AND canonical_id = $expected)
                AND ($target IS NULL OR (
                    EXISTS (SELECT 1 FROM chapter_refs WHERE id = $target AND canonical_id = $target)
                    AND NOT EXISTS (SELECT 1 FROM canonical_chapter_mapping WHERE target_id = $reference)
                ));
            """;
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var revision = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{reference}:{expected}:{target}:{rows.GetString(0)}:{rows.GetString(1)}")));
        return new(revision, rows.GetInt32(2), rows.GetInt32(3), rows.GetInt32(4));
    }

    public bool SaveChapterMapping(Guid root, string series, string reference, string expected, string? target,
        string? revision, Guid owner, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return false;
        AddWorkKey(command, root);
        var impact = ReadChapterMappingImpact(command, reference, expected, target, owner, published);
        if (impact is null || (revision is null ? impact.CompletionRecords + impact.PreferenceRecords > 0 : revision != impact.Revision))
            return false;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.CommandText = """
            INSERT INTO chapter_mapping_history(reference_id, previous_id, target_id, changed_at)
            VALUES ($reference, $expected, $target, $now);
            """ + (target is null ? """
            DELETE FROM canonical_chapter_mapping WHERE source_id = $reference;
            INSERT OR IGNORE INTO chapter_mapping_exclusion(reference_id) VALUES ($reference);
            """ : """
            DELETE FROM chapter_mapping_exclusion WHERE reference_id = $reference;
            INSERT INTO canonical_chapter_mapping(source_id, target_id, updated_at) VALUES ($reference, $target, $now)
            ON CONFLICT(source_id) DO UPDATE SET target_id = excluded.target_id, updated_at = excluded.updated_at;
            """);
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public IReadOnlyList<ChapterRelease>? ReadCanonicalChapterReleases(Guid root, string series, string id, Guid owner, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return null;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        return CanonicalChapterReleases(command, id, published);
    }

    // Scope generic coverage to the requested group. An archive assigned to an edition
    // belongs to that edition's resolved chapters, even when another edition reuses its labels.
    private static string ChapterAssets => ChapterAssetQueries(batched: false);

    private static string ChapterAssetQueries(bool batched)
    {
        string Scope(string alias) => batched ? alias + ".scope_id, " : "";
        string Match(string left, string right) => batched ? left + ".scope_id = " + right + ".scope_id AND " : "";
        var files = batched ? "batch_files" : "library_file_numbered";
        var fileScope = batched ? "f.scope_id = archive.scope_id" : "f.root_id = $root AND " + GroupSeriesKeys;
        return $$"""
        edition_assets AS MATERIALIZED (
            SELECT DISTINCT {{Scope("ref")}}member.canonical_id, asset.content_id, member.volume, member.label
            FROM chapter_edition_member member JOIN chapter_refs ref ON ref.id = member.reference_id
            JOIN edition_volume_release asset ON asset.manifest_id = member.manifest_id
            WHERE EXISTS (SELECT 1 FROM coverage c WHERE {{Match("c", "ref")}}c.content_id = asset.content_id
                        AND c.volume = member.volume AND c.chapter = member.label)
                OR EXISTS (SELECT 1 FROM volume_archives archive WHERE {{Match("archive", "ref")}}archive.content_id = asset.content_id
                    AND NOT EXISTS (SELECT 1 FROM coverage c WHERE {{Match("c", "ref")}}c.content_id = asset.content_id))
        ), chapter_assets AS MATERIALIZED (
            SELECT DISTINCT {{Scope("tuple")}}tuple.canonical_id, c.content_id FROM coverage c JOIN chapter_tuples tuple
                ON {{Match("tuple", "c")}}tuple.volume = c.volume AND tuple.label = c.chapter
            WHERE NOT EXISTS (SELECT 1 FROM edition_assets e WHERE {{Match("e", "c")}}e.content_id = c.content_id
                AND e.volume = c.volume AND e.label = c.chapter AND e.canonical_id <> tuple.canonical_id)
            UNION
            SELECT {{Scope("asset")}}canonical_id, content_id FROM edition_assets asset
            UNION
            SELECT {{Scope("ref")}}ref.canonical_id, alignment.release_content_id
            FROM reader_chapter_alignment alignment JOIN chapter_refs ref ON ref.id = alignment.chapter_id
            JOIN reader_page_manifest original ON original.content_id = alignment.chapter_content_id
                AND original.page_revision = alignment.page_revision AND original.fingerprint = alignment.chapter_manifest
            JOIN reader_page_manifest release ON release.content_id = alignment.release_content_id
                AND release.page_revision = alignment.page_revision AND release.fingerprint = alignment.release_manifest
            JOIN volume_archives archive ON {{Match("archive", "ref")}}archive.content_id = alignment.release_content_id
            JOIN chapter_tuples tuple ON {{Match("tuple", "ref")}}tuple.canonical_id = ref.canonical_id
            JOIN {{files}} f ON f.content_id = archive.content_id AND f.volume_hint = tuple.volume
                AND {{fileScope}}
            JOIN coverage c ON {{Match("c", "ref")}}c.content_id = alignment.chapter_content_id AND c.volume = tuple.volume AND c.chapter = tuple.label
            WHERE alignment.page_revision = {{BookReader.PageRevision}}
                AND alignment.chapter_manifest IS NOT NULL AND alignment.release_manifest IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM coverage actual WHERE {{Match("actual", "archive")}}actual.content_id = archive.content_id)
        )
        """;
    }

    private static IReadOnlyList<ChapterRelease> CanonicalChapterReleases(SqliteCommand command, string id, bool published)
    {
        command.Parameters.AddWithValue("$canonical", id);
        command.CommandText = "WITH coverage AS (" + ScopedGroupCoverage(published) + "), "
            + ChapterStateQueries + ", covered AS (SELECT * FROM coverage), volume_archives AS ("
            + GroupVolumeArchives + "), " + ChapterAssets + ", readable AS ("
            + ReadableGroupFiles + SeriesVisibility(published) + $$"""
            )
            SELECT file.content_id, MIN(file.relative_path), file.extension,
                CASE WHEN review.content_id IS NULL AND NOT EXISTS(SELECT 1 FROM volume_archives WHERE content_id = file.content_id)
                    THEN {{ReaderDisplayPageIndex("file.content_id", "progress.page_index", "visibility")}} END,
                CASE WHEN review.content_id IS NOT NULL THEN NULLIF(review.visible_count, 0)
                    WHEN NOT EXISTS(SELECT 1 FROM volume_archives WHERE content_id = file.content_id)
                        THEN COALESCE(visibility.visible_count, progress.page_count, content.archive_page_count) END, 0,
                COALESCE(state.preference = file.content_id, 0) AS preferred
            FROM chapter_refs ref JOIN chapter_assets asset ON asset.canonical_id = ref.canonical_id
            JOIN readable file USING (content_id)
            JOIN library_content content ON content.id = file.content_id
            LEFT JOIN chapter_state state ON state.canonical_id = ref.canonical_id
            LEFT JOIN active_reader_review_projection visibility ON visibility.content_id = file.content_id
            LEFT JOIN active_reader_review_chapters review ON review.content_id = file.content_id
                AND review.chapter = ref.label AND (review.volume = ref.volume OR review.volume = '')
            LEFT JOIN reading_progress progress ON progress.content_id = file.content_id AND progress.owner_id = $owner
                AND {{ReadingActivity("progress")}}
            WHERE ref.id = $canonical
            GROUP BY file.content_id ORDER BY preferred DESC, MIN(file.relative_path);
            """;
        return ReadReleases(command);
    }
}
