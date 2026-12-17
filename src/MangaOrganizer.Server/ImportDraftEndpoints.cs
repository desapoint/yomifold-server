using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Net.Http.Headers;

namespace MangaOrganizer.Server;

internal sealed record ImportSeriesDraft(string Revision, JsonElement Draft);
internal sealed record ImportDraftChange(long ImportRevision, string? Revision, JsonElement Draft);

internal static class ImportDraftEndpoints
{
    public static void MapImportDrafts(this RouteGroupBuilder library)
    {
        var drafts = library.MapGroup("/{root:guid}/import-drafts");
        drafts.MapGet("", (Guid root, LibraryStore store, HttpContext context) =>
        {
            var (tag, entries) = store.ReadImportDrafts(root, context.Request.GetTypedHeaders().IfNoneMatch);
            context.Response.Headers.CacheControl = "private, no-cache";
            if (tag is not null) context.Response.GetTypedHeaders().ETag = tag;
            return entries is null ? Results.StatusCode(StatusCodes.Status304NotModified) : Results.Ok(entries);
        });
        drafts.MapPut("/{series}", async (Guid root, string series, ImportDraftChange change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(series) ||
                change.Draft.ValueKind != JsonValueKind.Object) return Results.BadRequest();
            if (change.Draft.TryGetProperty("drafts", out var choices) && choices.ValueKind == JsonValueKind.Object &&
                choices.EnumerateObject().Any(choice => choice.Value.ValueKind == JsonValueKind.Object &&
                    choice.Value.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Object &&
                    values.TryGetProperty("providerId", out var id) && id.ValueKind != JsonValueKind.Null))
                return Results.BadRequest(new { message = "Reload Import before saving this draft." });
            return store.SaveImportDraft(root, series.ToLowerInvariant(), change) is { } saved ? Results.Ok(saved) :
                Results.Conflict(new { message = "The Import draft or its files changed. Refresh Import and review it again." });
        }).WithMetadata(new RequestSizeLimitAttribute(2 * 1024 * 1024));
    }
}

internal sealed partial class LibraryStore
{
    public (EntityTagHeaderValue? Tag, Dictionary<string, ImportSeriesDraft>? Drafts) ReadImportDrafts(
        Guid root, IList<EntityTagHeaderValue> known)
    {
        using var database = OpenDatabase();
        using var snapshot = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = snapshot;
        command.Parameters.AddWithValue("$root", root);
        command.CommandText = """
            SELECT import_draft_revision FROM library_folder WHERE root_id = $root AND kind IN ('import', 'both');
            """;
        var revision = command.ExecuteScalar() as string ?? "outside";
        EntityTagHeaderValue? tag = new($"\"import-drafts-{revision}\"", isWeak: true);
        if (known.Any(item => item == EntityTagHeaderValue.Any || item.Compare(tag, useStrongComparison: false)))
            return (tag, null);

        command.CommandText = """
            SELECT draft.series_key, draft.revision, draft.draft, EXISTS (
                SELECT 1 FROM library_file f JOIN import_file_split split ON split.file_id = f.id AND split.content_id = f.content_id
                WHERE f.root_id = draft.root_id AND f.series_key = draft.series_key)
            FROM import_series_draft draft
            JOIN library_folder folder ON folder.root_id = draft.root_id
            WHERE draft.root_id = $root AND folder.kind IN ('import', 'both')
                AND EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = draft.root_id AND f.series_key = draft.series_key);
            """;
        var drafts = new Dictionary<string, ImportSeriesDraft>();
        var moved = new List<string>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                var series = rows.GetString(0);
                drafts.Add(series, new(rows.GetString(1), JsonSerializer.Deserialize<JsonElement>(rows.GetString(2))));
                if (rows.GetBoolean(3)) moved.Add(series);
            }
        snapshot.Commit();
        foreach (var series in moved)
        {
            if (RepairMovedImportDraft(database, root, series, drafts[series]) is not { } repaired) continue;
            drafts[series] = repaired;
            // Repair writes after the read snapshot. The next poll should obtain a fresh validator.
            tag = null;
        }
        return (tag, drafts);
    }

    public ImportSeriesDraft? SaveImportDraft(Guid root, string series, ImportDraftChange change)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series);
        if (!MatchesImportRevision(command, change.ImportRevision) || !GroupExists(command)) return null;
        command.CommandText = "SELECT revision FROM import_series_draft WHERE root_id = $root AND series_key = $series;";
        if (command.ExecuteScalar() as string != change.Revision) return null;
        var revision = Guid.NewGuid().ToString("N");
        command.Parameters.AddWithValue("$draftRevision", revision);
        command.Parameters.AddWithValue("$draft", change.Draft.GetRawText());
        command.CommandText = """
            INSERT INTO import_series_draft(root_id, series_key, revision, draft)
            VALUES ($root, $series, $draftRevision, $draft)
            ON CONFLICT(root_id, series_key) DO UPDATE SET revision = excluded.revision, draft = excluded.draft;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return new(revision, change.Draft);
    }

    private static bool MatchesDraftRevision(SqliteCommand command, string? revision)
    {
        // Omitted by older callers. An empty token explicitly expects no saved draft.
        if (revision is null) return true;
        return MatchesAttachmentDraftRevision(command, revision);
    }

    private static bool IsSavedDraftReview(SqliteCommand command, string? revision, string? providerReview)
    {
        if (revision is null || providerReview is null) return false;
        command.Parameters.AddWithValue("$reviewedDraftRevision", revision);
        command.Parameters.AddWithValue("$savedProviderReview", providerReview);
        command.CommandText = """
            SELECT 1 FROM import_series_draft draft
            JOIN json_each(draft.draft, '$.drafts') choice ON choice.type = 'object' AND choice.key = json_extract(draft.draft, '$.selected')
            WHERE draft.root_id = $root AND draft.series_key = $series AND draft.revision = $reviewedDraftRevision
              AND json_extract(choice.value, '$.values.providerReview') = $savedProviderReview;
            """;
        return command.ExecuteScalar() is not null;
    }

    private static void ClearImportDraft(SqliteCommand command)
    {
        command.CommandText = "DELETE FROM import_series_draft WHERE root_id = $root AND series_key = $series;";
        command.ExecuteNonQuery();
    }
}
