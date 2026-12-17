using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;

namespace MangaOrganizer.Server;

internal sealed record MetadataProposal(CatalogMetadataMatch RankedMatch,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RootId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeriesStaffCredit[]? Staff = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeriesTag[]? Tags = null)
{
    internal string Provider => RankedMatch.Provider;
    internal CatalogMetadataMatch Candidate => RankedMatch with
    {
        Metadata = (Provider == MangaBakaProvider.Definition.Id
            ? MangaBakaMetadataProvider.RemoveLegacyVolumeCount(RankedMatch.Metadata) : RankedMatch.Metadata) with
            { SavedStaff = Staff ?? RankedMatch.Metadata.SavedStaff, ManualTags = Tags ?? RankedMatch.Metadata.ManualTags },
    };

    internal static string? MatchTitle(SeriesMetadata metadata, string title)
    {
        var key = SeriesSuggestions.Key("", DoujinFilename.LookupOverride(title) ?? title);
        return key.Length == 0 ? null : metadata.AlternateTitles.Prepend(metadata.Title)
            .FirstOrDefault(alias => SeriesSuggestions.Key("", alias) == key);
    }

    internal static MetadataProposal FromCandidate(CatalogMetadataMatch candidate, Guid? rootId) =>
        new(candidate, rootId, candidate.Metadata.Staff, candidate.Metadata.Tags);
}
internal sealed record MetadataQueueItem(Guid RootId, string SeriesKey, string Title, bool HasCover, bool Queued, string? Revision,
    bool LookupComplete, string? Message, bool ConflictingMetadata, bool PagePriority, IReadOnlyList<SeriesFileReview> ReviewFiles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetadataCandidateGroup[]? MetadataSuggestions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LibraryMatchCandidate[]? LibraryMatches = null,
    long? ImportRevision = null, string? DraftRevision = null)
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
internal sealed record MetadataSuggestionScope(Guid RootId, string Title, string Evidence);
internal sealed record MetadataWork(string SeriesKey, string Title, string Revision, bool RequestedByOwner,
    Dictionary<string, MetadataLookupState> State, MetadataProposal[] Candidates);
internal sealed record MetadataQueueLocation(Guid RootId, string SeriesKey, bool AlreadyQueued = false);
internal sealed record MetadataQueuePage(byte[] Body, EntityTagHeaderValue Tag);

internal sealed partial class LibraryStore
{
    private readonly MemoryCache metadataQueuePages = new(new MemoryCacheOptions { SizeLimit = 16 * 1024 * 1024 });

    // The database holds the jobs. Keep just one wake-up when several commits arrive together.
    private readonly Channel<bool> metadataSuggestionWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
    });

    private void WakeMetadataSuggestions() => metadataSuggestionWake.Writer.TryWrite(true);

    internal async Task WaitForMetadataSuggestions(TimeSpan delay, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(delay);
        try { await metadataSuggestionWake.Reader.ReadAsync(timeout.Token); }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
    }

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
                   AND f.extension IN ('cbz','zip','cbr','rar','cb7','7z')
               ORDER BY f.relative_path LIMIT 5) sample)
        """;

    private static Dictionary<string, MetadataLookupState> ReadLookupState(string? json) =>
        json is null ? new() : JsonSerializer.Deserialize<Dictionary<string, MetadataLookupState>>(json) ?? new();

    private static MetadataProviderPreference[] SuggestionProviders(MetadataProviderPreference[] preferences, bool requestedByOwner) =>
        preferences.Where(preference => (requestedByOwner ? preference.AllowsManual : preference.AllowsAutomatic) &&
            MetadataProviderCapabilities.CanSearch(preference.Id)).ToArray();

    internal MetadataLookupTarget[] ReadMetadataLookupTargets(MetadataWork work)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "WITH groups AS (" + SuggestionGroups("f.series_key = $series") +
            ") SELECT groups.root_id, groups.title, " + SuggestionArchiveEvidence + " FROM groups ORDER BY groups.root_id;";
        command.Parameters.AddWithValue("$series", work.SeriesKey);
        var scopes = new List<MetadataSuggestionScope>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) scopes.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2)));
        var preferences = SuggestionProviders(ReadMetadataProviderConfiguration(database, transaction).Providers, work.RequestedByOwner);
        var skipRemote = false;
        if (!work.RequestedByOwner && scopes.Count > 0 && scopes.All(scope => !LocalEvidencePending(preferences, scope.RootId, scope.Evidence, work.State)))
        {
            var index = ReadLibraryMatchIndex(database, transaction);
            skipRemote = scopes.All(scope => ResolveLibraryMatches(database, transaction, index, scope.RootId, work.SeriesKey, scope.Title,
                    RankedCandidates(work.Candidates, preferences, scope.RootId, automaticOnly: true)).Any(match => match.Preferred));
        }
        return preferences.SelectMany(preference => MetadataProviderCapabilities.IsEmbedded(preference.Id)
            ? scopes.Where(scope => scope.Evidence != "[]" || work.State.ContainsKey(MetadataLookupTarget.KeyFor(preference.Id, scope.RootId)) ||
                    work.Candidates.Any(candidate => candidate.RootId == scope.RootId))
                .Select(scope => new MetadataLookupTarget(preference, scope.RootId, scope.Evidence))
            : skipRemote ? Enumerable.Empty<MetadataLookupTarget>() : new[] { new MetadataLookupTarget(preference) }).ToArray();
    }

    // Called after scan publication has updated file identities, and when automatic provider eligibility changes.
    private static void QueueMetadataSuggestions(SqliteConnection database, SqliteTransaction transaction, Guid root, bool trackScan)
    {
        var preferences = SuggestionProviders(ReadMetadataProviderConfiguration(database, transaction).Providers, false);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", root);
        command.CommandText = $$"""
            WITH groups AS ({{SuggestionGroups("f.root_id = $id")}})
            SELECT groups.series_key, groups.title, s.title, COALESCE(s.queued, 0), s.lookup_state,
                COALESCE(s.lookup_failed, 0), {{SuggestionArchiveEvidence}}, s.candidates, COALESCE(s.priority, 0)
            FROM groups LEFT JOIN metadata_suggestion s ON s.series_key = groups.series_key;
            """;
        var library = ReadLibraryMatchIndex(database, transaction);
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
                // Do not mark remote providers complete when a Library match makes
                // their lookup unnecessary. If that work disappears, the next scan
                // can schedule the missing providers normally.
                var skipRemote = !rows.GetBoolean(8) &&
                    !LocalEvidencePending(preferences, root, evidence, state) &&
                    ResolveLibraryMatches(database, transaction, library, root, key, title,
                        RankedCandidates(changedTitle ? null : ReadMetadataProposals(ReadText(rows, 7)), preferences, root, automaticOnly: true)).Any(match => match.Preferred);
                var targets = preferences.Where(preference => MetadataProviderCapabilities.IsEmbedded(preference.Id) ? evidence != "[]" ||
                    state.ContainsKey(MetadataLookupTarget.KeyFor(preference.Id, root)) : !skipRemote)
                    .Select(preference => MetadataProviderCapabilities.IsEmbedded(preference.Id) ? new MetadataLookupTarget(preference, root, evidence) : new MetadataLookupTarget(preference)).ToArray();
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
        command.CommandText = $$"""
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

    public MetadataQueuePage ReadMetadataQueue(Guid? root, string search, int offset, int limit, JsonSerializerOptions json)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT generation FROM metadata_queue_revision WHERE id = 1;";
        var key = (Generation: (long)command.ExecuteScalar()!, Root: root, Search: search, Offset: offset, Limit: limit);
        if (metadataQueuePages.TryGetValue<MetadataQueuePage>(key, out var cached) && cached is not null) return cached;

        var page = ReadMetadataQueue(database, transaction, command, root, search, offset, limit);
        transaction.Commit();
        var body = JsonSerializer.SerializeToUtf8Bytes(page, json);
        var tag = new EntityTagHeaderValue($"\"metadata-queue-{Convert.ToHexString(SHA256.HashData(body))}\"", isWeak: true);
        var result = new MetadataQueuePage(body, tag);
        metadataQueuePages.Set(key, result, new MemoryCacheEntryOptions
        {
            Size = body.LongLength + 1024,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2),
        });
        return result;
    }

    private static CatalogPage<MetadataQueueItem> ReadMetadataQueue(SqliteConnection database, SqliteTransaction transaction,
        SqliteCommand command, Guid? root, string search, int offset, int limit)
    {
        var configuration = ReadMetadataProviderConfiguration(database, transaction);
        var preferences = configuration.Providers;
        RegisterTitleSearch(database);
        command.Parameters.AddWithValue("$queueRoot", (object?)root ?? DBNull.Value);
        command.Parameters.AddWithValue("$queueSeries", DBNull.Value);
        command.Parameters.AddWithValue("$search", search);
        command.Parameters.AddWithValue("$offset", offset);
        command.Parameters.AddWithValue("$limit", limit);
        var filtered = "WITH unresolved AS (" + UnresolvedSeries + "), filtered AS (SELECT * FROM unresolved WHERE $search = '' OR title_contains(title, $search)) ";
        command.CommandText = filtered + "SELECT COUNT(*) FROM filtered;";
        var total = (long)command.ExecuteScalar()!;
        command.CommandText = filtered + """
            SELECT candidate.root_id, candidate.series_key, candidate.title,
                EXISTS(SELECT 1 FROM library_series_cover c WHERE c.root_id = candidate.root_id AND c.series_key = candidate.series_key),
                COALESCE(s.queued, 0), s.revision, s.candidates, s.message, candidate.conflict, COALESCE(s.priority, 0),
                (SELECT json_group_array(json_object('FileId', peer.id, 'ContentId', peer.content_id) ORDER BY peer.id)
                    FROM library_file peer WHERE peer.root_id = candidate.root_id AND peer.series_key = candidate.series_key AND peer.content_id IS NOT NULL),
                COALESCE(s.lookup_failed, 0), folder.import_revision, draft.revision, s.lookup_state,
            """ + " " + SuggestionArchiveEvidence.Replace("groups.", "candidate.", StringComparison.Ordinal) + """
            FROM filtered candidate LEFT JOIN metadata_suggestion s ON s.series_key = candidate.series_key
            JOIN library_folder folder ON folder.root_id = candidate.root_id
            LEFT JOIN import_series_draft draft ON draft.root_id = candidate.root_id AND draft.series_key = candidate.series_key
            ORDER BY candidate.title COLLATE NOCASE, candidate.root_id, candidate.series_key LIMIT $limit OFFSET $offset;
            """;
        var items = new List<MetadataQueueItem>(limit);
        var evidence = new List<(int Index, MetadataProposal[]? Proposals, Dictionary<string, MetadataLookupState> State, string Archives)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                var proposals = ReadMetadataProposals(ReadText(rows, 6));
                if (!rows.GetBoolean(8)) evidence.Add((items.Count, proposals, ReadLookupState(ReadText(rows, 14)), rows.GetString(15)));
                items.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetBoolean(3), rows.GetBoolean(4),
                    ReadText(rows, 5), proposals is not null && !rows.GetBoolean(4), ReadText(rows, 7), rows.GetBoolean(8), rows.GetBoolean(9),
                    JsonSerializer.Deserialize<SeriesFileReview[]>(rows.GetString(10)) ?? [],
                    RankedSuggestions(proposals, configuration, rows.GetGuid(0), rows.GetString(1), rows.GetString(2),
                        settled: !rows.GetBoolean(4) && !rows.GetBoolean(11)), ImportRevision: rows.GetInt64(12), DraftRevision: ReadText(rows, 13)));
            }
        if (evidence.Count > 0)
        {
            var library = ReadLibraryMatchIndex(database, transaction);
            foreach (var (position, proposals, state, archives) in evidence)
            {
                var item = items[position];
                var matches = ResolveLibraryMatches(database, transaction, library, item.RootId, item.SeriesKey, item.LookupTitle ?? item.Title,
                    RankedCandidates(proposals, preferences, item.RootId, automaticOnly: true),
                    LocalEvidencePending(SuggestionProviders(preferences, false), item.RootId, archives, state));
                if (matches.Length > 0) items[position] = item with { LibraryMatches = matches };
            }
        }
        return new(total, items);
    }

    private static MetadataProposal[]? ReadMetadataProposals(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<MetadataProposal[]>(json);

    private static CatalogMetadataMatch[] RankedCandidates(MetadataProposal[]? proposals, MetadataProviderPreference[] preferences,
        Guid root, bool automaticOnly = false)
    {
        var ranked = (proposals ?? []).Where(proposal => proposal.RootId is null || proposal.RootId == root)
            .Select(proposal => proposal.Candidate).OfType<CatalogMetadataMatch>().ToArray();
        return preferences.Where(preference => automaticOnly ? preference.AllowsAutomatic : preference.AllowsManual)
            .SelectMany(preference => ranked.Where(candidate => candidate.Provider == preference.Id)).ToArray();
    }

    private static CatalogMetadataMatch[] OrderCachedSources(CatalogMetadataMatch[] selected, CatalogMetadataMatch[] available,
        MetadataProviderPreference[] preferences, string mode, bool ordered)
    {
        // Embedded sources supplement the selected remote work in combined mode.
        var sources = selected.ToList();
        if (mode == "combined")
            foreach (var local in available.Where(item => MetadataProviderCapabilities.IsEmbedded(item.Provider)).DistinctBy(item => item.Provider))
                if (sources.All(item => item.Provider != local.Provider)) sources.Add(local);
        return ordered ? sources.ToArray() : sources.OrderBy(item =>
            Array.FindIndex(preferences, preference => preference.Id == item.Provider)).ToArray();
    }

    private static MetadataCandidateGroup[]? RankedSuggestions(MetadataProposal[]? proposals, MetadataProviderConfiguration configuration,
        Guid root, string key, string title, bool automaticOnly = false, bool settled = true)
    {
        var available = RankedCandidates(proposals, configuration.Providers, root, automaticOnly)
            .Select(match => MetadataTitlePreferences.Apply(match, configuration.PreferredTitles)).ToArray();
        if (available.Length == 0) return null;
        var groups = MetadataCandidateGroups.Group(available);
        var close = settled && IsCloseMatch(groups, title);
        return groups.Select((group, index) =>
        {
            var ordered = OrderCachedSources(group.Members, available, configuration.Providers, configuration.Mode, false);
            // Keep the group's own lead first; unrelated local evidence can fill missing fields but must not replace the selected work.
            if (group.Members.Length > 0 && ordered[0] != group.Members[0])
                ordered = ordered.Where(item => item != group.Members[0]).Prepend(group.Members[0]).ToArray();
            var document = MetadataCompositionEndpoints.CreateReview(root, key, ordered, configuration.Mode, configuration.CombineLists, coverPriority: configuration.Providers, titleOrder: configuration.PreferredTitles);
            return group with { Preview = MetadataCompositionEndpoints.Preview(document, configuration.Mode, configuration.CombineLists, automaticOnly),
                Close = close && index == 0 };
        }).ToArray();
    }

    // Group by verified provider identities, not titles alone. A close match is the
    // priority-leading group with an exact primary/alternate title and no competing exact group.
    private static bool IsCloseMatch(MetadataCandidateGroup[] groups, string title) =>
        groups.Length > 0 && groups[0].Members.Any(item => MetadataProposal.MatchTitle(item.Metadata, title) is not null) &&
        groups.Count(group => group.Members.Any(item => MetadataProposal.MatchTitle(item.Metadata, title) is not null)) == 1;

    private static void RegisterCloseMetadataSearch(SqliteConnection database, MetadataProviderPreference[] preferences)
    {
        database.CreateFunction<string?, string?, string?, bool>("metadata_close", (json, root, title) =>
        {
            if (json is null || title is null || !Guid.TryParse(root, out var id)) return false;
            return IsCloseMatch(MetadataCandidateGroups.Group(RankedCandidates(ReadMetadataProposals(json), preferences, id, automaticOnly: true)), title);
        }, isDeterministic: true);
    }

    internal MetadataReviewDocument? ReadCachedSuggestionReview(Guid root, string key, string revision, MetadataCompositionRequest request)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, key);
        if (!GroupExists(command) || ReadMetadata(command) is not null) return null;
        var proposals = ReadMetadataProposals(command, revision);
        if (proposals is null || request.Lead is not { } lead) return null;
        var configuration = ReadMetadataProviderConfiguration(database, transaction);
        var available = RankedCandidates(proposals, configuration.Providers, root, request.AutomaticOnly);
        var primary = available.FirstOrDefault(item => item.Provider == lead.Provider && item.Id == lead.Id);
        if (primary is null) return null;
        var references = (request.Candidates ?? []).Prepend(lead).OfType<MetadataCandidateRef>().Distinct().ToArray();
        var selected = references.Select(reference => available.FirstOrDefault(item =>
            item.Provider == reference.Provider && item.Id == reference.Id)).OfType<CatalogMetadataMatch>().ToArray();
        if (selected.Length != references.Length) return null;
        if (request.Candidates is null)
            selected = MetadataCandidateGroups.Group(available).First(group => group.Members.Contains(primary)).Members;
        if (!MetadataCandidateGroups.Compatible(selected.SelectMany(MetadataCandidateGroups.Identities))) return null;
        var online = selected.Where(item => item.Id is not null).ToArray();
        if (!request.Ordered && online.Length > 1 && MetadataCandidateGroups.Group(online).Length != 1) return null;
        var mode = request.Mode ?? configuration.Mode;
        var ordered = OrderCachedSources(selected, available, configuration.Providers, mode, request.Ordered);
        if (!request.Ordered)
        {
            // Choose the highest-priority member of the selected group, not an unrelated local fallback.
            var first = selected.OrderBy(item => Array.FindIndex(configuration.Providers, preference => preference.Id == item.Provider)).First();
            ordered = ordered.Where(item => item != first).Prepend(first).ToArray();
        }
        return MetadataCompositionEndpoints.CreateReview(root, key, ordered, mode, request.CombineLists ?? configuration.CombineLists, revision, configuration.Providers, configuration.PreferredTitles);
    }

    private static MetadataProposal[]? ReadMetadataProposals(SqliteCommand command, string revision)
    {
        command.CommandText = "SELECT candidates FROM metadata_suggestion WHERE series_key = $series AND revision = $suggestionRevision;";
        if (command.Parameters.Contains("$suggestionRevision")) command.Parameters["$suggestionRevision"].Value = revision;
        else command.Parameters.AddWithValue("$suggestionRevision", revision);
        return ReadMetadataProposals(command.ExecuteScalar() as string);
    }

    // The review token's revision is checked inside the same write transaction as file association and metadata.
    private static bool MatchesSuggestionRevision(SqliteCommand command, string revision, string[]? sources)
    {
        var preferences = ReadMetadataProviderConfiguration(command.Connection!, command.Transaction).Providers;
        if (sources is null || sources.Any(source => !preferences.Any(preference => preference.Id == source && preference.AllowsManual)) ||
            ReadMetadataProposals(command, revision) is null || ReadMetadata(command) is not null) return false;
        command.CommandText = """
            SELECT 1 FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id
            WHERE f.root_id = $root AND f.series_key = $series LIMIT 1;
            """;
        return command.ExecuteScalar() is null;
    }

    private static bool HasCachedSuggestion(SqliteCommand command, string revision, MetadataCandidateRef reference)
    {
        var proposals = ReadMetadataProposals(command, revision);
        var root = Guid.Parse(command.Parameters["$root"].Value!.ToString()!);
        return proposals?.Any(proposal => (proposal.RootId is null || proposal.RootId == root) &&
            proposal.Candidate is { } candidate && candidate.Provider == reference.Provider && candidate.Id == reference.Id) == true;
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
        if (changed != 0) WakeMetadataSuggestions();
        return changed;
    }

    private const string EligibleMetadataSuggestions = """
         FROM metadata_suggestion s WHERE s.queued = 1
            AND EXISTS (SELECT 1 FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
                WHERE f.series_key = s.series_key AND NOT EXISTS(
                    SELECT 1 FROM series_metadata_binding binding WHERE binding.root_id = f.root_id AND binding.series_key = s.series_key)
                GROUP BY f.root_id HAVING COUNT(f.content_id) > 0 AND COUNT(DISTINCT (
                    SELECT cm.metadata_id FROM content_metadata cm WHERE cm.content_id = f.content_id)) = 0)
        """;

    public (MetadataWork? Work, long? RetryAt) NextMetadataSuggestion()
    {
        // Consume notifications covered by this read. A commit during or after
        // the read can leave a new notification for the subsequent wait.
        metadataSuggestionWake.Reader.TryRead(out _);
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = "SELECT s.series_key, s.title, s.revision, s.priority, s.lookup_state, s.candidates"
            + EligibleMetadataSuggestions + """

                AND (s.retry_at IS NULL OR s.retry_at <= $now)
            ORDER BY s.priority DESC, s.requested_at, s.series_key LIMIT 1;
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using (var rows = command.ExecuteReader())
        {
            if (rows.Read())
            {
                var title = rows.GetString(1);
                return (new(rows.GetString(0), DoujinFilename.LookupOverride(title) ?? title, rows.GetString(2), rows.GetBoolean(3),
                    ReadLookupState(ReadText(rows, 4)), ReadMetadataProposals(ReadText(rows, 5)) ?? []), null);
            }
        }

        command.CommandText = "SELECT MIN(s.retry_at)" + EligibleMetadataSuggestions + " AND s.retry_at > $now;";
        return (null, command.ExecuteScalar() as long?);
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


}
