using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private static readonly JsonSerializerOptions DraftJson = new(JsonSerializerDefaults.Web);
    private sealed record LegacyDraftSnapshot(AniListMetadataMatch Match, DateTimeOffset ObservedAt);

    internal static void MigrateImportProviderDrafts(SqliteConnection database, SqliteCommand command)
    {
        command.CommandText = "SELECT instance_id FROM server_identity WHERE singleton = 1;";
        var instance = command.ExecuteScalar() as string;
        IDataProtector? protector = null;
        if (Guid.TryParse(instance, out var instanceId))
        {
            var keys = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(database.DataSource)!, "keys"));
            protector = MetadataCompositionEndpoints.Protector(DataProtectionProvider.Create(keys,
                setup => setup.SetApplicationName($"MangaOrganizer/{instanceId:D}")));
        }

        command.CommandText = """
            SELECT d.root_id, d.series_key, d.draft, d.provider_snapshots,
                (SELECT MIN(f.series_title) FROM library_file f WHERE f.root_id = d.root_id AND f.series_key = d.series_key)
            FROM import_series_draft d
            WHERE EXISTS (
                SELECT 1 FROM json_each(d.draft, '$.drafts') choice
                WHERE json_type(CASE WHEN choice.type = 'object' THEN choice.value END, '$.values.providerId') = 'integer'
                    OR json_type(CASE WHEN choice.type = 'object' THEN choice.value END, '$.candidate.providerId') = 'integer')
                OR json_extract(d.draft, '$.cover.kind') = 'anilist';
            """;
        var rowsToConvert = new List<(string Root, string Key, JsonObject Draft, string Snapshots, string Title)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                if (JsonNode.Parse(rows.GetString(2)) is JsonObject draft)
                    rowsToConvert.Add((rows.GetString(0), rows.GetString(1), draft, rows.GetString(3), ReadText(rows, 4) ?? ""));

        using var update = database.CreateCommand();
        update.Transaction = command.Transaction;
        update.CommandText = """
            UPDATE import_series_draft SET draft = $draft, revision = lower(hex(randomblob(16)))
            WHERE root_id = $root AND series_key = $key;
            """;
        var root = update.Parameters.Add("$root", SqliteType.Text);
        var key = update.Parameters.Add("$key", SqliteType.Text);
        var json = update.Parameters.Add("$draft", SqliteType.Text);
        foreach (var row in rowsToConvert)
        {
            var before = row.Draft.ToJsonString();
            var snapshots = ReadLegacyDraftSnapshots(row.Snapshots);
            if (row.Draft["drafts"] is JsonObject choices)
                foreach (var (oldKey, node) in choices.ToArray())
                {
                    if (node is not JsonObject choice) continue;
                    var values = choice["values"] as JsonObject;
                    var oldCandidate = choice["candidate"] as JsonObject;
                    var provider = ReadDraftNumber(values?["providerId"]) ?? ReadDraftNumber(oldCandidate?["providerId"]);
                    if (provider is not > 0 || ReadDraftString(choice["providerReview"]) is not null ||
                        ReadDraftNumber(values?["providerId"]) is null && oldCandidate?["references"] is JsonArray) continue;

                    var identity = new ProviderIdentity("anilist", provider.Value.ToString(CultureInfo.InvariantCulture));
                    var isSelected = ReadDraftString(row.Draft["selected"]) == oldKey;
                    var snapshot = snapshots.GetValueOrDefault(provider.Value);
                    var sourceKey = $"anilist/{identity.Id}/single/false";
                    var review = snapshot is { Match: { } match } && match.ProviderId == provider && protector is not null && !choices.ContainsKey(sourceKey) &&
                        Guid.TryParse(row.Root, out var rootId)
                        ? MetadataCompositionEndpoints.CreateReview(rootId, row.Key,
                            [AniListCatalogProvider.ToCandidate(match) with
                            { Origin = AniListCatalogProvider.Origin(provider.Value, snapshot.ObservedAt) }], "single", false) : null;
                    string? token = null;
                    if (review is not null)
                    {
                        using var work = GroupCommand(database, command.Transaction!, review.Root, row.Key);
                        if (CanWriteReviewedProviderLinks(work, review.Links))
                            token = protector!.Protect(JsonSerializer.Serialize(review));
                    }
                    values ??= new JsonObject();
                    if (choice["values"] is not JsonObject) choice["values"] = values;
                    values.Remove("providerId");
                    values.Remove("useEditedFields");
                    values.Remove("suggestionRevision");
                    choice.Remove("suggestionRevision");

                    if (review is not null && token is { Length: <= 256 * 1024 })
                    {
                        var preview = MetadataCompositionEndpoints.Preview(review, "single", false, false);
                        var candidate = JsonSerializer.SerializeToNode(preview.Metadata, DraftJson)!.AsObject();
                        candidate["sourceKey"] = sourceKey;
                        candidate["sourceLabel"] = "AniList";
                        candidate["references"] = JsonSerializer.SerializeToNode(new[] { identity }, DraftJson);
                        candidate["providerLinks"] = JsonSerializer.SerializeToNode(preview.Links, DraftJson);
                        candidate["remoteCovers"] = JsonSerializer.SerializeToNode(preview.Covers, DraftJson);
                        candidate["coverSource"] = preview.CoverSource;
                        choice["candidate"] = candidate;
                        choice["providerReview"] = token;
                        choice["reviewOrigins"] = JsonSerializer.SerializeToNode(review.Origins, DraftJson);
                        values["providerReview"] = token;
                        CompleteDraftValues(values, candidate, row.Title);
                        if (choice["snapshot"] is JsonObject editor) editor["draftLink"] = candidate.DeepClone();

                        var cover = preview.Covers.FirstOrDefault(item => item.Provider == identity.Provider && item.Id == identity.Id);
                        if (cover is not null)
                        {
                            var replacement = JsonSerializer.SerializeToNode(new
                            {
                                kind = "provider", sourceKey, source = identity.Provider, id = identity.Id, preview = cover,
                            }, DraftJson);
                            foreach (var owner in isSelected ? new[] { row.Draft, choice, values } : new[] { choice, values })
                                if (IsLegacyDraftCover(owner, provider.Value)) owner["cover"] = replacement?.DeepClone();
                        }

                        choices.Remove(oldKey);
                        choices[sourceKey] = choice;
                        if (isSelected) row.Draft["selected"] = sourceKey;
                    }
                    else
                    {
                        CompleteDraftValues(values, oldCandidate, row.Title);
                        choice.Remove("candidate");
                        choice["pendingProvider"] = JsonSerializer.SerializeToNode(identity, DraftJson);
                        values.Remove("useProviderTags");
                        if (choice["snapshot"] is JsonObject editor)
                        {
                            editor.Remove("draftLink");
                            if (ReadDraftString(editor["tagMode"]) == "provider") editor["tagMode"] = "manual";
                        }
                        var pendingKey = $"pending/{identity.Provider}/{identity.Id}";
                        if (!choices.ContainsKey(pendingKey))
                        {
                            choices.Remove(oldKey);
                            choices[pendingKey] = choice;
                            if (isSelected) row.Draft["selected"] = pendingKey;
                        }
                    }
                    foreach (var owner in new[] { choice, values })
                        if (IsLegacyDraftCover(owner)) owner.Remove("cover");
                }
            if (IsLegacyDraftCover(row.Draft)) row.Draft.Remove("cover");
            var migrated = row.Draft.ToJsonString();
            if (before == migrated) continue;
            root.Value = row.Root;
            key.Value = row.Key;
            json.Value = migrated;
            update.ExecuteNonQuery();
        }

        command.CommandText = "ALTER TABLE import_series_draft DROP COLUMN provider_snapshots;";
        command.ExecuteNonQuery();
    }

    private static Dictionary<int, LegacyDraftSnapshot> ReadLegacyDraftSnapshots(string snapshots)
    {
        try { return JsonSerializer.Deserialize<Dictionary<int, LegacyDraftSnapshot>>(snapshots) ?? []; }
        catch (JsonException) { return []; }
    }

    private static void CompleteDraftValues(JsonObject values, JsonObject? candidate, string title)
    {
        foreach (var field in new[] { "kind", "alternateTitles", "summary", "summaryMarkup", "status", "totalChapters", "totalVolumes" })
            if (!values.ContainsKey(field) && candidate?[field] is { } value) values[field] = value.DeepClone();
        if (string.IsNullOrWhiteSpace(ReadDraftString(values["title"])))
            values["title"] = ReadDraftString(candidate?["title"]) ?? title;
    }

    private static bool IsLegacyDraftCover(JsonObject owner, int? provider = null) =>
        owner["cover"] is JsonObject cover && ReadDraftString(cover["kind"]) == "anilist" &&
        (provider is null || ReadDraftNumber(cover["providerId"]) == provider);

    private static string? ReadDraftString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? ReadDraftNumber(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
