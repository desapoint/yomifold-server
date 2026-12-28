using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

// A Library destination is not a metadata provider or a provider review token.
internal sealed record LibraryMatchCandidate(string Id, string Title, string Kind, ProviderIdentity[] ProviderLinks,
    string[] AlternateTitles, Guid RootId, string SeriesKey, bool HasCover, string Evidence, bool Preferred);

internal sealed partial class LibraryStore
{
    private sealed record LibraryMatchInput(string LocalKey, string Title, CatalogMetadataMatch[] Evidence, bool LocalEvidencePending);

    // Reuse Import ranking without inventing local file evidence for a remote selection.
    internal static LibraryMatchCandidate[] SourceLibraryMatches(SqliteConnection database, SqliteTransaction transaction, string title)
    {
        var index = ReadPageLibraryMatchIndex(database, transaction, [new LibraryMatchInput("", title, [], false)]);
        return ResolveLibraryMatches(index, null, title, [], false);
    }

    private sealed class LibraryMatchIndex
    {
        internal readonly Dictionary<string, AssociationSeries> Works = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, (Guid Root, string Key, bool HasCover)> Locations = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, HashSet<string>> Titles = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, HashSet<string>> Canonical = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> LocalCanonical = new(StringComparer.Ordinal);
        internal readonly Dictionary<ProviderIdentity, string> Owners = new();

        internal void AddTitle(string? title, string id)
        {
            if (string.IsNullOrWhiteSpace(title)) return;
            var key = SeriesSuggestions.Normalize(title);
            if (key.Length == 0) return;
            if (!Titles.TryGetValue(key, out var works)) Titles[key] = works = new(StringComparer.Ordinal);
            works.Add(id);
        }

        internal HashSet<string> MatchTitle(string? title)
        {
            var key = string.IsNullOrWhiteSpace(title) ? "" : SeriesSuggestions.Normalize(title);
            return Titles.TryGetValue(key, out var ids) ? ids : [];
        }

        internal LibraryMatchCandidate Candidate(string id, string reason, bool preferred)
        {
            var work = Works[id];
            var location = Locations[id];
            return new(work.Id, work.Title, work.Kind, work.ProviderLinks, work.AlternateTitles,
                location.Root, location.Key, location.HasCover, reason, preferred);
        }
    }

    private const string LibraryMatchWorks = "SELECT m.id, m.title, m.alternate_title, m.kind, " + AssociationProviderLinks +
        ", m.alternate_titles, alias.work_id FROM series_metadata m LEFT JOIN catalog_work_alias alias ON alias.work_key = m.id";

    private static string LibraryMatchLocations(string from) => $$"""
        SELECT cm.metadata_id, f.root_id, f.series_key, MIN(f.series_title),
            EXISTS(SELECT 1 FROM series_cover_preference p WHERE p.series_id = cm.metadata_id)
            OR EXISTS(SELECT 1 FROM library_series_cover c WHERE c.root_id = f.root_id AND c.series_key = f.series_key) AS has_cover
        FROM {{from}} WHERE 1 {{LibraryVisibility}}
        GROUP BY cm.metadata_id, f.root_id, f.series_key
        ORDER BY has_cover DESC, f.root_id, f.series_key;
        """;

    // Queue processing can reuse the full index across its unresolved series.
    private static LibraryMatchIndex ReadLibraryMatchIndex(SqliteConnection database, SqliteTransaction transaction)
    {
        var index = new LibraryMatchIndex();
        using var lookup = database.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = LibraryMatchWorks + " WHERE m.id IN (" + PublishedAssociationWorks + ");";
        ReadLibraryMatchWorks(lookup, index);
        lookup.CommandText = LibraryMatchLocations("library_file f JOIN content_metadata cm ON cm.content_id = f.content_id");
        ReadLibraryMatchLocations(lookup, index);
        // Keep ownership of unpublished works too: a title match must not hide a
        // contradictory identity that is already assigned elsewhere.
        lookup.CommandText = "SELECT provider, external_id, series_id FROM series_metadata_provider;";
        ReadLibraryMatchOwners(lookup, index);
        return index;
    }

    private static LibraryMatchIndex ReadPageLibraryMatchIndex(SqliteConnection database, SqliteTransaction transaction, LibraryMatchInput[] page)
    {
        var index = new LibraryMatchIndex();
        if (page.Length == 0) return index;
        using var lookup = database.CreateCommand();
        lookup.Transaction = transaction;
        lookup.Parameters.AddWithValue("$localKeys", JsonSerializer.Serialize(page.Select(input => input.LocalKey).Distinct()));
        lookup.CommandText = """
            SELECT alias.work_key, alias.work_id FROM json_each($localKeys) requested
            CROSS JOIN catalog_work_alias alias ON alias.work_key = requested.value;
            """;
        using (var rows = lookup.ExecuteReader())
            while (rows.Read()) index.LocalCanonical.Add(rows.GetString(0), rows.GetString(1));

        var evidence = page.SelectMany(input => input.Evidence).ToArray();
        var providerIds = evidence.Where(item => !MetadataProviderCapabilities.IsEmbedded(item.Provider))
            .SelectMany(MetadataCandidateGroups.Identities).Distinct();
        lookup.Parameters.AddWithValue("$providerIds", JsonSerializer.Serialize(providerIds));
        lookup.CommandText = """
            SELECT link.provider, link.external_id, link.series_id FROM json_each($providerIds) requested
            CROSS JOIN series_metadata_provider link
                ON link.provider = (requested.value ->> '$.Provider') AND link.external_id = (requested.value ->> '$.Id');
            """;
        ReadLibraryMatchOwners(lookup, index);

        // Embedded titles also participate in the resolver's contradiction check.
        var titles = page.Select(input => DoujinFilename.LookupOverride(input.Title) ?? input.Title)
            .Concat(evidence.Where(item => MetadataProviderCapabilities.IsEmbedded(item.Provider))
                .SelectMany(item => item.Metadata.AlternateTitles.Prepend(item.Metadata.Title)))
            .Select(SeriesSuggestions.Normalize).Where(title => title.Length > 0).ToHashSet(StringComparer.Ordinal);
        var titleHits = new Dictionary<string, bool>(StringComparer.Ordinal);
        var fileTitleHits = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool TitleHit(string? title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            if (!titleHits.TryGetValue(title, out var hit)) titleHits[title] = hit = titles.Contains(SeriesSuggestions.Normalize(title));
            return hit;
        }
        bool FileTitleHit(string? title)
        {
            if (title is null) return false;
            if (!fileTitleHits.TryGetValue(title, out var hit)) fileTitleHits[title] = hit = TitleHit(title) || TitleHit(DoujinFilename.LookupOverride(title));
            return hit;
        }
        database.CreateFunction<string?, bool>("library_match_title", TitleHit, isDeterministic: true);
        database.CreateFunction<string?, bool>("library_match_file_title", FileTitleHit, isDeterministic: true);
        lookup.Parameters.AddWithValue("$canonicalIds", JsonSerializer.Serialize(index.LocalCanonical.Values.Distinct()));
        lookup.Parameters.AddWithValue("$linkedWorks", JsonSerializer.Serialize(index.Owners.Values.Distinct()));
        // File titles are a prefilter. The published-location query below still
        // computes the original grouped title across every file for each candidate.
        lookup.CommandText = """
            SELECT m.id FROM series_metadata m WHERE library_match_title(m.title) OR library_match_title(m.alternate_title)
                OR EXISTS(SELECT 1 FROM json_each(m.alternate_titles) alias WHERE library_match_title(alias.value))
            UNION
            SELECT cm.metadata_id FROM library_file f CROSS JOIN content_metadata cm ON cm.content_id = f.content_id
                WHERE f.content_id IS NOT NULL AND library_match_file_title(f.series_title)
            UNION
            SELECT alias.work_key FROM json_each($canonicalIds) requested
                CROSS JOIN catalog_work_alias alias ON alias.work_id = requested.value
            UNION
            SELECT value FROM json_each($linkedWorks);
            """;
        var candidateIds = new List<string>();
        using (var rows = lookup.ExecuteReader())
            while (rows.Read()) candidateIds.Add(rows.GetString(0));
        if (candidateIds.Count == 0) return index;

        lookup.Parameters.AddWithValue("$candidateIds", JsonSerializer.Serialize(candidateIds));
        lookup.CommandText = LibraryMatchLocations("""
            json_each($candidateIds) candidate
            CROSS JOIN content_metadata cm ON cm.metadata_id = candidate.value
            CROSS JOIN library_file f ON f.content_id = cm.content_id
            """);
        ReadLibraryMatchLocations(lookup, index);
        lookup.Parameters.AddWithValue("$publishedIds", JsonSerializer.Serialize(index.Locations.Keys));
        lookup.CommandText = LibraryMatchWorks + " WHERE m.id IN (SELECT value FROM json_each($publishedIds));";
        ReadLibraryMatchWorks(lookup, index);
        return index;
    }

    private static void ReadLibraryMatchOwners(SqliteCommand lookup, LibraryMatchIndex index)
    {
        using var rows = lookup.ExecuteReader();
        while (rows.Read()) index.Owners[new(rows.GetString(0), rows.GetString(1))] = rows.GetString(2);
    }

    private static void ReadLibraryMatchWorks(SqliteCommand lookup, LibraryMatchIndex index)
    {
        using var rows = lookup.ExecuteReader();
        while (rows.Read())
        {
            var work = ReadAssociationSeries(rows);
            index.Works.Add(work.Id, work);
            index.AddTitle(work.Title, work.Id);
            index.AddTitle(work.AlternateTitle, work.Id);
            foreach (var title in work.AlternateTitles) index.AddTitle(title, work.Id);
            if (ReadText(rows, 6) is { } canonical)
            {
                if (!index.Canonical.TryGetValue(canonical, out var ids)) index.Canonical[canonical] = ids = new(StringComparer.Ordinal);
                ids.Add(work.Id);
            }
        }
    }

    private static void ReadLibraryMatchLocations(SqliteCommand lookup, LibraryMatchIndex index)
    {
        using var rows = lookup.ExecuteReader();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            index.Locations.TryAdd(id, (rows.GetGuid(1), rows.GetString(2), rows.GetBoolean(4)));
            var title = ReadText(rows, 3);
            index.AddTitle(title, id);
            if (title is not null) index.AddTitle(DoujinFilename.LookupOverride(title), id);
        }
    }

    private static string LibraryMatchLocalKey(Guid root, string key) => root.ToString("D").ToLowerInvariant() + "/" + key;

    private static LibraryMatchCandidate[] ResolveLibraryMatches(SqliteConnection database, SqliteTransaction transaction,
        LibraryMatchIndex index, Guid root, string key, string title, CatalogMetadataMatch[] evidence, bool localEvidencePending = false)
    {
        if (index.Works.Count == 0) return [];
        using var lookup = database.CreateCommand();
        lookup.Transaction = transaction;
        lookup.Parameters.AddWithValue("$local", LibraryMatchLocalKey(root, key));
        lookup.CommandText = "SELECT work_id FROM catalog_work_alias WHERE work_key = $local;";
        return ResolveLibraryMatches(index, lookup.ExecuteScalar() as string, title, evidence, localEvidencePending);
    }

    private static LibraryMatchCandidate[] ResolveLibraryMatches(LibraryMatchIndex index, string? canonical,
        string title, CatalogMetadataMatch[] evidence, bool localEvidencePending)
    {
        if (index.Works.Count == 0) return [];
        var titleIds = index.MatchTitle(DoujinFilename.LookupOverride(title) ?? title);
        HashSet<string> canonicalIds = canonical is not null && index.Canonical.TryGetValue(canonical, out var canonicalWorks) ? canonicalWorks : [];
        var exactGroups = MetadataCandidateGroups.Group(evidence.Where(item => !MetadataProviderCapabilities.IsEmbedded(item.Provider) &&
            MetadataProposal.MatchTitle(item.Metadata, title) is not null).ToArray());
        var identityIds = new HashSet<string>(StringComparer.Ordinal);
        var conflictingEvidence = false;
        foreach (var group in exactGroups)
        {
            var links = group.Members.SelectMany(MetadataCandidateGroups.Identities).Distinct().ToArray();
            var owners = links.Select(link => index.Owners.GetValueOrDefault(link)).OfType<string>().Distinct().ToArray();
            if (owners.Length > 1 || owners.Any(owner => !index.Works.ContainsKey(owner)))
                conflictingEvidence = true;
            foreach (var owner in owners.Where(index.Works.ContainsKey))
            {
                identityIds.Add(owner);
                if (!MetadataCandidateGroups.Compatible(index.Works[owner].ProviderLinks.Concat(links)))
                    conflictingEvidence = true;
            }
        }

        var candidates = canonicalIds.Concat(identityIds).Concat(titleIds).Distinct().ToArray();
        var strongest = canonicalIds.Count > 0 ? canonicalIds : identityIds.Count > 0 ? identityIds : titleIds;
        var preferred = strongest.Count == 1 ? strongest.Single() : null;
        if (preferred is not null)
        {
            if (conflictingEvidence || canonicalIds.Count > 0 && identityIds.Any(id => id != preferred) ||
                canonicalIds.Count == 0 && exactGroups.Length > 1)
                preferred = null;
            else if (exactGroups.Any(group => !MetadataCandidateGroups.Compatible(index.Works[preferred].ProviderLinks
                .Concat(group.Members.SelectMany(MetadataCandidateGroups.Identities)))))
                preferred = null;
            else if (localEvidencePending || evidence.Where(item => MetadataProviderCapabilities.IsEmbedded(item.Provider)).Any(item =>
            {
                // Author/genre-only embedded metadata is not contradictory title evidence.
                var titles = item.Metadata.AlternateTitles.Prepend(item.Metadata.Title)
                    .Where(value => !string.IsNullOrWhiteSpace(value) && SeriesSuggestions.Normalize(value).Length != 0).ToArray();
                return titles.Length > 0 && !titles.Any(value => index.MatchTitle(value).Contains(preferred));
            }))
                preferred = null;
        }
        return candidates.OrderBy(id => id == preferred ? 0 : canonicalIds.Contains(id) ? 1 : identityIds.Contains(id) ? 2 : 3)
            .ThenBy(id => index.Works[id].Title, StringComparer.OrdinalIgnoreCase).ThenBy(id => id, StringComparer.Ordinal)
            .Select(id => index.Candidate(id, canonicalIds.Contains(id) ? "Known work identity" :
                identityIds.Contains(id) ? "Matching provider identity" : "Matching saved or local title", id == preferred)).ToArray();
    }

    private static bool LocalEvidencePending(MetadataProviderPreference[] preferences, Guid root, string archiveEvidence,
        Dictionary<string, MetadataLookupState> state)
    {
        if (archiveEvidence == "[]") return false;
        return preferences.Where(provider => MetadataProviderCapabilities.IsEmbedded(provider.Id)).Any(provider =>
            !state.TryGetValue(MetadataLookupTarget.KeyFor(provider.Id, root), out var local) ||
            local.Evidence != archiveEvidence || !local.Complete || local.Failed);
    }
}
