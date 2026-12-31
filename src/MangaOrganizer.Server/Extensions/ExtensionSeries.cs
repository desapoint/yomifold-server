using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record SavedSourceLink(string WorkId, string Title, string Package, string SourceId, string RemoteId, string? Language = null, Guid? Reader = null, bool ReaderReview = false);
internal sealed record SavedSourcePage(IReadOnlyList<SavedSourceLink> Items, bool HasNext, string? Summary = null, string? Status = null);

internal sealed partial class NativeExtensionStore
{
    private static MetadataFieldOrigin ExtensionOrigin(BrowseOption option, ExtensionSelection selected)
    {
        var language = option.ResultLanguages?.Contains(selected.RemoteId) == true ? selected.RemoteId : option.Language;
        return new("extension", DateTimeOffset.UtcNow, System.Text.Json.JsonSerializer.Serialize(
            new { option.Name, Language = language, selected.Source, selected.RemoteId }));
    }

    internal Task<WorkChoice> AddSeriesAsync(AddSeriesRequest request, CancellationToken token, SourceCoverRequest? artwork = null) => MutateAsync(async () =>
    {
        if (!request.ConfirmNew) throw new NativeExtensionFailure(400, "Confirm new series creation.");
        var hit = Selection(request.Selection);
        var selected = hit.Selection;
        var option = RequireOption(selected.Source, true);
        SeriesMetadata? review = null;
        if (request.Edited is { } fields)
        {
            if (request.IncludeMetadata || fields.Cover != null || fields.ReviewFiles != null || fields.ProviderReview != null ||
                fields.ProviderLinks != null || fields.ReleaseBatch != null || fields.FieldReviews != null || fields.ClearMetadata ||
                fields.Genres is { Length: > 100 } || fields.Genres?.Any(g => g?.Trim() is not { Length: > 0 and <= 100 } name ||
                    name.Any(char.IsControl)) == true || MetadataEndpoints.ValidateFields(fields, out var valid, out var tags) != null ||
                valid.Title.Any(char.IsControl))
                throw new NativeExtensionFailure(400, "Review the series metadata.");
            review = valid with { ManualTags = tags };
            if (fields.Genres != null || fields.PublicationFacts != null)
                review = MetadataRefreshPlan.WithEditableDetails(review, fields.Genres?.Select(g => g!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), fields.PublicationFacts);
            review = SeriesStaff.PrepareWrite(null, review);
        }
        var title = review?.Title ?? hit.Title.Trim();
        var normalized = SeriesSuggestions.Normalize(title);
        if (normalized.Length == 0 || title.Length > 256)
            throw new NativeExtensionFailure(400, "Choose an existing series for this source title.");
        var names = (review?.AlternateTitles ?? []).Append(hit.Title).Append(title)
            .Select(SeriesSuggestions.Normalize).Where(value => value.Length != 0).ToHashSet(StringComparer.Ordinal);
        var cover = await DownloadSourceCover(artwork, discovery?.Artwork, selected, hit.Metadata?.Cover, token);
        RequireOption(selected.Source, true);
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var existing = Command(db, tx, """
            SELECT work_id FROM extension_work_link
            WHERE package_name=$pkg AND signer=$signer AND remote_id=$remote
                AND (source_id=$source OR package_name=$mangadex) LIMIT 1
            """, ("$pkg", selected.Source.Package), ("$signer", selected.Source.Signer),
            ("$remote", selected.RemoteId), ("$source", selected.Source.SourceId), ("$mangadex", MangaDexDiscovery.Package));
        if (existing.ExecuteScalar() != null) throw new NativeExtensionFailure(409, "Review the existing source link.");
        // Only on explicit creation. Never merge based on a title or change a local file binding.
        using (var check = Command(db, tx, """
            SELECT title FROM series_metadata
            UNION ALL SELECT alternate_title FROM series_metadata WHERE alternate_title IS NOT NULL
            UNION ALL SELECT j.value FROM series_metadata m, json_each(m.alternate_titles) j WHERE j.type='text'
            UNION ALL SELECT DISTINCT series_title FROM library_file WHERE series_title IS NOT NULL AND series_key IS NOT NULL
            """))
        using (var reader = check.ExecuteReader())
        {
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (names.Contains(SeriesSuggestions.Normalize(reader.GetString(0))))
                    throw new NativeExtensionFailure(409, "A matching title exists. Review the library matches.");
            }
        }
        var proposed = request.IncludeMetadata ? hit.Metadata : null;
        var summary = proposed?.Description is { Length: > 0 and <= 4096 } text ? text : null;
        var status = proposed?.Status is { Length: > 0 and <= 40 } value ? value : null;
        review ??= new SeriesMetadata(title, "manga", null, summary, status, null, null, null);
        // Attribute only exact retained values. Client-supplied provenance never enters the record.
        var origins = MetadataRefreshPlan.TrackWrite(null, review);
        var origin = ExtensionOrigin(option, selected);
        if (review.Title == hit.Title) origins["title"] = origin;
        if (review.Summary != null && review.Summary == hit.Metadata?.Description) origins["summary"] = origin;
        if (review.Status != null && review.Status == hit.Metadata?.Status) origins["status"] = origin;
        if (cover != null) origins["cover"] = origin;
        review = review with { FieldOrigins = origins };
        var metadata = Guid.NewGuid().ToString("N");
        var work = Guid.NewGuid().ToString("N");
        using (var row = Command(db, tx, "", ("$series", "extension/" + metadata)))
            LibraryStore.WriteMetadataRow(row, review,
                metadata, DateTimeOffset.UtcNow);
        Execute(db, tx, """
            INSERT INTO catalog_work(id,first_key) VALUES($work,$metadata);
            INSERT INTO catalog_work_alias(work_key,work_id) VALUES($metadata,$work);
            """, ("$metadata", metadata), ("$work", work));
        if (ExtensionWorkLinks.Attach(tx, work, selected).Outcome != WorkLinkOutcome.Added)
            throw new NativeExtensionFailure(409, "Source entry changed. Search again.");
        if (cover != null) SaveSourceCover(tx, metadata, cover);
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new WorkChoice(work, title);
    }, token);

    internal SavedSourcePage SourceSeries(int page, string? query, string? work = null, Guid? reviewOwner = null)
    {
        const int size = 30;
        if (page is < 1 or > 100000 || query?.Length > 256 || work != null && !Guid.TryParseExact(work, "N", out _))
            throw new NativeExtensionFailure(400, "Invalid page or title.");
        using var db = Open();
        string? summary = null, status = null;
        if (work != null)
        {
            using var details = Command(db, null, """
                SELECT m.summary,m.status FROM catalog_work_alias a JOIN series_metadata m ON a.work_key=m.id
                WHERE a.work_id=$work AND m.series_key='extension/'||m.id
                AND EXISTS (SELECT 1 FROM extension_work_link l LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
                            WHERE coalesce(r.work_id,l.work_id)=$work)
                ORDER BY m.id LIMIT 1
                """, ("$work", work));
            using var row = details.ExecuteReader();
            if (row.Read())
            {
                summary = row.IsDBNull(0) ? null : row.GetString(0);
                status = row.IsDBNull(1) ? null : row.GetString(1);
            }
        }
        using var command = Command(db, null, """
            WITH links AS (
                SELECT coalesce(r.work_id,l.work_id) AS work, l.package_name,l.source_id,l.remote_id,l.signer,l.package_sha256
                FROM extension_work_link l LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
            ), titled AS (
                SELECT work,package_name,source_id,remote_id,signer,package_sha256,coalesce(
                    (SELECT min(m.title) FROM catalog_work_alias a JOIN series_metadata m ON m.id=a.work_key
                        WHERE a.work_id=links.work),
                    (SELECT min(f.series_title) FROM catalog_work_alias a JOIN library_file f
                        ON a.work_key=lower(f.root_id)||'/'||f.series_key WHERE a.work_id=links.work),
                    'Unavailable series') AS title
                FROM links
                WHERE $reviewOwner IS NULL OR EXISTS (
                    SELECT 1 FROM extension_episode_destination d
                    JOIN extension_transfer_review q ON q.decision_id=d.decision_id AND q.owner_id=d.owner_id
                    WHERE d.owner_id=$reviewOwner AND d.package_name=links.package_name
                      AND d.source_id=links.source_id AND d.remote_id=links.remote_id)
            )
            SELECT work,title,package_name,source_id,remote_id,
                (SELECT j.value ->> '$.language' FROM native_extension_installed i,json_each(i.sources_json) j
                 WHERE i.package_name=titled.package_name AND i.signer=titled.signer AND j.value ->> '$.id'=titled.source_id), signer, package_sha256
            FROM titled
            WHERE ($work IS NULL OR work=$work) AND instr(lower(title),lower($query))>0
            ORDER BY title COLLATE NOCASE,work,package_name,source_id,remote_id LIMIT $limit OFFSET $offset
            """, ("$reviewOwner", (object?)reviewOwner ?? DBNull.Value),
            ("$work", (object?)work ?? DBNull.Value), ("$query",query?.Trim() ?? ""), ("$limit",size+1), ("$offset",(page-1)*size));
        // Resolve only packages present on the requested detail page. Never probe a
        // provider or allocate reader sessions for the paginated Library list.
        var readers = new Dictionary<string,BrowseOption[]>();
        bool issueReaders = work != null && Enabled;
        using var reader = command.ExecuteReader();
        List<SavedSourceLink> items = [];
        while (reader.Read())
        {
            if (items.Count == size) return new(items, true, summary, status);
            var remote = reader.GetString(4);
            Guid? ticket = null;
            var package = reader.GetString(2);
            if (issueReaders && !readers.ContainsKey(package))
                readers[package] = FindInstalled(db,package) is { } installed
                    ? Options(installed).Where(x => x.Isolated && x.DirectReading).ToArray() : [];
            if (readers.TryGetValue(package,out var candidates) && candidates.FirstOrDefault(x =>
                x.ResultLanguages?.Contains(remote) == true && x.Identity ==
                    new DiscoverySource(package,reader.GetString(6),reader.GetString(3),reader.GetString(7))) is { } direct)
            {
                ticket = Guid.NewGuid();
                selections.Set(ticket.Value, new LinkedReading(new(direct.Identity, remote), reader.GetString(0)), new MemoryCacheEntryOptions()
                    .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
            }
            bool review = false;
            if (ticket == null && issueReaders && !reader.IsDBNull(6) && !reader.IsDBNull(7))
            {
                var hit = new ExtensionSelection(new(package, reader.GetString(6), reader.GetString(3), reader.GetString(7)), remote);
                if (ReaderProfileFor(hit) != null)
                {
                    review = true;
                    ticket = Guid.NewGuid();
                    selections.Set(ticket.Value, new LinkedReading(hit, reader.GetString(0)), new MemoryCacheEntryOptions()
                        .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
                }
            }
            items.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), remote,
                reader.IsDBNull(5) ? null : reader.GetString(5), ticket, review));
        }
        return new(items, false, summary, status);
    }
}
