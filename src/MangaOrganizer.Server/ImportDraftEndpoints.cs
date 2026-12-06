using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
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
        drafts.MapGet("", (Guid root, bool? providerReviews, LibraryStore store, IDataProtectionProvider protection) =>
        {
            var saved = store.ReadImportDrafts(root);
            if (providerReviews == true)
                foreach (var (series, entry) in saved.ToArray())
                    saved[series] = UpgradeReview(root, series, entry, store, protection);
            return Results.Ok(saved);
        });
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
    // Convert an older edited draft from its original server-observed snapshot, never a new
    // provider response. Older clients still receive the original draft format. The upgraded
    // representation is persisted when the owner next changes or saves the draft.
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static ImportSeriesDraft UpgradeReview(Guid root, string series, ImportSeriesDraft entry,
        LibraryStore store, IDataProtectionProvider protection)
    {
        if (SelectedProvider(entry.Draft) is not { } provider ||
            store.ReadImportProviderSnapshots(root, series, entry.Revision).GetValueOrDefault(provider) is not { } snapshot ||
            JsonNode.Parse(entry.Draft.GetRawText()) is not JsonObject draft ||
            draft["selected"] is not JsonValue selected || !selected.TryGetValue<string>(out var oldKey) || oldKey is null ||
            draft["drafts"] is not JsonObject choices || choices[oldKey] is not JsonObject choice ||
            choice["values"] is not JsonObject values || values["providerReview"] is not null) return entry;

        // Old explicitly edited drafts could target an existing Library work. Do not
        // silently convert that operation into a new association or overwrite that work.
        var current = store.ReadSeriesProviderLinks(root, series, published: false);
        if (store.ReadLinkedProviderMetadata(provider) is not null &&
            current?.Links.Any(link => link.Provider == "anilist" && link.Id == provider.ToString(System.Globalization.CultureInfo.InvariantCulture)) != true)
            return entry;

        var candidate = AniListCatalogProvider.ToCandidate(snapshot.Match) with
        { Origin = MetadataRefreshPlan.AniList(provider, snapshot.ObservedAt) };
        var document = MetadataCompositionEndpoints.CreateReview(root, series, [candidate], "single", false);
        var preview = MetadataCompositionEndpoints.Preview(document, "single", false, false);
        var token = MetadataCompositionEndpoints.Protector(protection).Protect(JsonSerializer.Serialize(document));
        if (token.Length > 256 * 1024) return entry;
        var identity = new MetadataCandidateRef(candidate.Provider, candidate.Id);
        var sourceKey = candidate.Provider + "/" + candidate.Id + "/single/false";
        if (sourceKey != oldKey && choices.ContainsKey(sourceKey)) return entry;
        var view = JsonSerializer.SerializeToNode(preview.Metadata, WebJson)!.AsObject();
        view["sourceKey"] = sourceKey;
        view["sourceLabel"] = MetadataProviderSettings.Providers.First(item => item.Id == candidate.Provider).Label;
        view["references"] = JsonSerializer.SerializeToNode(new[] { identity }, WebJson);
        view["providerLinks"] = JsonSerializer.SerializeToNode(preview.Links, WebJson);
        view["remoteCovers"] = JsonSerializer.SerializeToNode(preview.Covers, WebJson);
        view["coverSource"] = preview.CoverSource;
        choice["candidate"] = view;
        choice["providerReview"] = token;
        choice["reviewOrigins"] = JsonSerializer.SerializeToNode(document.Origins, WebJson);
        choice.Remove("suggestionRevision");
        values.Remove("providerId");
        values.Remove("useEditedFields");
        values["providerReview"] = token;
        if (choice["snapshot"] is JsonObject fields) fields["draftLink"] = view.DeepClone();

        UpgradeCover(draft);
        UpgradeCover(choice);
        UpgradeCover(values);
        var migrated = choice.DeepClone();
        choices.Remove(oldKey);
        choices[sourceKey] = migrated;
        draft["selected"] = sourceKey;
        return entry with { Draft = JsonSerializer.SerializeToElement(draft) };

        void UpgradeCover(JsonObject owner)
        {
            if (owner["cover"] is not JsonObject artwork || artwork["kind"] is not JsonValue kind ||
                !kind.TryGetValue<string>(out var type) || type != "anilist" ||
                artwork["providerId"] is not JsonValue id || !id.TryGetValue<int>(out var number) || number != provider) return;
            var remote = preview.Covers.FirstOrDefault(item => item.Provider == candidate.Provider && item.Id == candidate.Id);
            owner["cover"] = JsonSerializer.SerializeToNode(new
            {
                kind = "provider", sourceKey, source = candidate.Provider, id = candidate.Id, preview = remote,
            }, WebJson);
        }
    }

    // Only old numeric requests still use the original compatibility snapshot store.
    private static int? SelectedProvider(JsonElement draft)
    {
        if (!draft.TryGetProperty("selected", out var selected) || selected.ValueKind != JsonValueKind.String ||
            !draft.TryGetProperty("drafts", out var choices) || choices.ValueKind != JsonValueKind.Object ||
            !choices.TryGetProperty(selected.GetString()!, out var choice) || choice.ValueKind != JsonValueKind.Object ||
            !choice.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Object ||
            values.TryGetProperty("providerReview", out var review) && review.ValueKind == JsonValueKind.String ||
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
