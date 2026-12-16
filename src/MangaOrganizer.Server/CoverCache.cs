using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace MangaOrganizer.Server;

internal sealed record EncodedCoverFingerprint(string Sha256, int Width, int Height);
internal sealed record CachedCoverImage(byte[]? Data, string? ETag, bool NeedsThumbnail = false);

internal sealed class CoverCache(SqliteConnection database, SqliteTransaction? transaction = null)
{
    public const int ArchiveCodecVersion = 4;
    public const int ImageEncoderVersion = 1;
    // Older entries have no version. Only JPEG previews were encoded through the affected JPEG XL path.
    public const string CurrentImageEncoding = "(image.encoder_version = $imageEncoderVersion OR substr(image.data, 1, 2) <> X'FFD8')";
    public static string MediaType(byte[] bytes) =>
        bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? "image/jpeg" : "image/webp";
    public static EncodedCoverFingerprint? Fingerprint(byte[]? data, string? etag = null) => data is not null && RasterImage.Inspect(data) is { } image
        ? new(etag ?? EntityTag(data), image.Width, image.Height) : null;
    public static string EntityTag(byte[] encoded) => Convert.ToHexStringLower(SHA256.HashData(encoded));
    private const int MaxEdge = 2048;
    private const int PreferredBytes = 512 * 1024;
    private const int MaxCachedBytes = 8 * 1024 * 1024;

    public static void Attach(SqliteConnection database, string dataDirectory, SqliteTransaction? transaction = null)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "ATTACH DATABASE $path AS artwork;";
        command.Parameters.AddWithValue("$path", Path.Combine(dataDirectory, "cover-cache.sqlite"));
        command.ExecuteNonQuery();
    }

    public static void Initialize(SqliteConnection database)
    {
        using var command = database.CreateCommand();
        command.CommandText = """
            PRAGMA artwork.auto_vacuum = INCREMENTAL;
            PRAGMA artwork.journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS artwork.image (
                sha256 BLOB PRIMARY KEY CHECK (length(sha256) = 32),
                data BLOB NOT NULL,
                encoder_version INTEGER NOT NULL DEFAULT 0,
                etag TEXT,
                thumbnail_data BLOB,
                thumbnail_etag TEXT
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS artwork.archive_cover (
                archive_sha BLOB PRIMARY KEY CHECK (length(archive_sha) = 32),
                image_sha BLOB NOT NULL REFERENCES image(sha256),
                entry TEXT NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS artwork.archive_without_pages (
                archive_sha BLOB PRIMARY KEY CHECK (length(archive_sha) = 32)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS artwork.folder_cover (
                root_id TEXT NOT NULL,
                series_key TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                image_sha BLOB NOT NULL REFERENCES image(sha256),
                PRIMARY KEY(root_id, relative_path)
            ) WITHOUT ROWID;
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('image', 'artwork') WHERE name = 'encoder_version';";
        if ((long)command.ExecuteScalar()! == 0)
        {
            command.CommandText = "ALTER TABLE artwork.image ADD COLUMN encoder_version INTEGER NOT NULL DEFAULT 0;";
            command.ExecuteNonQuery();
        }
        foreach (var table in new[] { "archive_cover", "archive_without_pages" })
        {
            command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}', 'artwork') WHERE name = 'codec_version';";
            if ((long)command.ExecuteScalar()! != 0) continue;
            command.CommandText = $"ALTER TABLE artwork.{table} ADD COLUMN codec_version INTEGER NOT NULL DEFAULT 0;";
            command.ExecuteNonQuery();
        }

        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('image', 'artwork') WHERE name = 'thumbnail_etag';";
        if ((long)command.ExecuteScalar()! == 0)
        {
            using var thumbnails = database.BeginTransaction(deferred: false);
            command.Transaction = thumbnails;
            command.CommandText = """
                ALTER TABLE artwork.image ADD COLUMN thumbnail_data BLOB;
                ALTER TABLE artwork.image ADD COLUMN thumbnail_etag TEXT;
                """;
            command.ExecuteNonQuery();
            thumbnails.Commit();
            command.Transaction = null;
        }

        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('image', 'artwork') WHERE name = 'etag';";
        if ((long)command.ExecuteScalar()! != 0) return;

        using var upgrade = database.BeginTransaction(deferred: false);
        command.Transaction = upgrade;
        database.CreateFunction<byte[], string>("cover_etag", EntityTag, isDeterministic: true);
        command.CommandText = """
            ALTER TABLE artwork.image ADD COLUMN etag TEXT;
            UPDATE artwork.image SET etag = cover_etag(data);
            """;
        command.ExecuteNonQuery();
        upgrade.Commit();
    }

    internal static void BackfillPreferredEntityTags(SqliteConnection database, SqliteCommand command)
    {
        database.CreateFunction<byte[], string>("cover_etag", EntityTag, isDeterministic: true);
        command.CommandText = "UPDATE series_cover_preference SET etag = cover_etag(data) WHERE data IS NOT NULL;";
        command.ExecuteNonQuery();
    }

    public byte[]? Store(RasterImage image) => StoreVerified(image, SHA256.HashData(image.Bytes));

    public byte[]? StoreVerified(RasterImage image, byte[] digest)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM artwork.image image WHERE sha256 = $digest AND " + CurrentImageEncoding + ";";
        command.Parameters.AddWithValue("$digest", digest);
        command.Parameters.AddWithValue("$imageEncoderVersion", ImageEncoderVersion);
        if (command.ExecuteScalar() is not null) return digest;

        var encoded = Encode(image);
        if (encoded is null) return null;
        command.CommandText = """
            INSERT INTO artwork.image(sha256, data, encoder_version, etag) VALUES ($digest, $data, $imageEncoderVersion, $etag)
            ON CONFLICT(sha256) DO UPDATE SET data = excluded.data, encoder_version = excluded.encoder_version, etag = excluded.etag,
                thumbnail_data = NULL, thumbnail_etag = NULL
            WHERE excluded.encoder_version > image.encoder_version;
            """;
        command.Parameters.AddWithValue("$data", encoded);
        command.Parameters.AddWithValue("$etag", EntityTag(encoded));
        command.ExecuteNonQuery();
        return digest;
    }

    public static byte[]? EncodeProviderCover(RasterImage image)
    {
        if (image.MediaType == JpegXl.MediaType)
        {
            var jpeg = JpegXl.ToJpeg(image, Math.Max(image.Width, image.Height));
            return jpeg is { Length: <= MaxCachedBytes } ? jpeg : Encode(image);
        }
        using var bitmap = SKBitmap.Decode(image.Bytes);
        using var webp = bitmap?.Encode(SKEncodedImageFormat.Webp, 88);
        return webp is { Size: <= MaxCachedBytes } ? webp.ToArray() : Encode(image);
    }

    public static byte[]? Encode(RasterImage image)
    {
        if (image.MediaType == JpegXl.MediaType)
        {
            var jpeg = JpegXl.ToJpeg(image, MaxEdge);
            if (jpeg is { Length: > PreferredBytes } && Math.Max(image.Width, image.Height) > 1600)
                jpeg = JpegXl.ToJpeg(image, 1600) ?? jpeg;
            return jpeg is { Length: <= MaxCachedBytes } ? jpeg : null;
        }
        using var bitmap = SKBitmap.Decode(image.Bytes);
        if (bitmap is null) return null;
        var edge = Math.Max(bitmap.Width, bitmap.Height);
        using var resized = edge > MaxEdge ? Resize(bitmap, MaxEdge) : null;
        if (edge > MaxEdge && resized is null) return null;
        var cover = resized ?? bitmap;
        using var high = cover.Encode(SKEncodedImageFormat.Webp, 88);
        if (high is { Size: <= PreferredBytes }) return high.ToArray();
        using var compact = cover.Encode(SKEncodedImageFormat.Webp, 80);
        if (compact is { Size: <= PreferredBytes }) return compact.ToArray();

        using var smaller = edge > 1600 ? Resize(cover, 1600) : null;
        using var reduced = (smaller ?? cover).Encode(SKEncodedImageFormat.Webp, 76);
        var encoded = reduced ?? compact ?? high;
        return encoded is { Size: <= MaxCachedBytes } ? encoded.ToArray() : null;
    }

    internal static byte[]? EncodePageThumbnail(RasterImage image) => EncodeThumbnail(image, 420);

    private static byte[]? EncodeThumbnail(RasterImage image, int edge)
    {
        if (image.MediaType == JpegXl.MediaType) return JpegXl.ToJpeg(image, edge);
        using var bitmap = SKBitmap.Decode(image.Bytes);
        if (bitmap is null) return null;
        using var smaller = Math.Max(bitmap.Width, bitmap.Height) > edge ? Resize(bitmap, edge) : null;
        using var webp = (smaller ?? bitmap).Encode(SKEncodedImageFormat.Webp, 75);
        return webp?.ToArray();
    }

    internal static CachedCoverImage MakeCoverThumbnail(byte[] data, string sourceTag)
    {
        const int edge = 512;
        if (RasterImage.Inspect(data) is { } image && Math.Max(image.Width, image.Height) > edge &&
            EncodeThumbnail(image, edge) is { Length: > 0 } encoded)
            return new(encoded, EntityTag(encoded));
        return new(data, sourceTag);
    }

    private static SKBitmap? Resize(SKBitmap bitmap, int maxEdge)
    {
        var scale = (double)maxEdge / Math.Max(bitmap.Width, bitmap.Height);
        var size = new SKImageInfo(Math.Max(1, (int)Math.Round(bitmap.Width * scale)),
            Math.Max(1, (int)Math.Round(bitmap.Height * scale)), bitmap.ColorType, bitmap.AlphaType, bitmap.ColorSpace);
        return bitmap.Resize(size, new SKSamplingOptions(SKCubicResampler.Mitchell));
    }

    public CachedCoverImage? Read(byte[] digest, string[]? knownTags = null, bool thumbnail = false)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SelectRendition(command, "image", knownTags, thumbnail)}, image.thumbnail_etag IS NULL FROM artwork.image image WHERE sha256 = $digest;";
        command.Parameters.AddWithValue("$digest", digest);
        return ReadImage(command, thumbnail);
    }

    internal static CachedCoverImage? ReadImage(SqliteCommand command, bool thumbnail = false)
    {
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(rows.IsDBNull(0) ? null : rows.GetFieldValue<byte[]>(0),
            rows.IsDBNull(1) ? null : rows.GetString(1), thumbnail && rows.GetBoolean(2)) : null;
    }

    internal static string SelectRendition(SqliteCommand command, string alias, string[]? knownTags, bool thumbnail)
    {
        if (!thumbnail) return $"{SelectPayload(command, alias, knownTags)}, {alias}.etag";
        var etag = $"{alias}.thumbnail_etag";
        var data = $"COALESCE({alias}.thumbnail_data, {alias}.data)";
        return $"{SelectPayload(command, alias, knownTags, data, etag)}, COALESCE({etag}, {alias}.etag)";
    }

    internal static string SelectPayload(SqliteCommand command, string alias, string[]? knownTags, string? data = null, string? etag = null)
    {
        data ??= alias + ".data";
        etag ??= alias + ".etag";
        if (knownTags is not { Length: > 0 }) return data;
        command.Parameters.AddWithValue("$knownCoverTags", JsonSerializer.Serialize(knownTags));
        // Let SQLite skip the BLOB entirely when the client already has this representation.
        return $$"""
            CASE WHEN {{etag}} IS NOT NULL AND EXISTS (
                SELECT 1 FROM json_each($knownCoverTags) WHERE value = {{etag}} OR value = '*')
            THEN NULL ELSE {{data}} END
            """;
    }

    internal static CachedCoverImage SaveCoverThumbnail(SqliteConnection database, object key, CachedCoverImage source, bool preferred = false)
    {
        if (!source.NeedsThumbnail || source.Data is not { } original || source.ETag is not { } sourceTag) return source;

        var result = MakeCoverThumbnail(original, sourceTag);
        using var command = database.CreateCommand();
        command.CommandTimeout = 1;
        command.CommandText = preferred ? """
            UPDATE series_cover_preference SET thumbnail_data = $thumbnail, thumbnail_etag = $tag
            WHERE series_id = $key AND etag = $source AND thumbnail_etag IS NULL;
            """ : """
            UPDATE artwork.image SET thumbnail_data = $thumbnail, thumbnail_etag = $tag
            WHERE sha256 = $key AND etag = $source AND thumbnail_etag IS NULL;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$source", sourceTag);
        command.Parameters.AddWithValue("$tag", result.ETag!);
        command.Parameters.AddWithValue("$thumbnail", ReferenceEquals(result.Data, original) ? DBNull.Value : result.Data!);
        try { command.ExecuteNonQuery(); }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
        {
            // Return the generated rendition even if another writer holds the cache.
        }
        return result;
    }

    public CoverSource? FindArchive(byte[] archiveDigest, string path, long size, DateTimeOffset modified)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $$"""
            SELECT c.entry, c.image_sha FROM artwork.archive_cover c JOIN artwork.image image ON image.sha256 = c.image_sha
            WHERE c.archive_sha = $archive AND c.codec_version = $codec AND {{CurrentImageEncoding}};
            """;
        command.Parameters.AddWithValue("$archive", archiveDigest);
        command.Parameters.AddWithValue("$codec", ArchiveCodecVersion);
        command.Parameters.AddWithValue("$imageEncoderVersion", ImageEncoderVersion);
        using var rows = command.ExecuteReader();
        return rows.Read() ? new(path, size, modified, rows.GetString(0), rows.GetFieldValue<byte[]>(1)) : null;
    }

    public void RememberArchiveWithoutPages(byte[] archiveDigest)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO artwork.archive_without_pages(archive_sha, codec_version) VALUES ($archive, $codec)
            ON CONFLICT(archive_sha) DO UPDATE SET codec_version = excluded.codec_version;
            """;
        command.Parameters.AddWithValue("$archive", archiveDigest);
        command.Parameters.AddWithValue("$codec", ArchiveCodecVersion);
        command.ExecuteNonQuery();
    }

    public void RememberArchive(byte[] archiveDigest, CoverSource cover)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO artwork.archive_cover(archive_sha, image_sha, entry, codec_version) VALUES ($archive, $image, $entry, $codec)
            ON CONFLICT(archive_sha) DO UPDATE SET image_sha = excluded.image_sha, entry = excluded.entry, codec_version = excluded.codec_version;
            """;
        command.Parameters.AddWithValue("$archive", archiveDigest);
        command.Parameters.AddWithValue("$image", cover.Sha256);
        command.Parameters.AddWithValue("$entry", cover.ArchiveEntry!);
        command.Parameters.AddWithValue("$codec", ArchiveCodecVersion);
        command.ExecuteNonQuery();
    }
}
