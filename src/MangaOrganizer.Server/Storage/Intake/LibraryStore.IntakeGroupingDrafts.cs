using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private string? PlanGroupedDraft(SqliteCommand command, Guid root, string destination, IntakeGroupingDraftChoice? choice,
        IntakeFileSnapshot[] files, out string? draft)
    {
        draft = null;
        command.CommandText = """
            SELECT series_key, revision, draft FROM import_series_draft
            WHERE root_id = $root AND series_key IN (SELECT value FROM json_each($sources));
            """;
        var sources = new List<(string Key, string Revision, string Draft)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) sources.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2)));
        if (sources.Count == 0 && choice is null) return null;
        if (sources.Count > 1 && choice is null) return "Choose which metadata draft to keep for the grouped files.";
        var source = choice is null ? sources[0] : sources.Find(item => item.Key == choice.SeriesKey && item.Revision == choice.Revision);
        if (source.Key is null) return "The selected metadata draft changed. Refresh Import and choose the draft again.";
        if (JsonNode.Parse(source.Draft) is not JsonObject document ||
            !RebindGroupingDraft(document, root, destination, (key, _) => key == source.Key,
                files.Select(file => new SeriesFileReview(file.FileId, file.ContentId!)).ToArray(), out _))
            return "The selected metadata draft needs a new provider review before grouping. Open the draft and review its sources again.";
        draft = document.ToJsonString();
        return null;
    }

    private static void WriteGroupedDraft(SqliteCommand command, string draft)
    {
        command.Parameters.AddWithValue("$groupDraft", draft);
        command.CommandText = """
            INSERT INTO import_series_draft(root_id, series_key, revision, draft)
            VALUES ($root, $series, lower(hex(randomblob(16))), $groupDraft)
            ON CONFLICT(root_id, series_key) DO UPDATE SET revision = excluded.revision, draft = excluded.draft;
            """;
        command.ExecuteNonQuery();
    }

    private bool RebindGroupingDraft(JsonObject draft, Guid root, string destination, Func<string, JsonObject, bool> mayMove,
        SeriesFileReview[] files, out bool movedReview)
    {
        movedReview = false;
        if (draft["drafts"] is not JsonObject choices) return true;
        var tokens = new Dictionary<string, (MetadataReviewDocument Document, string? Updated)>(StringComparer.Ordinal);
        foreach (var choice in choices.Select(pair => pair.Value).OfType<JsonObject>())
        {
            var moved = false;
            foreach (var (node, replace) in GroupingDraftReviewReferences(choice))
            {
                if (node is null) continue;
                if (DraftText(node) is not { Length: <= 256 * 1024 } token || importReviewProtector is null) return false;
                try
                {
                    if (!tokens.TryGetValue(token, out var stored))
                    {
                        var decoded = JsonSerializer.Deserialize<MetadataReviewDocument>(importReviewProtector.Unprotect(token));
                        if (decoded is null || decoded.Root != root || !LibraryEndpoints.IsSeriesKey(decoded.Key)) return false;
                        stored = (decoded, null);
                        tokens[token] = stored;
                    }
                    if (stored.Document.Key == destination) continue;
                    if (!mayMove(stored.Document.Key, choice)) return false;
                    var updated = stored.Updated ?? importReviewProtector.Protect(JsonSerializer.Serialize(stored.Document with
                    {
                        Key = destination, SuggestionRevision = null, SuggestionProviders = null,
                    }));
                    if (updated.Length > 256 * 1024) return false;
                    tokens[token] = (stored.Document, updated);
                    replace(updated);
                    moved = true;
                }
                catch (Exception error) when (error is CryptographicException or JsonException) { return false; }
            }
            if (moved)
            {
                // A carried review records an explicit selection, independent of the old lookup queue.
                (choice["candidate"] as JsonObject)?.Remove("cachedSuggestion");
                if (choice["snapshot"] is JsonObject snapshot)
                    (snapshot["draftLink"] as JsonObject)?.Remove("cachedSuggestion");
                (choice["values"] as JsonObject)?.Remove("confirmSuggestion");
                movedReview = true;
            }
            choice["reviewFiles"] = JsonSerializer.SerializeToNode(files, DraftJson);
        }
        return true;
    }

    private static IEnumerable<(JsonNode? Value, Action<string> Replace)> GroupingDraftReviewReferences(JsonObject choice)
    {
        yield return (choice["providerReview"], value => choice["providerReview"] = value);
        foreach (var owner in new[] { choice["values"], choice["snapshot"] }.OfType<JsonObject>())
        {
            yield return (owner["providerReview"], value => owner["providerReview"] = value);
            yield return (owner["coverReview"], value => owner["coverReview"] = value);
            var links = owner["providerLinks"] as JsonArray ?? owner["linkEdits"] as JsonArray;
            if (links is not null)
                foreach (var link in links.OfType<JsonObject>()) yield return (link["review"], value => link["review"] = value);
            if (owner["fieldReviews"] is JsonObject fields)
                foreach (var field in fields.Select(item => item.Value).OfType<JsonArray>())
                    for (var index = 0; index < field.Count; index++)
                    {
                        var slot = index;
                        yield return (field[slot], value => field[slot] = value);
                    }
        }
    }

    private ImportSeriesDraft? RepairMovedImportDraft(SqliteConnection database, Guid root, string series, ImportSeriesDraft original)
    {
        if (importReviewProtector is null || JsonNode.Parse(original.Draft.GetRawText()) is not JsonObject draft ||
            draft["drafts"] is not JsonObject choices) return null;
        using var command = database.CreateCommand();
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$series", series);
        command.CommandText = """
            SELECT f.id, f.content_id, EXISTS(SELECT 1 FROM import_file_split split
                WHERE split.file_id = f.id AND split.content_id = f.content_id)
            FROM library_file f WHERE f.root_id = $root AND f.series_key = $series ORDER BY f.id;
            """;
        var files = new List<SeriesFileReview>();
        var moved = new HashSet<SeriesFileReview>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                if (ReadText(rows, 1) is not { } content) return null;
                var file = new SeriesFileReview(rows.GetString(0), content);
                files.Add(file);
                if (rows.GetBoolean(2)) moved.Add(file);
            }
        if (moved.Count == 0 || !choices.Any(item => item.Value is JsonObject choice &&
            choice["reviewFiles"] is JsonArray previous && previous.Count < files.Count)) return null;

        command.Parameters.AddWithValue("$previous", "");
        command.CommandText = "SELECT NOT EXISTS(SELECT 1 FROM library_file WHERE root_id = $root AND series_key = $previous);";
        bool WasMoved(string source, JsonObject choice)
        {
            command.Parameters["$previous"].Value = source;
            return choice["reviewFiles"] is JsonArray list &&
                list.Deserialize<SeriesFileReview[]>(DraftJson) is { Length: > 0 } oldFiles &&
                oldFiles.Length < files.Count && oldFiles.All(moved.Contains) && Convert.ToInt64(command.ExecuteScalar()) == 1;
        }

        if (!RebindGroupingDraft(draft, root, series, WasMoved, files.ToArray(), out var repaired) || !repaired) return null;
        var document = JsonSerializer.SerializeToElement(draft);
        command.Parameters.AddWithValue("$before", original.Revision);
        command.Parameters.AddWithValue("$after", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$draft", document.GetRawText());
        command.Parameters.AddWithValue("$reviewFiles", JsonSerializer.Serialize(files));
        command.Parameters.AddWithValue("$count", files.Count);
        command.CommandText = """
            UPDATE import_series_draft SET revision = $after, draft = $draft
            WHERE root_id = $root AND series_key = $series AND revision = $before
                AND (SELECT COUNT(*) FROM library_file f WHERE f.root_id = $root AND f.series_key = $series) = $count
                AND (SELECT COUNT(*) FROM (
            """ + ReviewedFiles + """
                )) = $count
            RETURNING revision;
            """;
        return command.ExecuteScalar() is string revision ? new(revision, document) : null;
    }

    private static string? DraftText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
