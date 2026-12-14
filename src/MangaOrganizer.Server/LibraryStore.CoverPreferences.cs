using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record SeriesCoverCandidate(string Id, string Label);
internal sealed record SeriesCoverChoices(long Total, IReadOnlyList<SeriesCoverCandidate> Items, string? PreferredLabel,
    string? PreferredCandidateId, bool HasLocalCover, bool HasMetadata,
    SeriesCoverCandidate? GuessedCover, SeriesCoverCandidate? ReleaseCover);
internal sealed record SeriesCoverPicture(byte[]? Data, string? ProviderUrl, string? Label = null, byte[]? SourceSha256 = null,
    string? Provider = null, string? ETag = null, bool NeedsThumbnail = false);
internal sealed record PreparedSeriesCover(string? CandidateId, SeriesCoverPicture? Picture, MetadataFieldOrigin? Origin = null);

internal sealed partial class LibraryStore
{
    private static SeriesCoverPicture? ReadPreferredCover(SqliteCommand command, string? metadataId = null, string[]? knownTags = null,
        bool thumbnail = false)
    {
        command.CommandText = $"SELECT {CoverCache.SelectRendition(command, "pref", knownTags, thumbnail)}, pref.provider_url, pref.label, pref.thumbnail_etag IS NULL " +
            "FROM series_cover_preference pref WHERE pref.series_id = " + (metadataId ?? MetadataIdForGroup);
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;

        var data = rows.IsDBNull(0) ? null : rows.GetFieldValue<byte[]>(0);
        var artwork = ProviderArtworkUrls.Resolve(ReadText(rows, 2));
        var etag = ReadText(rows, 1);
        return data is null && artwork is null && etag is null ? null :
            new(data, artwork?.Url, rows.GetString(3), Provider: artwork?.Provider, ETag: etag, NeedsThumbnail: thumbnail && rows.GetBoolean(4));
    }

    private static string CoverCandidates(bool published) => "WITH linked_files AS MATERIALIZED (" + """
            SELECT f.id, f.root_id, f.series_key, f.relative_path, f.content_id
            FROM content_metadata cm JOIN library_file f ON f.content_id = cm.content_id
            JOIN series_metadata m ON m.id = cm.metadata_id AND
        """ + " " + LinkedSeriesScope("f", "m") + """
             JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE cm.metadata_id =
        """ + " " + MetadataIdForGroup + (published ? " AND folder.kind IN ('library', 'both')" : "") + """
            UNION
            SELECT f.id, f.root_id, f.series_key, f.relative_path, f.content_id FROM library_file f
            WHERE f.root_id = $root AND
        """ + " " + GroupSeriesKeys + SeriesVisibility(published) + """
        ), sources AS (
            SELECT art.image_sha, f.relative_path AS label
            FROM linked_files f JOIN library_content content ON content.id = f.content_id
            JOIN artwork.archive_cover art ON art.archive_sha = content.sha256
            UNION ALL
            SELECT f.image_sha, f.relative_path FROM artwork.folder_cover f
            WHERE EXISTS (SELECT 1 FROM linked_files linked WHERE linked.root_id = f.root_id
                AND linked.series_key = f.series_key)
        """ + (published ? "" : """
            UNION ALL
            SELECT cover.sha256, cover.relative_path FROM library_series_cover cover
            WHERE cover.root_id = $root AND cover.series_key = $series
        """) + """
        ), candidates AS (
            SELECT s.image_sha, MIN(s.label) AS label FROM sources s JOIN artwork.image image ON image.sha256 = s.image_sha
            GROUP BY s.image_sha
        )
        """;

    public SeriesCoverChoices? ReadCoverChoices(Guid root, string seriesKey, bool published, int offset, int limit, string? fileId)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        if (!GroupExists(command, published)) return null;

        var preferred = ReadPreferredCover(command);
        var metadata = ReadMetadata(command);
        var candidates = CoverCandidates(published);
        var automatic = ReadAutomaticSeriesCover(command, published);
        command.Parameters.AddWithValue("$automaticCover", (object?)automatic?.Sha256 ?? DBNull.Value);
        SeriesCoverCandidate? guessedCover = null;
        if (automatic is not null)
        {
            command.CommandText = candidates + " SELECT lower(hex(image_sha)) FROM candidates WHERE image_sha = $automaticCover;";
            if (command.ExecuteScalar() is string id) guessedCover = new(id, automatic.RelativePath);
        }

        string? preferredCandidateId = null;
        if (preferred is { Data: not null, Label: not "Uploaded image" })
        {
            command.CommandText = candidates + """
                 SELECT lower(hex(c.image_sha)) FROM candidates c JOIN artwork.image i ON i.sha256 = c.image_sha
                 WHERE c.label = $preferredLabel AND i.data = $preferredData ORDER BY c.image_sha LIMIT 1;
                """;
            command.Parameters.AddWithValue("$preferredLabel", preferred.Label);
            command.Parameters.AddWithValue("$preferredData", preferred.Data);
            preferredCandidateId = command.ExecuteScalar() as string;
        }

        SeriesCoverCandidate? releaseCover = null;
        if (fileId is not null)
        {
            command.CommandText = candidates + """
                 SELECT lower(hex(c.image_sha)), c.label FROM linked_files f
                 JOIN library_content content ON content.id = f.content_id
                 JOIN artwork.archive_cover art ON art.archive_sha = content.sha256
                 JOIN candidates c ON c.image_sha = art.image_sha
                 WHERE f.root_id = $root AND f.id = $coverFile;
                """;
            command.Parameters.AddWithValue("$coverFile", fileId);
            using var row = command.ExecuteReader();
            if (row.Read()) releaseCover = new(row.GetString(0), row.GetString(1));
        }
        command.CommandText = candidates + " SELECT COUNT(*) FROM candidates;";
        var total = (long)command.ExecuteScalar()!;
        command.CommandText = candidates + """
             SELECT lower(hex(image_sha)), CASE WHEN image_sha = $automaticCover THEN $automaticLabel ELSE label END FROM candidates
             ORDER BY image_sha = $automaticCover DESC, label COLLATE NOCASE, image_sha
             LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        command.Parameters.AddWithValue("$automaticLabel", (object?)automatic?.RelativePath ?? DBNull.Value);
        var items = new List<SeriesCoverCandidate>(limit);
        using var rows = command.ExecuteReader();
        while (rows.Read()) items.Add(new(rows.GetString(0), rows.GetString(1)));
        return new(total, items, preferred?.Label, preferredCandidateId,
            automatic is not null, metadata is not null, guessedCover, releaseCover);
    }

    private static SeriesCoverPicture? ReadCoverCandidate(SqliteCommand command, string id, bool published, string[]? knownTags = null)
    {
        command.Parameters.AddWithValue("$candidate", Convert.FromHexString(id));
        command.CommandText = CoverCandidates(published) + $$"""
             SELECT {{CoverCache.SelectPayload(command, "image", knownTags)}}, c.label, image.etag
             FROM candidates c JOIN artwork.image image ON image.sha256 = c.image_sha
             WHERE c.image_sha = $candidate;
            """;
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(rows.IsDBNull(0) ? null : rows.GetFieldValue<byte[]>(0), null, rows.GetString(1), ETag: ReadText(rows, 2)) : null;
    }

    public SeriesCoverPicture? ReadCoverCandidate(Guid root, string seriesKey, string candidate, bool published, string[]? knownTags)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        return GroupExists(command, published) ? ReadCoverCandidate(command, candidate, published, knownTags) : null;
    }

    public bool SetSeriesCover(Guid root, string seriesKey, bool published, string? candidate = null, byte[]? upload = null)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        if (!GroupExists(command, published)) return false;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (command.ExecuteScalar() is not string seriesId) return false;
        var picture = upload is not null ? new SeriesCoverPicture(upload, null, "Uploaded image")
            : candidate is not null ? ReadCoverCandidate(command, candidate, published) : null;
        if (candidate is not null && picture is null) return false;

        WriteCoverPreference(command, seriesId, picture);
        if (picture is null) RefreshAutomaticCovers(command, root);
        CommitCoverChanges(transaction);
        return true;
    }

    internal bool SetLinkedProviderCover(Guid root, string seriesKey, string seriesId, ProviderIdentity identity, PreparedSeriesCover cover)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, seriesKey, published: true);
        if (!GroupExists(command, published: true) || GroupHasActiveIntakeTransfer(command) || GroupHasActiveDeletion(command)) return false;
        command.CommandText = "SELECT " + MetadataIdForGroup;
        if (command.ExecuteScalar() as string != seriesId || !ReadProviderLinks(database, transaction, seriesId).Contains(identity)) return false;
        WriteCoverPreference(command, seriesId, cover.Picture, cover.Origin);
        transaction.Commit();
        return true;
    }

    public bool RefreshSeriesAutomaticCover(Guid root, string seriesKey, bool published)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, seriesKey, published);
        if (!GroupExists(command, published)) return false;
        RefreshAutomaticCovers(command, root);
        CommitCoverChanges(transaction);
        return true;
    }

    private static void RefreshAutomaticCovers(SqliteCommand group, Guid root)
    {
        foreach (var series in ReadSeriesGroup(group))
            RefreshManagedArchiveCover(group.Connection!, group.Transaction!, root, series);
    }

    private static void WriteReviewedCover(SqliteCommand command, Guid root, PreparedSeriesCover? choice, SeriesCoverPicture? picture)
    {
        if (choice is null) return;
        WriteCoverPreference(command, (string)command.Parameters["$id"].Value!, picture, choice.Origin);
        if (picture is null) RefreshAutomaticCovers(command, root);
    }

    private static void WriteCoverPreference(SqliteCommand command, string seriesId, SeriesCoverPicture? picture,
        MetadataFieldOrigin? origin = null)
    {
        command.Parameters.AddWithValue("$coverSeries", seriesId);
        if (picture is null)
        {
            command.CommandText = "DELETE FROM series_cover_preference WHERE series_id = $coverSeries;";
        }
        else
        {
            command.CommandText = """
                INSERT INTO series_cover_preference(series_id, label, data, provider_url, revision, source_sha256, etag)
                VALUES ($coverSeries, $label, $data, $url, lower(hex(randomblob(16))), $sourceSha256, $etag)
                ON CONFLICT(series_id) DO UPDATE
                    SET label = excluded.label, data = excluded.data, provider_url = excluded.provider_url, revision = excluded.revision,
                        source_sha256 = excluded.source_sha256, etag = excluded.etag,
                        thumbnail_data = CASE WHEN series_cover_preference.etag = excluded.etag THEN series_cover_preference.thumbnail_data END,
                        thumbnail_etag = CASE WHEN series_cover_preference.etag = excluded.etag THEN series_cover_preference.thumbnail_etag END;
                """;
            command.Parameters.AddWithValue("$label", picture.Label!);
            command.Parameters.AddWithValue("$data", (object?)picture.Data ?? DBNull.Value);
            command.Parameters.AddWithValue("$url", (object?)picture.ProviderUrl ?? DBNull.Value);
            command.Parameters.AddWithValue("$sourceSha256", (object?)picture.SourceSha256 ?? DBNull.Value);
            command.Parameters.AddWithValue("$etag", picture.Data is { } bytes ? picture.ETag ?? CoverCache.EntityTag(bytes) : DBNull.Value);
        }
        command.ExecuteNonQuery();
        command.Parameters.AddWithValue("$coverOrigin", picture is null ? DBNull.Value :
            System.Text.Json.JsonSerializer.Serialize(origin ?? new MetadataFieldOrigin("manual")));
        command.CommandText = """
            UPDATE series_metadata SET field_origins = CASE WHEN $coverOrigin IS NULL THEN json_remove(field_origins, '$.cover')
                ELSE json_set(COALESCE(field_origins, '{}'), '$.cover', json($coverOrigin)) END WHERE id = $coverSeries;
            """;
        command.ExecuteNonQuery();
    }
}
