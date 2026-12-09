using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ChapterDeclaration(string? Volume, string? Chapter, bool Active = true, string? Revision = null);
internal sealed record ChapterDeclarationPreview(string Revision, string? WorkId, string? Volume, string Chapter,
    string? ReferenceId, string? CanonicalId, bool AlreadyDeclared, bool Active, string[] OtherScopes);

internal sealed partial class LibraryStore
{
    // Publication evidence is work-scoped; reading marks remain owner-scoped and
    // are never modified by activation or withdrawal of a declaration.
    private static string DeclaredChapterLabels => $$"""
        SELECT DISTINCT COALESCE(link.volume, ref.volume) AS volume, ref.label AS chapter
        FROM chapter_reference ref JOIN chapter_publication_declaration declaration ON declaration.reference_id = ref.id
        LEFT JOIN ({{VolumeLinks}}) link ON ref.volume = '' AND ref.source = '' AND ref.label = link.chapter
        WHERE declaration.active AND ref.work_key IN ({{GroupWorkKeys}})
        """;

    private sealed record DeclarationCandidate(string ReferenceId, string CanonicalId, string WorkKey, string Source,
        string Volume, string Resolution, bool Active, long Revision, bool TupleMatch);

    public ChapterDeclarationPreview? PreviewChapterDeclaration(Guid root, string series, string volume, string chapter,
        bool active, Guid owner)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if (!GroupExists(command, published: true) && !HasStoredSeriesMetadata(command)) return null;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$declaredVolume", volume);
        command.Parameters.AddWithValue("$declaredChapter", chapter);
        return ReadChapterDeclarationPreview(command, volume, chapter, active);
    }

    private static ChapterDeclarationPreview? ReadChapterDeclarationPreview(SqliteCommand command, string volume, string chapter, bool active)
    {
        command.CommandText = "WITH " + ChapterStateQueries + """
            SELECT ref.id, ref.canonical_id, ref.work_key, ref.source, ref.volume, ref.resolution,
                COALESCE(declaration.active, 0), COALESCE(declaration.revision, 0),
                EXISTS(SELECT 1 FROM chapter_tuples tuple WHERE tuple.volume = $declaredVolume
                    AND tuple.label = $declaredChapter AND tuple.canonical_id = ref.canonical_id)
            FROM chapter_refs ref LEFT JOIN chapter_publication_declaration declaration ON declaration.reference_id = ref.id
            WHERE ref.label = $declaredChapter
            ORDER BY ref.id;
            """;
        var candidates = new List<DeclarationCandidate>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) candidates.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
                rows.GetString(4), rows.GetString(5), rows.GetBoolean(6), rows.GetInt64(7), rows.GetBoolean(8)));

        var exact = candidates.Where(candidate => candidate.Volume == volume ||
            candidate.Volume.Length == 0 && candidate.TupleMatch).ToArray();
        // Do not silently collapse same-label references from reset numbering schemes.
        if (exact.Select(candidate => candidate.CanonicalId).Distinct(StringComparer.Ordinal).Count() > 1
            || exact.Length == 0 && volume.Length == 0 && candidates.Count > 0) return null;
        var reference = exact.OrderByDescending(candidate => candidate.Active)
            .ThenByDescending(candidate => candidate.ReferenceId == candidate.CanonicalId)
            .ThenBy(candidate => candidate.Source.Length > 0)
            .ThenByDescending(candidate => candidate.WorkKey == (string)command.Parameters["$work"].Value!)
            .ThenBy(candidate => candidate.ReferenceId, StringComparer.Ordinal).FirstOrDefault();
        if (!active && reference?.Active != true) return null;

        command.CommandText = "WITH covered AS (" + ScopedGroupCoverage(true) + "), verified AS (" + VerifiedChapterLabels + """
            )
            SELECT json_group_array(json_array(volume, chapter, content_id) ORDER BY volume, chapter, content_id)
            FROM (
                SELECT volume, chapter, content_id FROM covered WHERE chapter = $declaredChapter
                UNION SELECT volume, chapter, NULL FROM verified WHERE chapter = $declaredChapter
            );
            """;
        var evidence = (string)command.ExecuteScalar()!;
        var work = (string)command.Parameters["$work"].Value!;
        var workId = command.Parameters["$workId"].Value as string;
        var revision = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Work = work, WorkId = workId, Volume = volume, Chapter = chapter, Active = active, Candidates = candidates, Evidence = evidence,
        }))));
        return new(revision, workId, volume.Length == 0 ? null : volume, chapter, reference?.ReferenceId, reference?.CanonicalId,
            reference?.Active == true, active, candidates.Where(candidate => candidate.Volume != volume)
                .Select(candidate => candidate.Volume.Length == 0 ? "Work (no volume)" : "Volume " + candidate.Volume)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    public bool SaveChapterDeclaration(Guid root, string series, string volume, string chapter, bool active, string revision, Guid owner)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series, published: true);
        if ((!GroupExists(command, published: true) && !HasStoredSeriesMetadata(command)) || GroupHasActiveDeletion(command)) return false;
        AddWorkKey(command, root);
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$declaredVolume", volume);
        command.Parameters.AddWithValue("$declaredChapter", chapter);
        var preview = ReadChapterDeclarationPreview(command, volume, chapter, active);
        if (preview is null || preview.Revision != revision) return false;
        var id = preview.ReferenceId;
        if (id is null)
        {
            if (!active) return false;
            EnsureChapterReferences(database, command, "SELECT $declaredVolume AS volume, $declaredChapter AS chapter");
            command.CommandText = """
                SELECT id FROM canonical_chapter WHERE work_key = $work AND source = ''
                    AND volume = $declaredVolume AND label = $declaredChapter;
                """;
            id = command.ExecuteScalar() as string;
            if (id is null) return false;
        }
        command.Parameters.AddWithValue("$referenceId", id);
        command.Parameters.AddWithValue("$active", active);
        command.CommandText = """
            INSERT INTO chapter_publication_declaration(reference_id, declared_by, active, revision, updated_at)
                VALUES($referenceId, $owner, $active, 1, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
            ON CONFLICT(reference_id) DO UPDATE SET declared_by = excluded.declared_by, active = excluded.active,
                revision = chapter_publication_declaration.revision + 1, updated_at = excluded.updated_at
            WHERE chapter_publication_declaration.active <> excluded.active;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }
}
