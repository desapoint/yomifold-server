using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record MetadataProposal(MetadataMatch? Match, string? MatchingTitle, DateTimeOffset? FetchedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CatalogMetadataMatch? RankedMatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RootId = null)
{
    internal string? Provider => RankedMatch?.Provider ?? (Match is null ? null : "anilist");

    internal static MetadataProposal FromCandidate(CatalogMetadataMatch candidate, string title, Guid? rootId)
    {
        var legacy = candidate.LegacyMatch;
        return new(legacy, legacy?.LookupTitles.FirstOrDefault(alias => SeriesSuggestions.Key("", alias) == SeriesSuggestions.Key("", title)),
            candidate.Origin.ObservedAt, candidate, rootId);
    }
}
internal sealed record MetadataQueueProposal(SeriesMetadata Match, string? MatchingTitle);
internal sealed record MetadataQueueItem(Guid RootId, string SeriesKey, string Title, bool HasCover, bool Queued, string? Revision,
    IReadOnlyList<MetadataQueueProposal>? Candidates, string? Message, bool ConflictingMetadata, bool PagePriority, IReadOnlyList<SeriesFileReview> ReviewFiles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetadataCandidateGroup[]? MetadataSuggestions = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LookupTitle => DoujinFilename.LookupOverride(Title);
}
internal sealed record MetadataLookupState(string? Evidence, int Attempts = 0, long? RetryAt = null,
    bool Complete = false, bool Failed = false, bool Found = false, long? FinishedAt = null)
{
    // Successful matches are reusable. Retry genuine misses on a later scan, and allow failed searches to recover sooner.
    internal bool IsCurrent(string? evidence, long now) => Evidence == evidence &&
        (!Complete || Found && !Failed || FinishedAt is { } finished && now - finished < (Failed ? 300_000L : 86_400_000L));
}
internal sealed record MetadataLookupTarget(MetadataProviderPreference Preference, Guid? RootId = null, string? Evidence = null)
{
    internal string Key => KeyFor(Preference.Id, RootId);
    internal static string KeyFor(string provider, Guid? rootId) => rootId is null ? provider : provider + "/" + rootId.Value.ToString("D");
}
internal sealed record MetadataSuggestionScope(Guid RootId, string Evidence);
internal sealed record MetadataWork(string SeriesKey, string Title, string Revision, bool RequestedByOwner,
    Dictionary<string, MetadataLookupState> State, MetadataProposal[] Candidates);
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

    // Remote title searches can be shared across folders. Embedded evidence must remain scoped to its own folder.
    private static string SuggestionGroups(string filter) => $$"""
        SELECT f.root_id, f.series_key, MIN(f.series_title) AS title
        FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
        LEFT JOIN content_metadata cm ON cm.content_id = f.content_id
        WHERE {{filter}} AND f.series_title IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM series_metadata_binding binding
                WHERE binding.root_id = f.root_id AND binding.series_key = f.series_key)
        GROUP BY f.root_id, f.series_key
        HAVING COUNT(f.content_id) > 0 AND COUNT(DISTINCT cm.metadata_id) = 0
        """;

    // Fingerprint the same five ordered archive locations used by the embedded provider, including their content identities.
    private const string SuggestionArchiveEvidence = """
        (SELECT json_group_array(json_array(sample.relative_path, sample.content_id, sample.size, sample.modified_at))
         FROM (SELECT f.relative_path, f.content_id, f.size, f.modified_at FROM library_file f
               WHERE f.root_id = groups.root_id AND f.series_key = groups.series_key
                   AND f.extension IN ('cbz','zip','cbr','rar')
               ORDER BY f.relative_path LIMIT 5) sample)
        """;

    private static Dictionary<string, MetadataLookupState> ReadLookupState(string? json) =>
        json is null ? new() : JsonSerializer.Deserialize<Dictionary<string, MetadataLookupState>>(json) ?? new();

    private static MetadataProviderPreference[] SuggestionProviders(MetadataProviderPreference[] preferences, bool requestedByOwner) =>
        preferences.Where(preference => (requestedByOwner ? preference.AllowsManual : preference.AllowsAutomatic) &&
            MetadataProviderSettings.Providers.Any(provider => provider.Id == preference.Id && !provider.LinkOnly)).ToArray();

    internal MetadataLookupTarget[] ReadMetadataLookupTargets(MetadataWork work)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "WITH groups AS (" + SuggestionGroups("f.series_key = $series") +
            ") SELECT groups.root_id, " + SuggestionArchiveEvidence + " FROM groups ORDER BY groups.root_id;";
        command.Parameters.AddWithValue("$series", work.SeriesKey);
        var scopes = new List<MetadataSuggestionScope>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) scopes.Add(new(rows.GetGuid(0), rows.GetString(1)));
        var preferences = SuggestionProviders(ReadMetadataProviderConfiguration(database).Providers, work.RequestedByOwner);
        return preferences.SelectMany(preference => preference.Id == "comicinfo"
            ? scopes.Where(scope => scope.Evidence != "[]" || work.State.ContainsKey(MetadataLookupTarget.KeyFor(preference.Id, scope.RootId)) ||
                    work.Candidates.Any(candidate => candidate.RootId == scope.RootId))
                .Select(scope => new MetadataLookupTarget(preference, scope.RootId, scope.Evidence))
            : new[] { new MetadataLookupTarget(preference) }).ToArray();
    }

    // Called after scan publication has updated file identities, and when automatic provider eligibility changes.
    private static void QueueMetadataSuggestions(SqliteConnection database, SqliteTransaction transaction, Guid root, bool trackScan)
    {
        var preferences = SuggestionProviders(ReadMetadataProviderConfiguration(database, transaction).Providers, false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", root);
        command.CommandText = "WITH groups AS (" + SuggestionGroups("f.root_id = $id") + ") " + """
            SELECT groups.series_key, groups.title, s.title, COALESCE(s.queued, 0), s.lookup_state,
                COALESCE(s.lookup_failed, 0),
            """ + SuggestionArchiveEvidence + """
             FROM groups LEFT JOIN metadata_suggestion s ON s.series_key = groups.series_key;
            """;
        var tracked = new List<string>();
        var updates = new List<(string Key, string Title, Dictionary<string, MetadataLookupState> State, bool ChangedTitle)>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var key = rows.GetString(0);
                var scanned = rows.GetString(1);
                var title = DoujinFilename.LookupOverride(scanned) ?? scanned;
                if (string.IsNullOrWhiteSpace(title)) continue;
                var previous = ReadText(rows, 2);
                var queued = rows.GetBoolean(3);
                var state = ReadLookupState(ReadText(rows, 4));
                var changedTitle = previous is not null && previous != title;
                if (changedTitle) state.Clear();
                var evidence = rows.GetString(6);
                var targets = preferences.Where(preference => preference.Id != "comicinfo" || evidence != "[]" ||
                    state.ContainsKey(MetadataLookupTarget.KeyFor(preference.Id, root)))
                    .Select(preference => preference.Id == "comicinfo" ? new MetadataLookupTarget(preference, root, evidence) : new MetadataLookupTarget(preference)).ToArray();
                var invalidated = false;
                var needed = false;
                foreach (var target in targets)
                {
                    if (!state.TryGetValue(target.Key, out var lookup) || !lookup.IsCurrent(target.Evidence, now))
                    {
                        state.Remove(target.Key);
                        needed = invalidated = true;
                    }
                    else if (!lookup.Complete) needed = true;
                }
                // A failure for a provider that is no longer automatic must not keep the scan in an error state.
                var reconcileFailure = rows.GetBoolean(5) && !targets.Any(target => state.GetValueOrDefault(target.Key)?.Failed == true);
                if ((needed || reconcileFailure) && (!queued || invalidated || changedTitle))
                    updates.Add((key, title, state, changedTitle));
                if (queued || needed || reconcileFailure || rows.GetBoolean(5)) tracked.Add(key);
            }
        }
        command.CommandText = """
            INSERT INTO metadata_suggestion(series_key, title, revision, queued, requested_at, lookup_state)
            VALUES ($key, $title, lower(hex(randomblob(16))), 1, unixepoch(), $state)
            ON CONFLICT(series_key) DO UPDATE SET title = excluded.title, revision = excluded.revision, queued = 1,
                requested_at = CASE WHEN metadata_suggestion.queued THEN metadata_suggestion.requested_at ELSE excluded.requested_at END,
                retry_at = NULL, message = NULL, lookup_failed = 0, lookup_state = excluded.lookup_state,
                candidates = CASE WHEN $changedTitle THEN NULL ELSE metadata_suggestion.candidates END;
            """;
        var keyParameter = command.Parameters.Add("$key", SqliteType.Text);
        var titleParameter = command.Parameters.Add("$title", SqliteType.Text);
        var stateParameter = command.Parameters.Add("$state", SqliteType.Text);
        var changedParameter = command.Parameters.Add("$changedTitle", SqliteType.Integer);
        foreach (var update in updates)
        {
            keyParameter.Value = update.Key;
            titleParameter.Value = update.Title;
            stateParameter.Value = JsonSerializer.Serialize(update.State);
            changedParameter.Value = update.ChangedTitle;
            command.ExecuteNonQuery();
        }
        if (trackScan)
        {
            command.Parameters.Clear();
            command.CommandText = """
                DELETE FROM library_scan_metadata WHERE root_id = $id;
                INSERT INTO library_scan_metadata(root_id, series_key) SELECT $id, value FROM json_each($lookupKeys);
                """;
            command.Parameters.AddWithValue("$id", root);
            command.Parameters.AddWithValue("$lookupKeys", JsonSerializer.Serialize(tracked));
            command.ExecuteNonQuery();
        }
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
                RankedSuggestions(proposals, preferences, rows.GetGuid(0))));
        }
        return new(total, items);
    }

    private static MetadataProposal[]? ReadMetadataProposals(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<MetadataProposal[]>(json);

    private static MetadataCandidateGroup[]? RankedSuggestions(MetadataProposal[]? proposals, MetadataProviderPreference[] preferences, Guid root)
    {
        var ranked = (proposals ?? []).Where(proposal => proposal.RootId is null || proposal.RootId == root)
            .Select(proposal => proposal.RankedMatch ??
                (proposal.Match is { } legacy ? AniListCatalogProvider.ToCandidate(legacy) : null)).OfType<CatalogMetadataMatch>().ToArray();
        var enabled = preferences.Where(preference => preference.AllowsManual)
            .SelectMany(preference => ranked.Where(candidate => candidate.Provider == preference.Id)).ToArray();
        return enabled.Length > 0 ? MetadataCandidateGroups.Group(enabled) : null;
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
                retry_at = NULL, message = NULL, lookup_state = NULL, lookup_failed = 0,
                revision = lower(hex(randomblob(16))), queued = 1, priority = 1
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
            SELECT s.series_key, s.title, s.revision, s.priority, s.lookup_state, s.candidates FROM metadata_suggestion s
            WHERE s.queued = 1
                AND (s.retry_at IS NULL OR s.retry_at <= $now)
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
        return new(rows.GetString(0), DoujinFilename.LookupOverride(title) ?? title, rows.GetString(2), rows.GetBoolean(3),
            ReadLookupState(ReadText(rows, 4)), ReadMetadataProposals(ReadText(rows, 5)) ?? []);
    }

    public void FinishMetadataSuggestion(MetadataWork work, IReadOnlyList<MetadataProposal> candidates,
        Dictionary<string, MetadataLookupState> state, string? message, long? retryAt, bool failed)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            UPDATE metadata_suggestion SET title = $title, candidates = $candidates, message = $message,
                revision = CASE WHEN candidates IS NOT $candidates OR (priority = 1 AND NOT $queued)
                    THEN lower(hex(randomblob(16))) ELSE revision END,
                lookup_state = $state, lookup_failed = $failed,
                queued = $queued, retry_at = $retry, priority = CASE WHEN $queued THEN priority ELSE 0 END
            WHERE series_key = $series AND revision = $revision AND queued = 1 AND priority = $requestedByOwner;
            """;
        command.Parameters.AddWithValue("$requestedByOwner", work.RequestedByOwner);
        command.Parameters.AddWithValue("$series", work.SeriesKey);
        command.Parameters.AddWithValue("$title", work.Title);
        command.Parameters.AddWithValue("$revision", work.Revision);
        command.Parameters.AddWithValue("$candidates", JsonSerializer.Serialize(candidates));
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(state));
        command.Parameters.AddWithValue("$failed", failed);
        command.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
        command.Parameters.AddWithValue("$queued", retryAt.HasValue);
        command.Parameters.AddWithValue("$retry", (object?)retryAt ?? DBNull.Value);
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
