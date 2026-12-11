using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record LinkedMetadata(string Id, string Revision, SeriesMetadata Metadata, MetadataCoverSnapshot? Cover,
    ReaderDetectionSource[] Archives, ProviderIdentity[]? ProviderLinks = null);

internal sealed partial class LibraryStore
{
    public (string? Title, LinkedMetadata? Linked) ReadLibraryMetadata(Guid root, string key, bool readArchives, bool readArtwork)
    {
        using var database = readArtwork ? OpenCoverDatabase() : OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, key, published: true);
        var title = ReadPublishedGroupTitle(command);
        var linked = title is not null ? ReadLinkedMetadata(command, readArchives, readArtwork) : null;
        return (linked?.Metadata.Title ?? title, linked);
    }

    private static string? ReadPublishedGroupTitle(SqliteCommand command)
    {
        command.CommandText = """
            SELECT COALESCE(f.series_title, f.relative_path) FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND f.series_key = $series
            """ + SeriesVisibility(true) + " ORDER BY f.relative_path LIMIT 1;";
        return command.ExecuteScalar() as string;
    }

    private static LinkedMetadata? ReadLinkedMetadata(SqliteCommand command, bool readArchives, bool readArtwork)
    {
        command.CommandText = "SELECT id, updated_at FROM series_metadata WHERE id = (" + MetadataIdForGroup + ");";
        string id, revision;
        using (var rows = command.ExecuteReader())
        {
            if (!rows.Read()) return null;
            id = rows.GetString(0);
            revision = rows.GetString(1);
        }
        if (ReadMetadata(command) is not { } metadata) return null;
        return new(id, revision, metadata, readArtwork ? ReadMetadataCover(command) : null, readArchives ? ReadMetadataArchives(command) : [],
            ReadProviderLinks(command.Connection!, command.Transaction!, id));
    }

    private static MetadataCoverSnapshot ReadMetadataCover(SqliteCommand command)
    {
        command.CommandText = $$"""
            SELECT preference.revision, preference.label, preference.provider_url, preference.data,
                CASE WHEN preference.source_sha256 IS NOT NULL THEN lower(hex(preference.source_sha256)) END,
                CASE WHEN EXISTS (SELECT 1 FROM library_file f WHERE f.root_id = $root AND f.relative_path = preference.label)
                    THEN preference.label END, preference.etag
            FROM series_cover_preference preference WHERE preference.series_id = ({{MetadataIdForGroup}});
            """;
        using (var rows = command.ExecuteReader())
            if (rows.Read()) return new(rows.GetString(0), rows.GetString(1), ProviderArtworkUrls.Resolve(ReadText(rows, 2))?.Url,
                null, null, CoverCache.Fingerprint(rows.IsDBNull(3) ? null : rows.GetFieldValue<byte[]>(3), ReadText(rows, 6)),
                ReadText(rows, 4), ReadText(rows, 5));

        if (ReadAutomaticSeriesCover(command) is not { } local) return new(null, null, null, null, null, null, null);
        var image = new CoverCache(command.Connection!, command.Transaction).Read(local.Sha256);
        return new(null, null, null, (string)command.Parameters["$series"].Value!, Convert.ToHexStringLower(local.Sha256),
            CoverCache.Fingerprint(image?.Data, image?.ETag), null, local.RelativePath);
    }

    internal ReaderDetectionSource[]? ReadProviderArchives(Guid root, string key, bool published, bool readArchives)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = GroupCommand(database, transaction, root, key, published);
        if (!GroupExists(command, published)) return null;
        return readArchives ? ReadMetadataArchives(command, published) : [];
    }

    private static ReaderDetectionSource[] ReadMetadataArchives(SqliteCommand command, bool published = true)
    {
        command.CommandText = $$"""
            SELECT folder.path, f.relative_path, f.size, f.modified_at
            FROM library_file f JOIN library_folder folder ON folder.root_id = f.root_id
            WHERE f.root_id = $root AND {{GroupSeriesKeys}} AND f.extension IN ('cbz','zip','cbr','rar','cb7','7z')
            {{SeriesVisibility(published)}} ORDER BY f.relative_path LIMIT 5;
            """;
        var archives = new List<ReaderDetectionSource>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) archives.Add(new(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetDateTimeOffset(3)));
        return archives.ToArray();
    }

    internal bool ApplyReviewedProviderCover(Guid root, string key, LinkedMetadata expected, ProviderIdentity identity,
        SeriesCoverPicture picture, MetadataFieldOrigin origin)
    {
        using var database = OpenCoverDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, key, published: true);
        var current = GroupExists(command, published: true) ? ReadLinkedMetadata(command, false, true) : null;
        if (current is null || current.Id != expected.Id || current.Revision != expected.Revision ||
            current.Cover != expected.Cover || current.ProviderLinks?.Contains(identity) != true ||
            !ReadMetadataProviderConfiguration(database, transaction).Providers.Any(item => item.Id == identity.Provider && item.AllowsManual) ||
            GroupHasActiveIntakeTransfer(command) || GroupHasActiveDeletion(command)) return false;
        // Only the explicitly approved cover preference changes; local artwork remains available.
        WriteCoverPreference(command, current.Id, picture, origin);
        transaction.Commit();
        return true;
    }

    public bool ApplyMetadataRefresh(Guid root, string key, LinkedMetadata expected, SeriesMetadata updated,
        bool replaceTags, SeriesCoverPicture? artwork, bool usesArchives, ProviderLinkEdit[] links)
    {
        using var database = artwork is not null ? OpenCoverDatabase() : OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        using var command = GroupCommand(database, transaction, root, key, published: true);
        var current = GroupExists(command, published: true) ? ReadLinkedMetadata(command, usesArchives, artwork is not null) : null;
        if (current is null || current.Id != expected.Id || current.Revision != expected.Revision ||
            artwork is not null && current.Cover != expected.Cover || usesArchives && !current.Archives.SequenceEqual(expected.Archives) ||
            GroupHasActiveIntakeTransfer(command) || GroupHasActiveDeletion(command)) return false;
        if (current.ProviderLinks?.SequenceEqual(expected.ProviderLinks ?? []) != true) return false;
        if (links.Length > 0)
        {
            var providers = ReadMetadataProviderConfiguration(database, transaction).Providers;
            if (!CanEditProviderLinks(command, links) ||
                links.Any(link => !providers.Any(provider => provider.Id == link.Provider && provider.AllowsManual))) return false;
        }

        WriteMetadata(command, updated, attachFiles: false, useProviderTags: replaceTags);
        if (links.Length > 0) ApplyProviderLinkEdits(command, current.Id, links);
        if (artwork is not null) WriteCoverPreference(command, current.Id, artwork, updated.FieldOrigins?.GetValueOrDefault("cover"));
        AddWorkKey(command, root);
        RecordChapterIdentities(database, command, GroupWorkKeys);
        transaction.Commit();
        return true;
    }
}
