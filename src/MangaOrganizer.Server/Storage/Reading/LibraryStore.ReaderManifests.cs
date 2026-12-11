using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    public ReaderManifest? ReadPageManifest(string contentId)
    {
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            SELECT fingerprint, pages FROM reader_page_manifest
            WHERE content_id = $content AND page_revision = $revision AND fingerprint IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$content", contentId);
        command.Parameters.AddWithValue("$revision", BookReader.PageRevision);
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        try
        {
            return JsonSerializer.Deserialize<ArchivePage[]>(rows.GetString(1)) is { Length: > 0 } pages
                ? new(pages, rows.GetString(0)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void SavePageManifest(string contentId, ReaderManifest manifest)
    {
        if (SerializePageManifest(manifest) is not { } pages) return;
        using var database = OpenDatabase();
        using var command = database.CreateCommand();
        command.CommandText = """
            INSERT INTO reader_page_manifest(content_id, page_revision, fingerprint, pages)
            SELECT id, $revision, $fingerprint, $pages FROM library_content WHERE id = $content
            ON CONFLICT(content_id, page_revision) DO UPDATE SET fingerprint = excluded.fingerprint, pages = excluded.pages
            WHERE reader_page_manifest.fingerprint IS NULL;
            """;
        command.Parameters.AddWithValue("$content", contentId);
        command.Parameters.AddWithValue("$revision", BookReader.PageRevision);
        command.Parameters.AddWithValue("$fingerprint", manifest.Fingerprint);
        command.Parameters.AddWithValue("$pages", pages);
        command.ExecuteNonQuery();
    }

    private static string? SerializePageManifest(ReaderManifest? manifest)
    {
        if (manifest is null) return null;
        var pages = JsonSerializer.Serialize(manifest.Pages);
        return pages.Length <= 2 * 1024 * 1024 ? pages : null;
    }
}
