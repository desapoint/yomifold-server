using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record AssociationSeries(string Id, string Title, string? AlternateTitle, string Kind, ProviderIdentity[] ProviderLinks, string[] AlternateTitles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RootId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SeriesKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasCover = false);
internal sealed record AssociationLocation(Guid RootId, string Folder, string RelativePath);
internal sealed record AssociationPreview(string? CurrentTitle, AssociationSeries Target, string SeriesKey, int Count,
    IReadOnlyList<AssociationLocation> Locations, string Revision);
internal sealed record AssociationScope(Guid Root, string FileId, string ContentId, string SeriesKey, string MetadataId);

internal sealed partial class LibraryStore
{
    private const string AssociationProviderLinks = "(SELECT json_group_array(json_object('Provider', provider, 'Id', external_id) ORDER BY provider) FROM series_metadata_provider WHERE series_id = m.id)";
    private const string AvailableAssociationSeries = """
         FROM series_metadata m WHERE (
            EXISTS(SELECT 1 FROM series_metadata_binding b JOIN library_folder folder ON folder.root_id = b.root_id WHERE b.metadata_id = m.id)
            OR EXISTS(SELECT 1 FROM content_metadata cm JOIN library_file f ON f.content_id = cm.content_id
                JOIN library_folder folder ON folder.root_id = f.root_id WHERE cm.metadata_id = m.id)
        )
        """;

    public CatalogPage<AssociationSeries> ReadAssociationSeries(string search, int offset, int limit, bool publishedOnly = false, string? provider = null, bool exact = false)
    {
        using var database = OpenDatabase();
        if (publishedOnly) ConfigureCatalogScan(database);
        RegisterTitleSearch(database);
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        var filter = $"""
             AND ($search = '' OR title_contains(m.title, $search) OR {AlternateTitleSearch("m")})
            """;
        if (publishedOnly)
        {
            var separator = search.IndexOf(':');
            var qualified = separator > 0 ? search[..separator].ToLowerInvariant() : null;
            if (qualified is not null && MetadataProviderSettings.Providers.Any(item => item.Id == qualified))
            {
                if (provider is not null && provider != qualified) return new(0, []);
                provider = qualified;
                search = search[(separator + 1)..].Trim();
                exact = true;
            }
            if (provider is null && Guid.TryParseExact(search, "D", out _)) provider = "mangadex";
            var identitySearch = exact || provider is not null && (search.All(char.IsAsciiDigit) || Guid.TryParseExact(search, "D", out _));
            if (identitySearch)
            {
                if (provider is null || ProviderIdentities.Normalize(provider, search) is not { } identity)
                    return new(0, []);
                filter = " AND m.id IN (SELECT series_id FROM series_metadata_provider WHERE provider = $provider AND external_id = $external)";
                command.Parameters.AddWithValue("$provider", identity.Provider);
                command.Parameters.AddWithValue("$external", identity.Id);
            }
            else
                filter = $"""
                     AND ($search = '' OR title_contains(m.title, $search) OR {AlternateTitleSearch("m")}
                        OR m.id IN (SELECT cm.metadata_id FROM library_file f JOIN content_metadata cm ON cm.content_id = f.content_id
                            WHERE f.series_title IS NOT NULL AND title_contains(f.series_title, $search)
                    """ + LibraryVisibility + "))";
            // Check visibility only for matching IDs. A visible file already establishes
            // the folder and content association required by AvailableAssociationSeries.
            filter += """
                 AND EXISTS (SELECT 1 FROM content_metadata cm JOIN library_file f ON f.content_id = cm.content_id
                    WHERE cm.metadata_id = m.id
                """ + LibraryVisibility + ")";
        }
        var candidates = publishedOnly ? " FROM series_metadata m WHERE 1 " : AvailableAssociationSeries;
        command.Parameters.AddWithValue("$search", search);
        // Materialize only sort keys and IDs once. Preserve totals for out-of-range pages.
        command.CommandText = $$"""
            WITH hits AS MATERIALIZED (SELECT m.id, m.title {{candidates}} {{filter}}),
            page AS (SELECT id FROM hits ORDER BY title COLLATE NOCASE, id LIMIT $limit OFFSET $offset),
            totals AS (SELECT count(*) AS n FROM hits)
            SELECT m.id, m.title, m.alternate_title, m.kind, {{AssociationProviderLinks}}, m.alternate_titles, totals.n
            FROM totals LEFT JOIN page ON 1 LEFT JOIN series_metadata m ON m.id = page.id
            ORDER BY m.title COLLATE NOCASE, m.id
            """;
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        var matches = new List<AssociationSeries>(limit);
        long total = 0;
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                total = rows.GetInt64(6);
                if (!rows.IsDBNull(0)) matches.Add(ReadAssociationSeries(rows));
            }
        if (publishedOnly && matches.Count > 0)
        {
            // Preserve the per-work cover preference and deterministic location tie-break.
            command.Parameters.AddWithValue("$works", JsonSerializer.Serialize(matches.Select(match => match.Id)));
            command.CommandText = """
                SELECT wanted.key, f.root_id, f.series_key,
                    EXISTS(SELECT 1 FROM series_cover_preference p WHERE p.series_id = cm.metadata_id)
                    OR EXISTS(SELECT 1 FROM library_series_cover c WHERE c.root_id = f.root_id AND c.series_key = f.series_key) AS has_cover
                FROM json_each($works) wanted JOIN content_metadata cm ON cm.metadata_id = wanted.value
                JOIN library_file f ON f.content_id = cm.content_id
                WHERE 1
                """ + LibraryVisibility + """
                 GROUP BY wanted.key, f.root_id, f.series_key
                 ORDER BY wanted.key, has_cover DESC, f.root_id, f.series_key
                """;
            using var row = command.ExecuteReader();
            while (row.Read())
            {
                var i = row.GetInt32(0);
                if (matches[i].RootId == null)
                    matches[i] = matches[i] with { RootId = row.GetGuid(1), SeriesKey = row.GetString(2), HasCover = row.GetBoolean(3) };
            }
        }
        return new(total, matches);
    }

    public AssociationPreview? PreviewAssociation(AssociationScope scope)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = AssociationCommand(database, transaction, scope);
        return ReadAssociation(command, scope)?.Preview;
    }

    public bool ApplyAssociation(AssociationScope scope, string revision)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = AssociationCommand(database, transaction, scope);
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM library_root WHERE state IN ('queued', 'scanning'))
                OR EXISTS(SELECT 1 FROM file_operation WHERE content_id = $content AND state IN ('applying', 'restoring'));
            """;
        if ((long)command.ExecuteScalar()! != 0 ||
            ReadAssociation(command, scope) is not { } plan || plan.Preview.Revision != revision)
            return false;

        command.Parameters.AddWithValue("$target", plan.Preview.SeriesKey);
        command.Parameters.AddWithValue("$targetId", plan.Preview.Target.Id);
        command.Parameters.AddWithValue("$title", plan.Preview.Target.Title);
        command.CommandText = """
            INSERT INTO content_metadata(content_id, metadata_id) VALUES ($content, $targetId)
            ON CONFLICT (content_id) DO UPDATE SET metadata_id = excluded.metadata_id;
            INSERT OR IGNORE INTO file_association_review(file_id, content_id)
            SELECT id, content_id FROM library_file WHERE content_id = $content AND root_id IN (SELECT root_id FROM library_folder);
            DELETE FROM import_file_split WHERE content_id = $content;
            UPDATE library_file SET series_key = $target, series_title = $title
            WHERE content_id = $content AND root_id IN (SELECT root_id FROM library_folder);
            """;
        command.ExecuteNonQuery();

        var affectedRoot = command.Parameters.Add("$affectedRoot", SqliteType.Text);
        var affectedSeries = command.Parameters.Add("$affectedSeries", SqliteType.Text);
        foreach (var (root, series) in plan.Groups)
        {
            affectedRoot.Value = root;
            affectedSeries.Value = series;
            command.CommandText = """
                DELETE FROM library_series_cover AS cover WHERE root_id = $affectedRoot AND series_key = $affectedSeries
                    AND NOT EXISTS(SELECT 1 FROM library_file f WHERE f.root_id = cover.root_id AND f.series_key = cover.series_key
                        AND (cover.archive_entry IS NULL OR f.relative_path = cover.relative_path));
                """;
            command.ExecuteNonQuery();
            RefreshManagedArchiveCover(database, transaction, root, series);
        }
        foreach (var root in plan.Groups.Select(group => group.Root).Distinct())
            RefreshManagedArchiveCover(database, transaction, root, plan.Preview.SeriesKey);

        using var reviewed = GroupCommand(database, transaction, scope.Root, plan.Preview.SeriesKey);
        PublishImportDecisions(reviewed, scope.FileId);
        RecordLibraryAdditions(command, "f.content_id = $content");
        RecordChapterIdentities(database, command, "SELECT DISTINCT work_key FROM chapter_location_work WHERE content_id = $content");
        CommitCoverChanges(transaction);
        return true;
    }

    private sealed record AssociationPlan(AssociationPreview Preview, IReadOnlySet<(Guid Root, string Series)> Groups);

    private static AssociationPlan? ReadAssociation(SqliteCommand command, AssociationScope scope)
    {
        command.CommandText = """
            SELECT previous.id, previous.title FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            LEFT JOIN content_metadata cm ON cm.content_id = f.content_id LEFT JOIN series_metadata previous ON previous.id = cm.metadata_id
            WHERE f.root_id = $root AND f.id = $file AND f.content_id = $content AND f.series_key = $series;
            """;
        string? previousId;
        string? previousTitle;
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read()) return null;
            previousId = ReadText(rows, 0);
            previousTitle = ReadText(rows, 1);
        }

        command.CommandText = $$"""
            SELECT m.id, m.title, m.alternate_title, m.kind, {{AssociationProviderLinks}}, m.alternate_titles, m.series_key, m.updated_at
            """ + AvailableAssociationSeries + " AND m.id = COALESCE((SELECT series_id FROM series_identity_alias WHERE previous_id = $metadata), $metadata);";
        AssociationSeries target;
        string key;
        string updated;
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read()) return null;
            target = ReadAssociationSeries(rows);
            key = rows.GetString(6);
            updated = rows.GetString(7);
        }

        command.Parameters.AddWithValue("$targetKey", key);
        command.Parameters.AddWithValue("$chosenId", target.Id);
        command.CommandText = """
            WITH affected AS (
                SELECT DISTINCT f.root_id FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
                WHERE f.content_id = $content
            )
            SELECT EXISTS(
                SELECT 1 FROM affected a JOIN series_metadata_binding b ON b.root_id = a.root_id
                WHERE b.series_key = $targetKey AND b.metadata_id <> $chosenId
                UNION ALL
                SELECT 1 FROM affected a JOIN library_file f ON f.root_id = a.root_id JOIN content_metadata cm ON cm.content_id = f.content_id
                WHERE f.series_key = $targetKey AND f.content_id <> $content AND cm.metadata_id <> $chosenId
            );
            """;
        if ((long)command.ExecuteScalar()! != 0) return null;

        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { scope, previousId, previousTitle, key, updated }));
        command.CommandText = """
            SELECT f.root_id, f.id, f.series_key, f.relative_path, COALESCE(NULLIF(folder.name, ''), folder.path)
            FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.content_id = $content
            ORDER BY (f.root_id = $root AND f.id = $file) DESC, f.root_id, f.relative_path, f.id;
            """;
        var locations = new List<AssociationLocation>();
        var groups = new HashSet<(Guid, string)>();
        var count = 0;
        using var aliases = command.ExecuteReader();
        while (aliases.Read())
        {
            var root = aliases.GetGuid(0);
            var series = aliases.GetString(2);
            var location = new AssociationLocation(root, aliases.GetString(4), aliases.GetString(3));
            groups.Add((root, series));
            if (locations.Count < 8) locations.Add(location);
            count++;
            fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { location, File = aliases.GetString(1), series }));
        }

        return new(new(previousTitle, target, key, count, locations, Convert.ToHexStringLower(fingerprint.GetHashAndReset())), groups);
    }

    private static SqliteCommand AssociationCommand(SqliteConnection database, SqliteTransaction transaction, AssociationScope scope)
    {
        var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", scope.Root);
        command.Parameters.AddWithValue("$file", scope.FileId);
        command.Parameters.AddWithValue("$content", scope.ContentId);
        command.Parameters.AddWithValue("$series", scope.SeriesKey);
        command.Parameters.AddWithValue("$metadata", scope.MetadataId);
        return command;
    }

    private static AssociationSeries ReadAssociationSeries(SqliteDataReader rows) =>
        new(rows.GetString(0), rows.GetString(1), ReadText(rows, 2), rows.GetString(3), JsonSerializer.Deserialize<ProviderIdentity[]>(rows.GetString(4)) ?? [], ReadAlternateTitles(rows, 5));
}
