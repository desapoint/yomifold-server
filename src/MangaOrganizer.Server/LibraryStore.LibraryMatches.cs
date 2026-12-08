using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

// A Library destination is not a metadata provider or a provider review token.
internal sealed record LibraryMatchCandidate(string Id, string Title, string Kind, ProviderIdentity[] ProviderLinks,
    string[] AlternateTitles, Guid RootId, string SeriesKey, bool HasCover, string Evidence, bool Preferred);

internal sealed partial class LibraryStore
{
    private sealed class LibraryMatchIndex
    {
        internal readonly Dictionary<string, AssociationSeries> Works = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, (Guid Root, string Key, bool HasCover)> Locations = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, HashSet<string>> Titles = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, HashSet<string>> Canonical = new(StringComparer.Ordinal);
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

    // Build once for a catalog page or queue transaction, not once per title.
    private static LibraryMatchIndex ReadLibraryMatchIndex(SqliteConnection database, SqliteTransaction transaction)
    {
        var index = new LibraryMatchIndex();
        using var lookup = database.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = "SELECT m.id, m.title, m.alternate_title, m.kind, " + AssociationProviderLinks +
            ", m.alternate_titles, alias.work_id FROM series_metadata m LEFT JOIN catalog_work_alias alias ON alias.work_key = m.id WHERE m.id IN (" + PublishedAssociationWorks + ");";
        using (var rows = lookup.ExecuteReader())
        {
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
        lookup.CommandText = """
            SELECT cm.metadata_id, f.root_id, f.series_key, MIN(f.series_title),
                EXISTS(SELECT 1 FROM series_cover_preference p WHERE p.series_id = cm.metadata_id)
                OR EXISTS(SELECT 1 FROM library_series_cover c WHERE c.root_id = f.root_id AND c.series_key = f.series_key) AS has_cover
            FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id WHERE 1
            """ + LibraryVisibility + """
             GROUP BY cm.metadata_id, f.root_id, f.series_key
             ORDER BY has_cover DESC, f.root_id, f.series_key;
            """;
        using (var rows = lookup.ExecuteReader())
            while (rows.Read())
            {
                var id = rows.GetString(0);
                index.Locations.TryAdd(id, (rows.GetGuid(1), rows.GetString(2), rows.GetBoolean(4)));
                var title = ReadText(rows, 3);
                index.AddTitle(title, id);
                if (title is not null) index.AddTitle(DoujinFilename.LookupOverride(title), id);
            }
        // Keep ownership of unpublished works too: a title match must not hide a
        // contradictory identity that is already assigned elsewhere.
        lookup.CommandText = "SELECT provider, external_id, series_id FROM series_metadata_provider;";
        using (var rows = lookup.ExecuteReader())
            while (rows.Read()) index.Owners[new(rows.GetString(0), rows.GetString(1))] = rows.GetString(2);
        return index;
    }

    private static LibraryMatchCandidate[] ResolveLibraryMatches(SqliteConnection database, SqliteTransaction transaction,
        LibraryMatchIndex index, Guid root, string key, string title, CatalogMetadataMatch[] evidence, bool localEvidencePending = false)
    {
        if (index.Works.Count == 0) return [];
        var titleIds = index.MatchTitle(DoujinFilename.LookupOverride(title) ?? title);
        using var lookup = database.CreateCommand();
        lookup.Transaction = transaction;
        lookup.Parameters.AddWithValue("$local", root.ToString("D").ToLowerInvariant() + "/" + key);
        lookup.CommandText = "SELECT work_id FROM catalog_work_alias WHERE work_key = $local;";
        var canonical = lookup.ExecuteScalar() as string;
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
