using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record MetadataProposal(MetadataMatch? Match, string? MatchingTitle, DateTimeOffset? FetchedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CatalogMetadataMatch? RankedMatch = null);
internal sealed record MetadataQueueProposal(SeriesMetadata Match, string? MatchingTitle);
internal sealed record MetadataQueueItem(Guid RootId, string SeriesKey, string Title, bool HasCover, bool Queued, string? Revision,
    IReadOnlyList<MetadataQueueProposal>? Candidates, string? Message, bool ConflictingMetadata, bool PagePriority, IReadOnlyList<SeriesFileReview> ReviewFiles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetadataCandidateGroup[]? MetadataSuggestions = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LookupTitle => DoujinFilename.LookupOverride(Title);
}
internal sealed record MetadataWork(string SeriesKey, string Title, string Revision, bool RequestedByOwner);
internal sealed record MetadataQueueLocation(Guid RootId, string SeriesKey, bool AlreadyQueued = false);

internal sealed partial class LibraryStore
{
    private static string UnresolvedSeries => """
        SELECT f.root_id, f.series_key, MIN(f.series_title) AS title,
            COUNT(DISTINCT cm.metadata_id) > 1 OR MAX(cm.metadata_id IS NOT NULL AND linked.id IS NULL) AS conflict
        FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
        LEFT JOIN series_metadata_binding binding ON binding.root_id = f.root_id AND binding.series_key = f.series_key
        LEFT JOIN content_metadata cm ON cm.content_id = f.content_id
        LEFT JOIN series_metadata linked ON linked.id = cm.metadata_id AND
        """ + " " + LinkedSeriesScope("f", "linked") + """

        WHERE ($queueRoot IS NULL OR f.root_id = $queueRoot) AND ($queueSeries IS NULL OR f.series_key = $queueSeries)
        GROUP BY f.root_id, f.series_key
        HAVING MIN(f.series_title) IS NOT NULL AND COUNT(f.content_id) > 0
            AND MAX(binding.metadata_id) IS NULL
            AND (COUNT(DISTINCT linked.id) <> 1 OR MAX(cm.metadata_id IS NOT NULL AND linked.id IS NULL))
        """;

    private static void QueueArrivingSeries(SqliteCommand command)
    {
        command.Connection!.CreateFunction<string, string>("metadata_lookup_title",
            title => DoujinFilename.LookupOverride(title) ?? title, isDeterministic: true);
        command.CommandText = """
            INSERT INTO metadata_suggestion(series_key, title, revision, queued, requested_at)
            SELECT s.series_key, metadata_lookup_title(MIN(s.series_title)), lower(hex(randomblob(16))), 1, unixepoch()
            FROM scan_file s JOIN scan_hash h ON h.relative_path = s.relative_path
            LEFT JOIN metadata_suggestion previous ON previous.series_key = s.series_key
            LEFT JOIN library_content content ON content.sha256 = h.sha256
            LEFT JOIN content_metadata cm ON cm.content_id = content.id
            WHERE s.series_title IS NOT NULL AND h.sha256 IS NOT NULL
                AND (NOT EXISTS (SELECT 1 FROM library_file old WHERE old.root_id = $id AND old.series_key = s.series_key
                    AND old.content_id IS NOT NULL) OR previous.title <> metadata_lookup_title(previous.title)
                    OR EXISTS (
                        SELECT 1 FROM json_each(previous.candidates) proposal
                        WHERE json_type(proposal.value, '$.Match.ProviderDetails.CoverIntermediateUrl') IS NULL
                            AND json_type(proposal.value, '$.Match.ProviderDetails.CoverUrl') = 'text'
                    ))
                AND NOT EXISTS (SELECT 1 FROM series_metadata_binding binding WHERE binding.root_id = $id AND binding.series_key = s.series_key)
            GROUP BY s.series_key
            HAVING COUNT(DISTINCT cm.metadata_id) = 0
            ON CONFLICT(series_key) DO UPDATE SET title = excluded.title, revision = excluded.revision, queued = 1,
                requested_at = excluded.requested_at, retry_at = NULL, message = NULL, candidates = NULL
            WHERE metadata_suggestion.queued = 0 AND (
                (COALESCE(metadata_suggestion.candidates, '[]') = '[]' AND metadata_suggestion.title <> excluded.title
                    AND metadata_lookup_title(metadata_suggestion.title) = excluded.title)
                OR EXISTS (
                    SELECT 1 FROM json_each(metadata_suggestion.candidates) proposal
                    WHERE json_type(proposal.value, '$.Match.ProviderDetails.CoverIntermediateUrl') IS NULL
                        AND json_type(proposal.value, '$.Match.ProviderDetails.CoverUrl') = 'text'
                )
            )
            RETURNING series_key;
            """;
        var queued = new List<string>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read()) queued.Add(rows.GetString(0));
        }
        command.CommandText = """
            DELETE FROM library_scan_metadata WHERE root_id = $id;
            INSERT INTO library_scan_metadata(root_id, series_key) SELECT $id, value FROM json_each($lookupKeys);
            """;
        command.Parameters.AddWithValue("$lookupKeys", JsonSerializer.Serialize(queued));
        command.ExecuteNonQuery();
    }

    public CatalogPage<MetadataQueueItem> ReadMetadataQueue(Guid? root, string search, int offset, int limit)
    {
        var preferences = ReadMetadataProviderPreferences();
        var showAniListSuggestions = preferences.Any(preference => preference.Id == "anilist" && preference.AllowsManual);
        using var database = OpenDatabase();
        RegisterTitleSearch(database);
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$queueRoot", (object?)root ?? DBNull.Value);
        command.Parameters.AddWithValue("$queueSeries", DBNull.Value);
        command.Parameters.AddWithValue("$search", search);
        command.Parameters.AddWithValue("$offset", offset);
        command.Parameters.AddWithValue("$limit", limit);
        var filtered = "WITH unresolved AS (" + UnresolvedSeries + "), filtered AS (SELECT * FROM unresolved WHERE $search = '' OR title_contains(title, $search)) ";
        command.CommandText = filtered + "SELECT COUNT(*) FROM filtered;";
        var total = (long)command.ExecuteScalar()!;
        command.CommandText = filtered + """
            SELECT f.root_id, f.series_key, f.title,
                EXISTS(SELECT 1 FROM library_series_cover c WHERE c.root_id = f.root_id AND c.series_key = f.series_key),
                COALESCE(s.queued, 0), s.revision, s.candidates, s.message, f.conflict, COALESCE(s.priority, 0),
                (SELECT json_group_array(json_object('FileId', peer.id, 'ContentId', peer.content_id) ORDER BY peer.id)
                    FROM library_file peer WHERE peer.root_id = f.root_id AND peer.series_key = f.series_key AND peer.content_id IS NOT NULL)
            FROM filtered f LEFT JOIN metadata_suggestion s ON s.series_key = f.series_key
            ORDER BY f.title COLLATE NOCASE, f.root_id, f.series_key LIMIT $limit OFFSET $offset;
            """;
        var items = new List<MetadataQueueItem>(limit);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var proposals = ReadMetadataProposals(ReadText(rows, 6));
            var candidates = proposals?.Where(proposal => showAniListSuggestions && proposal.Match is not null)
                .Select(proposal => new MetadataQueueProposal(proposal.Match!.ToMetadata(), proposal.MatchingTitle)).ToArray();
            items.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetBoolean(3), rows.GetBoolean(4),
                ReadText(rows, 5), candidates, ReadText(rows, 7), rows.GetBoolean(8), rows.GetBoolean(9), JsonSerializer.Deserialize<SeriesFileReview[]>(rows.GetString(10)) ?? [],
                RankedSuggestions(proposals, preferences)));
        }
        return new(total, items);
    }

    private static MetadataProposal[]? ReadMetadataProposals(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<MetadataProposal[]>(json);

    private static MetadataCandidateGroup[]? RankedSuggestions(MetadataProposal[]? proposals, MetadataProviderPreference[] preferences)
    {
        if (proposals?.Any(proposal => proposal.RankedMatch is not null) != true) return null;
        var ranked = proposals.Select(proposal => proposal.RankedMatch ??
            (proposal.Match is { } legacy ? AniListCatalogProvider.ToCandidate(legacy) : null)).OfType<CatalogMetadataMatch>().ToArray();
        var enabled = preferences.Where(preference => preference.AllowsManual)
            .SelectMany(preference => ranked.Where(candidate => candidate.Provider == preference.Id)).ToArray();
        return enabled.Any(candidate => candidate.Provider != "anilist") ? MetadataCandidateGroups.Group(enabled) : null;
    }

    public int RefreshMetadataSuggestions(IReadOnlyList<MetadataQueueLocation> visible)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        var root = command.Parameters.Add("$queueRoot", SqliteType.Text);
        var series = command.Parameters.Add("$queueSeries", SqliteType.Text);
        var alreadyQueued = command.Parameters.Add("$alreadyQueued", SqliteType.Integer);
        command.CommandText = "WITH unresolved AS (" + UnresolvedSeries + """
            )
            INSERT INTO metadata_suggestion(series_key, title, revision, queued, requested_at, priority)
            SELECT unresolved.series_key, unresolved.title, lower(hex(randomblob(16))), 1, unixepoch(), 1
            FROM unresolved LEFT JOIN metadata_suggestion current USING (series_key)
            WHERE NOT conflict AND (NOT $alreadyQueued OR current.queued = 1)
            ON CONFLICT(series_key) DO UPDATE SET
                title = CASE WHEN metadata_suggestion.queued THEN metadata_suggestion.title ELSE excluded.title END,
                requested_at = CASE WHEN metadata_suggestion.queued THEN metadata_suggestion.requested_at ELSE excluded.requested_at END,
                retry_at = CASE WHEN metadata_suggestion.queued THEN metadata_suggestion.retry_at END,
                message = CASE WHEN metadata_suggestion.queued THEN metadata_suggestion.message END,
                queued = 1, priority = 1
            WHERE metadata_suggestion.queued = 0 OR metadata_suggestion.priority = 0;
            """;
        var changed = 0;
        foreach (var item in visible)
        {
            root.Value = item.RootId;
            series.Value = item.SeriesKey;
            alreadyQueued.Value = item.AlreadyQueued;
            changed += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return changed;
    }

    public MetadataWork? NextMetadataSuggestion()
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT s.series_key, s.title, s.revision, s.priority FROM metadata_suggestion s
            WHERE s.queued = 1
                AND NOT EXISTS (SELECT 1 FROM metadata_suggestion delayed WHERE delayed.queued = 1 AND delayed.retry_at > $now)
                AND EXISTS (SELECT 1 FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
                    WHERE f.series_key = s.series_key AND NOT EXISTS(
                        SELECT 1 FROM series_metadata_binding binding WHERE binding.root_id = f.root_id AND binding.series_key = s.series_key)
                    GROUP BY f.root_id HAVING COUNT(f.content_id) > 0 AND COUNT(DISTINCT (
                        SELECT cm.metadata_id FROM content_metadata cm WHERE cm.content_id = f.content_id)) = 0)
            ORDER BY s.priority DESC, s.requested_at, s.series_key LIMIT 1;
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var title = rows.GetString(1);
        return new(rows.GetString(0), DoujinFilename.LookupOverride(title) ?? title, rows.GetString(2), rows.GetBoolean(3));
    }

    public void FinishMetadataSuggestion(MetadataWork work, IReadOnlyList<MetadataProposal>? candidates, string? message, DateTimeOffset? retryAt = null)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            UPDATE metadata_suggestion SET title = $title, candidates = COALESCE($candidates, candidates), message = $message,
                revision = CASE WHEN $candidates IS NULL THEN revision ELSE lower(hex(randomblob(16))) END,
                queued = $queued, retry_at = $retry, priority = CASE WHEN $queued THEN priority ELSE 0 END
            WHERE series_key = $series AND revision = $revision AND queued = 1 AND priority = $requestedByOwner;
            """;
        command.Parameters.AddWithValue("$requestedByOwner", work.RequestedByOwner);
        command.Parameters.AddWithValue("$series", work.SeriesKey);
        command.Parameters.AddWithValue("$title", work.Title);
        command.Parameters.AddWithValue("$revision", work.Revision);
        command.Parameters.AddWithValue("$candidates", candidates is null ? DBNull.Value : JsonSerializer.Serialize(candidates));
        command.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
        command.Parameters.AddWithValue("$queued", retryAt.HasValue);
        command.Parameters.AddWithValue("$retry", (object?)retryAt?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public SeriesMetadata? ReadSuggestedMetadata(Guid root, string series, string revision, int providerId)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, series);
        return GroupExists(command) && ReadMetadata(command) is null ? ReadMetadataProposal(command, revision, providerId)?.Match?.ToMetadata() : null;
    }

    private static MetadataProposal? ReadMetadataProposal(SqliteCommand command, string revision, int providerId)
    {
        command.CommandText = "SELECT candidates FROM metadata_suggestion WHERE series_key = $series AND revision = $revision;";
        command.Parameters.AddWithValue("$revision", revision);
        if (command.ExecuteScalar() is not string json) return null;
        return JsonSerializer.Deserialize<MetadataProposal[]>(json)?.FirstOrDefault(item => item.Match?.ProviderId == providerId);
    }

    public SeriesMetadata? ConfirmMetadataSuggestion(Guid root, string series, string revision, int providerId,
        SeriesFileReview[]? reviewFiles, PreparedSeriesCover? cover, long? importRevision = null, string? draftRevision = null)
    {
        using var database = OpenCoverDatabase();
        database.DefaultTimeout = 2;
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, series);
        if (!MatchesImportRevision(command, importRevision) || !MatchesDraftRevision(command, draftRevision) || !GroupExists(command) || GroupHasActiveIntakeTransfer(command) || ReadMetadata(command) is not null
            || !BindReviewedFiles(command, reviewFiles)) return null;
        command.CommandText = """
            SELECT 1 FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id
            WHERE f.root_id = $root AND f.series_key = $series LIMIT 1;
            """;
        if (command.ExecuteScalar() is not null) return null;
        if (ReadMetadataProposal(command, revision, providerId) is not { Match: { } match } proposal) return null;
        var picture = cover?.Picture;
        if (cover?.CandidateId is { } candidate && (picture = ReadCoverCandidate(command, candidate, published: false)) is null)
            return null;

        var saved = WriteMetadata(command, match.ToMetadata(), linkOnly: true, scoped: reviewFiles is not null,
            providerObservedAt: proposal.FetchedAt);
        if (!WriteReviewedCover(command, root, cover, picture, saved, verifiedSource: true)) return null;
        PublishImportDecisions(command);
        ClearImportDraft(command);
        AddWorkKey(command, root);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return saved;
    }
}
