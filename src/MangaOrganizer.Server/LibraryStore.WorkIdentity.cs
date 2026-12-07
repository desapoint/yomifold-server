using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    internal static void RecordChapterIdentities(SqliteConnection database, SqliteCommand command, string? workKeys = null)
    {
        RecordLegacyChapterIdentities(database, command, workKeys);
        command.CommandText = """
            CREATE TEMP TABLE IF NOT EXISTS identity_keys (key TEXT PRIMARY KEY) WITHOUT ROWID;
            DELETE FROM identity_keys;
            WITH requested(key) AS (
            """ + (workKeys is null ? """
                SELECT work_key AS key FROM canonical_chapter
                UNION SELECT id FROM series_metadata
                UNION SELECT previous_id FROM series_identity_alias
                UNION SELECT lower(root_id) || '/' || series_key FROM library_file WHERE series_key IS NOT NULL
                UNION SELECT lower(root_id) || '/' || series_key FROM series_metadata_binding
                UNION SELECT work_key FROM edition_volume_manifest
            """ : "SELECT * FROM (" + workKeys + ")") + """
            ) INSERT OR IGNORE INTO identity_keys SELECT key FROM requested WHERE key IS NOT NULL;
            CREATE TEMP TABLE IF NOT EXISTS identity_bindings (local_key TEXT PRIMARY KEY, metadata_key TEXT NOT NULL) WITHOUT ROWID;
            DELETE FROM identity_bindings;
            INSERT INTO identity_bindings
                SELECT lower(binding.root_id) || '/' || binding.series_key, binding.metadata_id
                FROM series_metadata_binding binding
                WHERE binding.metadata_id IN (SELECT key FROM identity_keys)
                    OR lower(binding.root_id) || '/' || binding.series_key IN (SELECT key FROM identity_keys);
            INSERT OR IGNORE INTO identity_keys SELECT local_key FROM identity_bindings;
            INSERT OR IGNORE INTO identity_keys SELECT metadata_key FROM identity_bindings;

            -- A reviewed association can attach metadata to an already identified local work.
            -- Competing local identities need their own aliases and retain their original state.
            INSERT OR IGNORE INTO catalog_work_alias(work_key, work_id)
                SELECT binding.metadata_key, MIN(local.work_id) FROM identity_bindings binding
                JOIN catalog_work_alias local ON local.work_key = binding.local_key
                GROUP BY binding.metadata_key HAVING COUNT(DISTINCT local.work_id) = 1;
            INSERT OR IGNORE INTO catalog_work(first_key)
                SELECT key FROM identity_keys JOIN series_metadata ON series_metadata.id = key
                WHERE NOT EXISTS (SELECT 1 FROM catalog_work_alias WHERE work_key = key);
            INSERT OR IGNORE INTO catalog_work_alias(work_key, work_id)
                SELECT work.first_key, work.id FROM catalog_work work JOIN identity_keys keys ON keys.key = work.first_key;
            INSERT OR IGNORE INTO catalog_work_alias(work_key, work_id)
                SELECT binding.local_key, metadata.work_id FROM identity_bindings binding
                JOIN catalog_work_alias metadata ON metadata.work_key = binding.metadata_key;

            -- A local work can join a confirmed work. Two previously confirmed works remain distinct.
            INSERT OR IGNORE INTO catalog_work_redirect(previous_id, work_id)
                SELECT local.work_id, MIN(metadata.work_id) FROM identity_bindings binding
                JOIN catalog_work_alias local ON local.work_key = binding.local_key
                JOIN catalog_work_alias metadata ON metadata.work_key = binding.metadata_key
                WHERE local.work_id <> metadata.work_id AND NOT EXISTS (
                    SELECT 1 FROM catalog_work_alias known JOIN series_metadata m ON m.id = known.work_key
                    WHERE known.work_id = local.work_id)
                GROUP BY local.work_id HAVING COUNT(DISTINCT metadata.work_id) = 1;
            UPDATE catalog_work_alias AS alias SET work_id = redirect.work_id
                FROM catalog_work_redirect redirect WHERE redirect.previous_id = alias.work_id;
            UPDATE catalog_work_redirect AS older SET work_id = newer.work_id
                FROM catalog_work_redirect newer WHERE newer.previous_id = older.work_id;
            INSERT OR IGNORE INTO catalog_work_alias(work_key, work_id)
                SELECT old.previous_id, current.work_id FROM series_identity_alias old
                JOIN catalog_work_alias current ON current.work_key = old.series_id
                WHERE old.previous_id IN (SELECT key FROM identity_keys) OR old.series_id IN (SELECT key FROM identity_keys);
            INSERT OR IGNORE INTO catalog_work(first_key)
                SELECT key FROM identity_keys WHERE NOT EXISTS (SELECT 1 FROM catalog_work_alias WHERE work_key = key);
            INSERT OR IGNORE INTO catalog_work_alias(work_key, work_id)
                SELECT work.first_key, work.id FROM catalog_work work JOIN identity_keys keys ON keys.key = work.first_key;

            CREATE TEMP TABLE IF NOT EXISTS identity_scope (id TEXT PRIMARY KEY) WITHOUT ROWID;
            DELETE FROM identity_scope;
            INSERT OR IGNORE INTO identity_scope
                SELECT alias.work_id FROM catalog_work_alias alias JOIN identity_keys keys ON keys.key = alias.work_key;

            INSERT OR IGNORE INTO canonical_chapter(work_key, source, volume, label, kind)
                SELECT alias.work_key, '', '', link.chapter, chapter_label_kind(link.chapter)
                FROM chapter_volume_link link JOIN catalog_work_alias alias ON alias.work_key = lower(link.root_id) || '/' || link.series_key
                WHERE alias.work_id IN (SELECT id FROM identity_scope)
                    AND NOT EXISTS (SELECT 1 FROM canonical_chapter c JOIN catalog_work_alias w ON w.work_key = c.work_key
                        WHERE w.work_id = alias.work_id AND c.source = '' AND c.volume = '' AND c.label = link.chapter);

            -- A verified absolute scheme establishes the logical chapter even in a volume-only library.
            INSERT OR IGNORE INTO canonical_chapter(work_key, source, volume, label, kind)
                SELECT work.first_key, '', '', member.value, 'chapter'
                FROM edition_volume_manifest manifest JOIN catalog_work_alias alias ON alias.work_key = manifest.work_key
                JOIN catalog_work work ON work.id = alias.work_id
                JOIN json_each(manifest.chapters) member
                WHERE manifest.absolute_numbering AND alias.work_id IN (SELECT id FROM identity_scope)
                    AND chapter_label_kind(member.value) = 'chapter'
                    AND NOT EXISTS (SELECT 1 FROM canonical_chapter c JOIN catalog_work_alias w ON w.work_key = c.work_key
                        WHERE w.work_id = alias.work_id AND c.source = '' AND c.volume = '' AND c.label = member.value);
            """;
        command.ExecuteNonQuery();
        RefreshChapterEquivalences(command);
    }

    private static void RefreshChapterEquivalences(SqliteCommand command)
    {
        // During an upgrade, earlier migrations may rebuild chapter identities before creating the provider map.
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE name = 'active_series_provider_chapter_volume');";
        var providerVolumeLinks = Convert.ToInt64(command.ExecuteScalar()) != 0 ? """
                UNION
                SELECT w.work_id, volume.volume, volume.chapter FROM active_series_provider_chapter_volume volume
                JOIN catalog_work_alias w ON w.work_key = volume.series_id
                WHERE w.work_id IN (SELECT id FROM identity_scope) AND NOT EXISTS (
                    SELECT 1 FROM manual_volume manual WHERE manual.work_id = w.work_id AND manual.label = volume.chapter)
            """ : "";
        command.CommandText = $$"""
            CREATE TEMP TABLE IF NOT EXISTS desired_chapter_mapping (
                source_id TEXT PRIMARY KEY, target_id TEXT NOT NULL, basis TEXT NOT NULL
            ) WITHOUT ROWID;
            DELETE FROM desired_chapter_mapping;
            WITH scoped AS MATERIALIZED (
                SELECT c.*, w.work_id, c.rowid AS sequence,
                    EXISTS(SELECT 1 FROM canonical_chapter_mapping m WHERE m.target_id = c.id) AS reviewed_target,
                    EXISTS(SELECT 1 FROM canonical_chapter_mapping m WHERE m.source_id = c.id) AS reviewed_source
                FROM catalog_work_alias w
                JOIN canonical_chapter c ON c.work_key = w.work_key
                WHERE w.work_id IN (SELECT id FROM identity_scope)
            ), aliases AS (
                SELECT *, FIRST_VALUE(id) OVER (
                    PARTITION BY work_id, source, volume, label ORDER BY reviewed_target DESC, reviewed_source DESC, sequence) AS anchor
                FROM scoped
            ), absolute AS MATERIALIZED (
                SELECT DISTINCT m.work_id, manifest.volume, member.value AS label FROM edition_volume_manifest manifest
                JOIN catalog_work_alias m ON m.work_key = manifest.work_key
                JOIN json_each(manifest.chapters) member
                WHERE manifest.absolute_numbering AND m.work_id IN (SELECT id FROM identity_scope)
            ), manual_volume AS (
                SELECT w.work_id, l.volume, l.chapter AS label FROM chapter_volume_link l
                JOIN catalog_work_alias w ON w.work_key = lower(l.root_id) || '/' || l.series_key
                WHERE w.work_id IN (SELECT id FROM identity_scope)
            ), reviewed_volume AS (
                SELECT work_id, volume, label FROM manual_volume
                {{providerVolumeLinks}}
            ), standalone AS (
                SELECT work_id, label, id FROM aliases
                WHERE source = '' AND volume = '' AND anchor = id
            ), automatic AS (
                SELECT ref.id, base.id AS target
                FROM aliases ref JOIN standalone base ON base.work_id = ref.work_id AND base.label = ref.label
                WHERE ref.volume <> '' AND NOT ref.reviewed_target AND (
                    (ref.source <> '' AND ref.kind = 'chapter' AND EXISTS (
                        SELECT 1 FROM edition_volume_manifest e WHERE e.work_key = ref.work_key AND e.edition = ref.source
                            AND e.volume = ref.volume AND e.absolute_numbering
                            AND EXISTS(SELECT 1 FROM json_each(e.chapters) WHERE value = ref.label)))
                    OR (ref.source = '' AND EXISTS (
                        SELECT 1 FROM reviewed_volume m WHERE m.work_id = ref.work_id AND m.volume = ref.volume AND m.label = ref.label
                            AND NOT EXISTS (SELECT 1 FROM reviewed_volume other WHERE other.work_id = m.work_id
                                AND other.label = m.label AND other.volume <> m.volume)))
                    OR (ref.source = '' AND ref.kind = 'chapter' AND EXISTS (
                        SELECT 1 FROM absolute m WHERE m.work_id = ref.work_id AND m.volume = ref.volume AND m.label = ref.label)
                        AND NOT EXISTS (SELECT 1 FROM scoped competing WHERE competing.work_id = ref.work_id AND competing.source = ''
                            AND competing.label = ref.label AND competing.volume <> '' AND competing.volume <> ref.volume)
                        AND NOT EXISTS (SELECT 1 FROM edition_volume_manifest e JOIN catalog_work_alias w ON w.work_key = e.work_key
                            JOIN edition_volume_release release ON release.manifest_id = e.id
                            JOIN canonical_legacy_coverage coverage ON coverage.content_id = release.content_id
                                AND coverage.work_key = ref.work_key AND coverage.volume = ref.volume AND coverage.chapter = ref.label
                            WHERE w.work_id = ref.work_id AND e.volume = ref.volume AND NOT e.absolute_numbering
                                AND EXISTS(SELECT 1 FROM json_each(e.chapters) WHERE value = ref.label)))
                )
            )
            INSERT INTO desired_chapter_mapping(source_id, target_id, basis)
                SELECT id, target, 'absolute numbering' FROM automatic
                UNION ALL
                SELECT a.id, COALESCE(automatic.target, a.anchor), 'legacy alias' FROM aliases a
                LEFT JOIN automatic ON automatic.id = a.anchor
                WHERE a.id <> a.anchor AND NOT a.reviewed_target AND a.id NOT IN (SELECT id FROM automatic);
            DELETE FROM chapter_automatic_mapping WHERE source_id IN (
                SELECT c.id FROM canonical_chapter c JOIN catalog_work_alias w ON w.work_key = c.work_key
                WHERE w.work_id IN (SELECT id FROM identity_scope))
                AND source_id NOT IN (SELECT source_id FROM desired_chapter_mapping);
            INSERT INTO chapter_automatic_mapping(source_id, target_id, basis)
                SELECT source_id, target_id, basis FROM desired_chapter_mapping WHERE 1
                ON CONFLICT(source_id) DO UPDATE SET target_id = excluded.target_id, basis = excluded.basis
                WHERE (chapter_automatic_mapping.target_id, chapter_automatic_mapping.basis) IS NOT (excluded.target_id, excluded.basis);
            """;
        command.ExecuteNonQuery();
    }

    private static void CarryRenamedWorkIdentities(SqliteCommand command)
    {
        // A whole group can follow one-to-one hash matches when every original file has moved.
        command.CommandText = """
            WITH previous AS MATERIALIZED (
                SELECT f.series_key, f.relative_path, content.sha256
                FROM library_file f JOIN library_content content ON content.id = f.content_id
                WHERE f.root_id = $id AND f.series_key IS NOT NULL
            ), discovered AS MATERIALIZED (
                SELECT s.series_key, s.relative_path, h.sha256 FROM scan_file s
                JOIN scan_hash h ON h.relative_path = s.relative_path
                WHERE s.series_key IS NOT NULL AND h.sha256 IS NOT NULL
            ), old_unique AS (
                SELECT sha256, MIN(series_key) AS series_key, MIN(relative_path) AS relative_path
                FROM previous GROUP BY sha256 HAVING COUNT(*) = 1
            ), new_unique AS (
                SELECT sha256, MIN(series_key) AS series_key, MIN(relative_path) AS relative_path
                FROM discovered GROUP BY sha256 HAVING COUNT(*) = 1
            ), moves AS (
                SELECT old.series_key AS old_key, new.series_key AS new_key, COUNT(*) AS matched
                FROM old_unique old JOIN new_unique new USING(sha256)
                WHERE old.series_key <> new.series_key AND old.relative_path <> new.relative_path
                    AND NOT EXISTS (SELECT 1 FROM scan_file still_here WHERE still_here.series_key = old.series_key)
                    AND NOT EXISTS (SELECT 1 FROM library_file prior WHERE prior.root_id = $id AND prior.series_key = new.series_key)
                GROUP BY old.series_key, new.series_key
            )
            INSERT OR IGNORE INTO catalog_work_alias(work_key, work_id)
            SELECT lower($id) || '/' || move.new_key, MIN(identity.work_id)
            FROM moves move JOIN catalog_work_alias identity ON identity.work_key = lower($id) || '/' || move.old_key
            WHERE move.matched = (SELECT COUNT(*) FROM library_file f WHERE f.root_id = $id AND f.series_key = move.old_key)
                AND move.matched = (SELECT COUNT(*) FROM scan_file f WHERE f.series_key = move.new_key)
            GROUP BY move.new_key HAVING COUNT(DISTINCT identity.work_id) = 1;
            """;
        command.ExecuteNonQuery();
    }
}
