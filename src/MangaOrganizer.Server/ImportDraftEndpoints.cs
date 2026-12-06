using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ImportSeriesDraft(string Revision, JsonElement Draft);
internal sealed record ImportDraftChange(long ImportRevision, string? Revision, JsonElement Draft);
internal sealed record ImportProviderSnapshot(MetadataMatch Match, DateTimeOffset ObservedAt);

internal static class ImportDraftEndpoints
{
    public static void MapImportDrafts(this RouteGroupBuilder library)
    {
        var drafts = library.MapGroup("/{root:guid}/import-drafts");
        drafts.MapGet("", (Guid root, LibraryStore store) => Results.Ok(store.ReadImportDrafts(root)));
        drafts.MapPut("/{series}", async (Guid root, string series, ImportDraftChange change, LibraryStore store,
            HttpContext context, IAntiforgery antiforgery, MetadataAgent agent, CancellationToken cancellationToken) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context) || !LibraryEndpoints.IsSeriesKey(series) ||
                change.Draft.ValueKind != JsonValueKind.Object) return Results.BadRequest();
            var key = series.ToLowerInvariant();
            if (SelectedProvider(change.Draft) is not null && !MetadataProviderSettings.IsEnabled(store, "anilist"))
                return Results.NotFound();
            var snapshots = store.ReadImportProviderSnapshots(root, key, change.Revision);
            if (SelectedProvider(change.Draft) is { } provider && !snapshots.ContainsKey(provider))
            {
                try
                {
                    if (await agent.Read(provider, cancellationToken) is not { } match || match.ProviderId != provider)
                        return Results.NotFound();
                    snapshots.Add(provider, new(match, DateTimeOffset.UtcNow));
                }
                catch (MetadataLookupException error)
                {
                    return Results.Json(new { message = error.Message }, statusCode: StatusCodes.Status502BadGateway);
                }
            }
            return store.SaveImportDraft(root, key, change, snapshots) is { } saved ? Results.Ok(saved) :
                Results.Conflict(new { message = "The Import draft or its files changed. Refresh Import and review it again." });
        }).WithMetadata(new RequestSizeLimitAttribute(2 * 1024 * 1024));
    }
    private static int? SelectedProvider(JsonElement draft)
    {
        if (!draft.TryGetProperty("selected", out var selected) || selected.ValueKind != JsonValueKind.String ||
            !draft.TryGetProperty("drafts", out var choices) || choices.ValueKind != JsonValueKind.Object ||
            !choices.TryGetProperty(selected.GetString()!, out var choice) || choice.ValueKind != JsonValueKind.Object ||
            !choice.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Object ||
            !values.TryGetProperty("providerId", out var id) || id.ValueKind != JsonValueKind.Number ||
            !id.TryGetInt32(out var provider) || provider <= 0) return null;
        return provider;
    }

}

internal sealed partial class LibraryStore
{
    public Dictionary<string, ImportSeriesDraft> ReadImportDrafts(Guid root)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.CommandText = """
            SELECT draft.series_key, draft.revision, draft.draft FROM import_series_draft draft
            JOIN library_folder folder ON folder.root_id = draft.root_id
            WHERE draft.root_id = $root AND folder.kind IN ('import', 'both')
                AND EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = draft.root_id AND f.series_key = draft.series_key);
            """;
        var drafts = new Dictionary<string, ImportSeriesDraft>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            drafts.Add(rows.GetString(0), new(rows.GetString(1), JsonSerializer.Deserialize<JsonElement>(rows.GetString(2))));
        return drafts;
    }

    public Dictionary<int, ImportProviderSnapshot> ReadImportProviderSnapshots(Guid root, string series, string? revision)
    {
        if (revision is null) return [];
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", series);
        command.Parameters.AddWithValue("$revision", revision);
        command.CommandText = """
            SELECT provider_snapshots FROM import_series_draft
            WHERE root_id = $root AND series_key = $series AND revision = $revision;
            """;
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<Dictionary<int, ImportProviderSnapshot>>(json) ?? [] : [];
    }

    public ImportSeriesDraft? SaveImportDraft(Guid root, string series, ImportDraftChange change,
        Dictionary<int, ImportProviderSnapshot> snapshots)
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
        command.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(snapshots));
        command.CommandText = """
            INSERT INTO import_series_draft(root_id, series_key, revision, draft, provider_snapshots)
            VALUES ($root, $series, $draftRevision, $draft, $sources)
            ON CONFLICT(root_id, series_key) DO UPDATE SET revision = excluded.revision, draft = excluded.draft,
                provider_snapshots = excluded.provider_snapshots;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        return new(revision, change.Draft);
    }

    private static bool MatchesDraftRevision(SqliteCommand command, string? revision)
    {
        if (revision is null) return true;
        command.CommandText = "SELECT revision FROM import_series_draft WHERE root_id = $root AND series_key = $series;";
        return command.ExecuteScalar() as string == revision;
    }

    private static void ClearImportDraft(SqliteCommand command)
    {
        command.CommandText = "DELETE FROM import_series_draft WHERE root_id = $root AND series_key = $series;";
        command.ExecuteNonQuery();
    }
}
