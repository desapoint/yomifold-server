using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static string? ApplyIntakeGroup(SqliteConnection database, SqliteTransaction transaction, Guid root,
        IntakeGroupPlan group, IntakeFileSnapshot[] files, string? targetMetadata, bool apply, out IntakeNumberingRow[] numbering,
        bool previewNumbering = false)
    {
        numbering = [];
        var groupKey = group.Target ?? SeriesSuggestions.Key("manual/" + Guid.NewGuid().ToString("N"), null);
        using var command = GroupCommand(database, transaction, root, groupKey);
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (targetMetadata != command.ExecuteScalar() as string)
            return "The destination series association changed. Review the destination again.";
        if (group.LibraryWorkId is { } libraryWork)
        {
            if (!group.Confirm || !IsPublishedAssociationWork(database, transaction, libraryWork))
                return "The chosen Library work is no longer available. Refresh and review the destination.";
            targetMetadata = libraryWork;
        }
        if (files.Any(file => file.MetadataId is not null && file.MetadataId != targetMetadata ||
            file.SeriesKey != groupKey && file.BindingId is not null))
            return "The selection includes a different saved association. Correct that association in Tools before grouping these entries.";

        SeriesMetadata? existing;
        if (group.LibraryWorkId is { } destination)
        {
            command.Parameters.AddWithValue("$destination", destination);
            existing = ReadMetadataById(command, "$destination");
            if (existing is null) return "The selected Library metadata no longer exists. Refresh the destination.";
        }
        else existing = group.Target is null ? null : ReadMetadata(command);
        var groupTitle = existing?.Title ?? group.Title;
        if (group.PendingMatch is { } pending)
        {
            if (existing is not null || pending.Reference is not { } reference ||
                !ReadMetadataProviderConfiguration(database, transaction).Providers.Any(
                    preference => preference.Id == reference.Provider && preference.AllowsManual) ||
                !HasCachedSuggestion(command, pending.Revision, reference))
                return "The selected metadata suggestion changed. Refresh the inventory and select a match again.";
            command.CommandText = "SELECT MIN(series_title) FROM library_file WHERE root_id = $root AND series_key = $series;";
            if (command.ExecuteScalar() is not string pendingTitle)
                return "The chosen series changed. Refresh the inventory and try again.";
            groupTitle = pendingTitle;
        }
        else if (group.Target is not null && existing is null)
        {
            return "The chosen series has no saved metadata. Refresh the inventory and try again.";
        }

        var byFile = files.ToDictionary(file => file.FileId, StringComparer.Ordinal);
        if (previewNumbering || group.Numbering is { Length: > 0 })
            numbering = ReadIntakeNumbering(database, transaction, root, groupTitle, files.Select(file => file.FileId).ToArray());
        if (group.Numbering is { Length: > 0 } edits)
        {
            var revisions = numbering.ToDictionary(row => row.FileId, row => row.Revision, StringComparer.Ordinal);
            if (edits.Any(edit => revisions.GetValueOrDefault(edit.FileId) != edit.Revision) ||
                edits.Select(edit => byFile[edit.FileId].ContentId).Distinct(StringComparer.Ordinal).Count() != edits.Length)
                return "The files or their numbering changed. Review the chapter and volume assignments again.";
        }
        if (!apply) return null;

        if (group.Numbering is null)
            database.CreateFunction<string, string, string?>("selected_title_chapter", SeriesSuggestions.ChapterForSelectedTitle, isDeterministic: true);
        command.Parameters.AddWithValue("$groupTitle", groupTitle);
        command.Parameters.AddWithValue("$files", JsonSerializer.Serialize(files.Select(file => file.FileId)));
        command.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(files.Select(file => file.SeriesKey).Distinct()));
        var chapterHint = group.Numbering is null
            ? ", chapter_hint = COALESCE(chapter_hint, CASE WHEN volume_hint IS NULL THEN selected_title_chapter(relative_path, $groupTitle) END)"
            : "";
        command.CommandText = $$"""
            INSERT INTO import_file_split(file_id, content_id)
            SELECT f.id, f.content_id FROM library_file f
            WHERE f.root_id = $root AND f.series_key <> $series AND f.id IN (SELECT value FROM json_each($files))
            ON CONFLICT(file_id) DO UPDATE SET content_id = excluded.content_id;
            UPDATE library_file SET series_key = $series, series_title = $groupTitle{{chapterHint}}
            WHERE root_id = $root AND series_key <> $series AND id IN (SELECT value FROM json_each($files));
            DELETE FROM library_series_cover AS cover WHERE root_id = $root AND series_key <> $series
                AND series_key IN (SELECT value FROM json_each($sources))
                AND NOT EXISTS(SELECT 1 FROM library_file f WHERE f.root_id = cover.root_id AND f.series_key = cover.series_key
                    AND (cover.archive_entry IS NULL OR cover.relative_path = f.relative_path));
            """;
        command.ExecuteNonQuery();
        if (group.Numbering is { Length: > 0 } chosen) WriteIntakeNumbering(database, transaction, root, chosen, byFile);
        foreach (var source in files.Select(file => file.SeriesKey).Append(groupKey).Distinct())
            RefreshManagedArchiveCover(database, transaction, root, source);

        if (group.Confirm)
        {
            command.Parameters.AddWithValue("$reviewFiles", JsonSerializer.Serialize(files.Select(file =>
                new SeriesFileReview(file.FileId, file.ContentId!))));
            if (existing is null)
                WriteMetadata(command, new(groupTitle, group.Kind, null, null, null, null, null, null, group.Tags), scoped: true);
            else
            {
                // Preserve the same file-only attachment contract as individual and bulk confirmation.
                AttachExistingWork(command, root, targetMetadata!, bindGroup: group.LibraryWorkId is not null,
                    scoped: true, clearDraft: false);
                return null;
            }
        }
        else if (group.Target is null)
        {
            command.CommandText = """
                INSERT INTO metadata_suggestion(series_key, title, revision, queued, requested_at)
                VALUES ($series, $groupTitle, lower(hex(randomblob(16))), 1, unixepoch())
                ON CONFLICT(series_key) DO NOTHING;
                """;
            command.ExecuteNonQuery();
        }

        if (group.Confirm)
        {
            PublishImportDecisions(command);
            ClearImportDraft(command);
        }
        else
        {
            // An explicit target keeps its existing draft. Carry a unique source draft into a newly named group.
            command.CommandText = """
                UPDATE import_series_draft SET series_key = $series, revision = lower(hex(randomblob(16)))
                WHERE root_id = $root AND series_key IN (SELECT value FROM json_each($sources))
                    AND NOT EXISTS (SELECT 1 FROM import_series_draft destination
                        WHERE destination.root_id = $root AND destination.series_key = $series)
                    AND 1 = (SELECT COUNT(*) FROM import_series_draft source WHERE source.root_id = $root
                        AND source.series_key IN (SELECT value FROM json_each($sources)))
                    AND NOT EXISTS (SELECT 1 FROM library_file remaining WHERE remaining.root_id = $root
                        AND remaining.series_key = import_series_draft.series_key);
                """;
            command.ExecuteNonQuery();
        }
        if (existing is not null) RecordGroupAdditions(command);
        AddWorkKey(command, root);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        return null;
    }
}
