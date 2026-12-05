using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record AlternativeDecision(string Reason, string? Note, bool Current);
internal sealed record AlternativeReview(string Revision, AlternativeDecision? Decision);

internal sealed partial class LibraryStore
{
    private const string AlternativeWork = """
        COALESCE(
            (SELECT link.metadata_id FROM content_metadata link JOIN series_metadata metadata ON metadata.id = link.metadata_id
                WHERE link.content_id = f.content_id AND (metadata.series_key = f.series_key OR EXISTS (
                    SELECT 1 FROM series_metadata_binding binding WHERE binding.root_id = f.root_id
                        AND binding.series_key = f.series_key AND binding.metadata_id = metadata.id))),
            lower(f.root_id) || '/' || f.series_key)
        """;
    private const string AlternativeEvidence = """
        json_array(f.volume_hint, f.chapter_hint,
            COALESCE((SELECT tags ->> '$.Revision' FROM import_release_draft WHERE file_id = f.id AND content_id = f.content_id),
                (SELECT revision FROM release_tag WHERE content_id = f.content_id)), (
                SELECT json_group_array(json_array(volume, chapter) ORDER BY volume, chapter)
                FROM chapter_labels WHERE id = f.id))
        """;
    private const string AlternativeScope = "(a.work_key = (" + AlternativeWork + ") OR EXISTS (" +
        "SELECT 1 FROM series_identity_alias alias WHERE alias.previous_id = a.work_key AND alias.series_id = (" + AlternativeWork + ")))";

    public AlternativeReview? ReadReleaseAlternative(Guid root, string fileId)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = AlternativeCommand(database, transaction, root, fileId);
        return ReadAlternative(command)?.Review;
    }

    public bool SaveReleaseAlternative(Guid root, string fileId, string revision, string? reason, string? note)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = AlternativeCommand(database, transaction, root, fileId);
        var current = ReadAlternative(command);
        if (current is null || current.Review.Revision != revision) return false;
        command.Parameters.AddWithValue("$work", current.Work);
        command.Parameters.AddWithValue("$content", current.Content);
        if (reason is null)
        {
            command.Parameters.AddWithValue("$storedWork", (object?)current.StoredWork ?? DBNull.Value);
            command.CommandText = "DELETE FROM release_alternative WHERE work_key IN ($work, $storedWork) AND content_id = $content;";
        }
        else
        {
            command.Parameters.AddWithValue("$evidence", current.Evidence);
            command.Parameters.AddWithValue("$reason", reason);
            command.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow);
            command.CommandText = """
                INSERT INTO release_alternative(work_key, content_id, evidence, reason, note, updated_at)
                VALUES($work, $content, $evidence, $reason, $note, $now)
                ON CONFLICT(work_key, content_id) DO UPDATE SET evidence = excluded.evidence, reason = excluded.reason,
                    note = excluded.note, updated_at = excluded.updated_at;
                """;
        }
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    private sealed record AlternativeSnapshot(string Work, string Content, string Evidence, string? StoredWork, AlternativeReview Review);

    private static AlternativeSnapshot? ReadAlternative(SqliteCommand command)
    {
        command.CommandText = ScopedDuplicateCoverage + """
            , snapshot AS (
                SELECT f.content_id, (
            """ + AlternativeWork + ") AS work, " + AlternativeEvidence + """
                 AS evidence FROM scoped f WHERE f.id = $file)
            SELECT s.work, s.content_id, s.evidence, a.work_key, a.reason, a.note, a.evidence,
                duplicate_review_digest(json_array(s.work, s.content_id, s.evidence, a.updated_at))
            FROM snapshot s LEFT JOIN release_alternative a ON a.content_id = s.content_id AND (a.work_key = s.work OR EXISTS (
                SELECT 1 FROM series_identity_alias alias WHERE alias.previous_id = a.work_key AND alias.series_id = s.work))
            ORDER BY (a.work_key = s.work) DESC, a.updated_at DESC LIMIT 1;
            """;
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var evidence = rows.GetString(2);
        var decision = rows.IsDBNull(4) ? null : new AlternativeDecision(rows.GetString(4), ReadText(rows, 5), rows.GetString(6) == evidence);
        return new(rows.GetString(0), rows.GetString(1), evidence, ReadText(rows, 3), new(rows.GetString(7), decision));
    }

    private static SqliteCommand AlternativeCommand(SqliteConnection database, SqliteTransaction transaction, Guid root, string fileId)
    {
        RegisterReviewFingerprint(database);
        var command = DuplicateQueueCommand(database, transaction, root, null, null, 0, 1);
        command.Parameters["$scopedFile"].Value = fileId;
        command.Parameters.AddWithValue("$file", fileId);
        return command;
    }
}
