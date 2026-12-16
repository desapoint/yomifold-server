using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    internal static void MigrateCanonicalReadingState(SqliteConnection database, SqliteCommand command)
    {
        RecordChapterIdentities(database, command);
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM existing_chapter_labels label
                WHERE label.label = '' AND (
                    EXISTS(SELECT 1 FROM chapter_completion c WHERE c.work_key = label.work_key AND c.volume = label.volume AND c.chapter = '')
                    OR EXISTS(SELECT 1 FROM preferred_chapter_release p WHERE p.work_key = label.work_key AND p.volume = label.volume AND p.chapter = '')));
            """;
        if ((long)command.ExecuteScalar()! != 0)
            throw new InvalidOperationException("Cannot migrate reading records that have an empty chapter label.");

        command.CommandText = """
            INSERT INTO canonical_chapter_state(owner_id, chapter_id, imported_completed)
            SELECT c.owner_id, chapter.id, c.completed FROM chapter_completion c
            JOIN canonical_chapter chapter ON chapter.work_key = c.work_key AND chapter.source = ''
                AND chapter.volume = c.volume AND chapter.label = c.chapter
            WHERE TRUE
            ON CONFLICT(owner_id, chapter_id) DO UPDATE SET imported_completed = excluded.imported_completed;

            INSERT INTO canonical_chapter_state(owner_id, chapter_id, imported_preferred_content_id)
            SELECT p.owner_id, chapter.id, p.content_id FROM preferred_chapter_release p
            JOIN canonical_chapter chapter ON chapter.work_key = p.work_key AND chapter.source = ''
                AND chapter.volume = p.volume AND chapter.label = p.chapter
            WHERE TRUE
            ON CONFLICT(owner_id, chapter_id) DO UPDATE SET imported_preferred_content_id = excluded.imported_preferred_content_id;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM chapter_completion) = (SELECT COUNT(*) FROM canonical_chapter_state WHERE imported_completed IS NOT NULL)
                AND (SELECT COUNT(*) FROM preferred_chapter_release) =
                    (SELECT COUNT(*) FROM canonical_chapter_state WHERE imported_preferred_content_id IS NOT NULL);
            """;
        if ((long)command.ExecuteScalar()! != 1)
            throw new InvalidOperationException("Some reading records could not be matched to a canonical chapter.");

        command.CommandText = """
            DROP VIEW existing_chapter_labels;
            CREATE VIEW existing_chapter_labels AS
                SELECT work_key, '' AS source, volume, chapter AS label FROM canonical_legacy_coverage
                UNION SELECT series_id, '', volume, chapter FROM series_release_metadata WHERE chapter <> ''
                UNION SELECT edition.work_key, edition.edition, edition.volume, label.value
                    FROM edition_volume_manifest edition, json_each(edition.chapters) label;
            DROP TABLE chapter_completion;
            DROP TABLE preferred_chapter_release;
            DROP TRIGGER cover_reading_canonical_chapter_state_update;
            CREATE TRIGGER cover_reading_canonical_chapter_state_update
            AFTER UPDATE OF chapter_id, owner_id, completed, completion_members, imported_completed ON canonical_chapter_state
            BEGIN
                INSERT INTO cover_reading_invalidate
                    SELECT work_key, OLD.owner_id FROM canonical_chapter WHERE id = OLD.chapter_id
                    UNION SELECT work_key, NEW.owner_id FROM canonical_chapter WHERE id = NEW.chapter_id;
            END;
            INSERT INTO cover_reading_invalidate
                SELECT chapter.work_key, state.owner_id FROM canonical_chapter_state state JOIN canonical_chapter chapter ON chapter.id = state.chapter_id;
            """;
        command.ExecuteNonQuery();
    }

    // The tuple is an input alias. An ambiguous tuple has no single logical target.
    // When a file changes work keys on publication, its old inferred reference is kept as history.
    // Only current file evidence or an explicit review should compete for an active tuple.
    private static string ChapterStateQueries => ChapterIdentityQueries() + ", " + ChapterReadingStateQueries;

    private static string ChapterIdentityQueries() => $$"""
        chapter_refs AS MATERIALIZED (
            SELECT * FROM chapter_reference WHERE work_key IN ({{GroupWorkKeys}})
        ), active_legacy_coverage AS MATERIALIZED (
            SELECT work_key, content_id, volume, chapter FROM canonical_legacy_coverage WHERE work_key IN ({{GroupWorkKeys}})
        ), {{ChapterTupleQueries(batched: false)}}
        """;

    private static string ChapterTupleQueries(bool batched)
    {
        string Scope(string alias) => batched ? alias + ".scope_id, " : "";
        string Match(string left, string right) => batched ? left + ".scope_id = " + right + ".scope_id AND " : "";
        var volumeLinks = batched ? "batch_volume_links" : "(" + VolumeLinks + ")";
        return $$"""
        edition_claims AS MATERIALIZED (
            SELECT DISTINCT {{Scope("ref")}}ref.volume, ref.label, ref.canonical_id, asset.content_id FROM chapter_refs ref
            JOIN chapter_edition_member member ON member.reference_id = ref.id
            JOIN edition_volume_release asset ON asset.manifest_id = member.manifest_id
        ), unowned_membership AS (
            SELECT {{Scope("ref")}}MIN(member.volume) AS volume, member.label FROM chapter_edition_member member
            JOIN chapter_refs ref ON ref.id = member.reference_id
            WHERE NOT EXISTS (SELECT 1 FROM edition_claims claim WHERE {{Match("claim", "ref")}}claim.label = member.label)
            GROUP BY {{Scope("ref")}}member.label HAVING COUNT(*) = 1
        ), chapter_tuples AS MATERIALIZED (
            SELECT {{(batched ? "scope_id, " : "")}}volume, label, MIN(canonical_id) AS canonical_id
            FROM (
                SELECT {{Scope("ref")}}ref.volume, ref.label, ref.canonical_id FROM chapter_refs ref WHERE ref.source = ''
                AND (ref.resolution IN ('reviewed', 'separate')
                    OR EXISTS (SELECT 1 FROM active_legacy_coverage active WHERE {{Match("active", "ref")}}active.work_key = ref.work_key
                        AND active.volume = ref.volume AND active.chapter = ref.label)
                    OR NOT EXISTS (SELECT 1 FROM active_legacy_coverage active
                        WHERE {{Match("active", "ref")}}active.volume = ref.volume AND active.chapter = ref.label))
                AND (
                    NOT EXISTS (SELECT 1 FROM edition_claims claim WHERE {{Match("claim", "ref")}}claim.volume = ref.volume AND claim.label = ref.label)
                    OR EXISTS (SELECT 1 FROM active_legacy_coverage c
                        WHERE {{Match("c", "ref")}}c.work_key = ref.work_key AND c.volume = ref.volume AND c.chapter = ref.label
                            AND NOT EXISTS (SELECT 1 FROM edition_claims claim WHERE {{Match("claim", "c")}}claim.volume = c.volume
                                AND claim.label = c.chapter AND claim.content_id = c.content_id)))
                UNION
                SELECT {{Scope("claim")}}volume, label, canonical_id FROM edition_claims claim
                UNION
                SELECT {{Scope("ref")}}member.volume, ref.label, ref.canonical_id FROM unowned_membership member
                JOIN chapter_refs ref ON {{Match("ref", "member")}}ref.label = member.label AND ref.source = '' AND ref.volume = ''
                WHERE NOT EXISTS (SELECT 1 FROM active_legacy_coverage c JOIN chapter_refs known
                        ON {{Match("known", "c")}}known.work_key = c.work_key AND known.source = '' AND known.volume = c.volume AND known.label = c.chapter
                    WHERE {{Match("c", "ref")}}c.chapter = member.label)
                UNION
                -- A reviewed scoped member is an explicit identity even when no asset is linked.
                -- Non-numeric members are not merged into the absolute numeric scheme.
                SELECT {{Scope("ref")}}member.volume, ref.label, ref.canonical_id FROM chapter_edition_member member
                JOIN chapter_refs ref ON ref.id = member.reference_id
                WHERE (member.absolute_numbering AND ref.kind <> 'chapter' OR ref.resolution IN ('reviewed', 'separate'))
                    AND NOT EXISTS (SELECT 1 FROM edition_claims claim WHERE {{Match("claim", "ref")}}claim.volume = member.volume AND claim.label = ref.label)
                    AND NOT EXISTS (SELECT 1 FROM chapter_refs local WHERE {{Match("local", "ref")}}local.source = '' AND local.label = ref.label
                        AND local.volume IN ('', member.volume) AND local.canonical_id <> ref.canonical_id)
                UNION
                SELECT {{Scope("ref")}}link.volume, ref.label, ref.canonical_id FROM chapter_refs ref
                JOIN {{volumeLinks}} link ON {{Match("link", "ref")}}link.chapter = ref.label
                WHERE ref.volume = '' AND ref.source = ''
            ) GROUP BY {{(batched ? "scope_id, " : "")}}volume, label HAVING COUNT(DISTINCT canonical_id) = 1
        )
        """;
    }

    private const string ChapterReadingStateQueries = """
        inherited_chapter_evidence AS (
            SELECT ref.canonical_id, state.imported_completed AS completed, state.imported_preferred_content_id AS preference
            FROM chapter_refs ref JOIN canonical_chapter_state state ON state.owner_id = $owner AND state.chapter_id = ref.id
            WHERE state.imported_completed IS NOT NULL OR state.imported_preferred_content_id IS NOT NULL
            UNION ALL
            SELECT ref.canonical_id, state.completed, CASE WHEN state.preference_set THEN COALESCE(state.preferred_content_id, '') END FROM chapter_refs ref
            JOIN canonical_chapter_state state ON state.owner_id = $owner AND state.chapter_id = ref.id
            WHERE ref.id <> ref.canonical_id
        ), inherited_chapter_state AS (
            SELECT canonical_id, CASE WHEN COUNT(DISTINCT completed) = 1 THEN MIN(completed) END AS completed,
                CASE WHEN COUNT(DISTINCT preference) = 1 THEN MIN(preference) END AS preference,
                COUNT(DISTINCT completed) > 1 AS completion_conflict,
                COUNT(DISTINCT preference) > 1 AS preference_conflict
            FROM inherited_chapter_evidence GROUP BY canonical_id
        ), chapter_members AS MATERIALIZED (
            SELECT canonical_id, json_group_array(id ORDER BY id) AS members FROM chapter_refs GROUP BY canonical_id
        ), state_candidates AS (
            SELECT member.canonical_id, member.members, state.completed, state.preferred_content_id,
                state.preference_set, inherited.completed AS inherited_completed, inherited.preference AS inherited_preference,
                COALESCE(state.completion_members = member.members, 0) AS reviewed_completion,
                COALESCE(state.preference_members = member.members, 0) AS reviewed_preference,
                COALESCE(inherited.completion_conflict, 0)
                    OR COALESCE(state.completed <> inherited.completed, 0) AS completion_disagrees,
                COALESCE(inherited.preference_conflict, 0)
                    OR COALESCE(state.preference_set AND COALESCE(state.preferred_content_id, '') <> inherited.preference, 0) AS preference_disagrees
            FROM chapter_members member
            LEFT JOIN canonical_chapter_state state ON state.owner_id = $owner AND state.chapter_id = member.canonical_id
            LEFT JOIN inherited_chapter_state inherited ON inherited.canonical_id = member.canonical_id
        ), chapter_state AS MATERIALIZED (
            SELECT canonical_id,
                CASE WHEN reviewed_completion OR NOT completion_disagrees THEN COALESCE(completed, inherited_completed) END AS completed,
                CASE WHEN reviewed_preference OR NOT preference_disagrees THEN
                    CASE WHEN preference_set THEN preferred_content_id ELSE NULLIF(inherited_preference, '') END END AS preference,
                NOT reviewed_completion AND completion_disagrees AS completion_conflict,
                NOT reviewed_preference AND preference_disagrees AS preference_conflict
            FROM state_candidates
        )
        """;

    private static bool SaveCanonicalChapterCompletions(SqliteCommand command, IReadOnlyCollection<string> ids) =>
        SaveCanonicalChapterCompletions(command, """
            SELECT DISTINCT ref.canonical_id FROM chapter_refs ref JOIN json_each($chapterIds) requested ON requested.value = ref.id
            """, ids);

    private static bool SaveCanonicalChapterCompletions(SqliteCommand command, string targets, IReadOnlyCollection<string>? ids = null)
    {
        if (ids is not null)
        {
            command.Parameters.AddWithValue("$chapterIds", JsonSerializer.Serialize(ids));
            command.CommandText = "WITH " + ChapterStateQueries + """
                SELECT COUNT(*) FROM chapter_refs WHERE id IN (SELECT value FROM json_each($chapterIds));
                """;
            if ((long)command.ExecuteScalar()! != ids.Count) return false;
        }

        command.CommandText = "WITH " + ChapterStateQueries + ", targets AS (" + targets + """
            )
            INSERT INTO canonical_chapter_state(owner_id, chapter_id, completed, completion_members)
                SELECT $owner, canonical_id, $completed, members FROM targets JOIN chapter_members USING(canonical_id) WHERE TRUE
            ON CONFLICT(owner_id, chapter_id) DO UPDATE SET completed = excluded.completed,
                completion_members = excluded.completion_members;
            """;
        command.ExecuteNonQuery();
        return true;
    }

    private static string? ResolveChapterTuple(SqliteCommand command)
    {
        command.CommandText = "WITH " + ChapterStateQueries + """
            SELECT canonical_id FROM chapter_tuples WHERE volume = $volume AND label = $chapter;
            """;
        return (string?)command.ExecuteScalar();
    }

    public bool SaveCanonicalChapterCompletion(Guid root, string series, string id, Guid owner, bool completed, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return false;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$completed", completed);
        if (!SaveCanonicalChapterCompletions(command, [id])) return false;
        transaction.Commit();
        return true;
    }

    private static bool SaveCanonicalPreference(SqliteCommand command, string id, string? contentId, bool published)
    {
        if (contentId is not null && !CanonicalChapterReleases(command, id, published).Any(file => file.ContentId == contentId))
            return false;
        if (!command.Parameters.Contains("$canonical")) command.Parameters.AddWithValue("$canonical", id);
        command.Parameters.AddWithValue("$content", (object?)contentId ?? DBNull.Value);
        command.CommandText = "WITH " + ChapterStateQueries + """
            INSERT INTO canonical_chapter_state(owner_id, chapter_id, preference_set, preferred_content_id, preference_members)
                SELECT $owner, canonical_id, 1, $content, members FROM chapter_refs JOIN chapter_members USING(canonical_id)
                WHERE id = $canonical AND NOT EXISTS (SELECT 1 FROM file_operation operation
                    WHERE operation.content_id = $content AND operation.deletion_kind IS NOT NULL
                        AND operation.state IN ('applying', 'restoring'))
            ON CONFLICT(owner_id, chapter_id) DO UPDATE SET preference_set = 1,
                preferred_content_id = excluded.preferred_content_id, preference_members = excluded.preference_members;
            """;
        return command.ExecuteNonQuery() == 1;
    }

    public bool SaveCanonicalChapterPreference(Guid root, string series, string id, Guid owner, string? contentId, bool published)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published);
        if (!GroupExists(command, published)) return false;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        if (!SaveCanonicalPreference(command, id, contentId, published)) return false;
        transaction.Commit();
        return true;
    }
}
