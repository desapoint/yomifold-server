using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ChapterStartRow(string ChapterId, string Chapter, string Volume, int? Page);
internal sealed record ChapterStartEditor(int PageCount, ChapterStartRow[] Chapters, string Revision);

internal sealed partial class LibraryStore
{
    public Dictionary<string, int> ReadManualChapterStarts(string contentId, ReaderManifest manifest)
    {
        using var database = OpenDatabase();
        return ReadManualChapterStarts(database, null, contentId, manifest);
    }

    private static Dictionary<string, int> ReadManualChapterStarts(SqliteConnection database, SqliteTransaction? transaction,
        string contentId, ReaderManifest manifest)
    {
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$content", contentId);
        command.Parameters.AddWithValue("$manifest", manifest.Fingerprint);
        command.CommandText = "SELECT starts FROM reader_chapter_starts WHERE content_id = $content AND manifest = $manifest;";
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<Dictionary<string, int>>(json)! : [];
    }

    public ChapterStartEditor? ReadChapterStartEditor(string contentId, ReaderBook book)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        return ReadChapterStartEditor(database, transaction, contentId, book);
    }

    private static ChapterStartEditor? ReadChapterStartEditor(SqliteConnection database, SqliteTransaction transaction,
        string contentId, ReaderBook book)
    {
        var chapters = ReadContinuityAssets(database, transaction, book.Source, Guid.Empty)
            .Where(asset => asset.ContentId == contentId && asset.FileId == book.Source.FileId)
            .OrderBy(asset => BookNumbers.SortKey(asset.Volume), StringComparer.Ordinal).ThenBy(asset => asset.Volume, StringComparer.Ordinal)
            .ThenBy(asset => BookNumbers.SortKey(asset.Chapter), StringComparer.Ordinal).ThenBy(asset => asset.Chapter, StringComparer.Ordinal)
            .ThenBy(asset => asset.ChapterId, StringComparer.Ordinal).ToArray();
        if (chapters.Length < 2) return null;

        var saved = ReadManualChapterStarts(database, transaction, contentId, book.Manifest);
        var rows = chapters.Select(asset => new ChapterStartRow(asset.ChapterId, asset.Chapter, asset.Volume,
            saved.TryGetValue(asset.ChapterId, out var page) && page >= 0 && page < book.Pages.Count ? page + 1 : null)).ToArray();
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Content = contentId, Manifest = book.Manifest.Fingerprint, Rows = rows,
        })));
        return new(book.Pages.Count, rows, revision);
    }

    public bool SaveChapterStarts(string contentId, ReaderBook book, string revision, Dictionary<string, int> pages)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        var current = ReadChapterStartEditor(database, transaction, contentId, book);
        if (current is null || current.Revision != revision ||
            pages.Keys.Except(current.Chapters.Select(chapter => chapter.ChapterId), StringComparer.Ordinal).Any())
            return false;

        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$content", contentId);
        if (pages.Count == 0)
        {
            command.CommandText = "DELETE FROM reader_chapter_starts WHERE content_id = $content;";
        }
        else
        {
            command.Parameters.AddWithValue("$manifest", book.Manifest.Fingerprint);
            command.Parameters.AddWithValue("$starts", JsonSerializer.Serialize(
                pages.ToDictionary(pair => pair.Key, pair => pair.Value - 1, StringComparer.Ordinal)));
            command.CommandText = """
                INSERT INTO reader_chapter_starts(content_id, manifest, starts) VALUES ($content, $manifest, $starts)
                ON CONFLICT(content_id) DO UPDATE SET manifest = excluded.manifest, starts = excluded.starts;
                """;
        }
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }
}
