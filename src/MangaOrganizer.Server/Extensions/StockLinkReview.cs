using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record StockLinkReview(string Language, string LinkedRevision, string? InstalledRevision,
    bool IdentityMatches, string Message, string Fingerprint, string? Decision = null);
internal sealed record StockDecision(ChapterLink Link, string Action, string Fingerprint, string? Expected);

internal sealed partial class NativeExtensionStore
{
    // An owner-requested inventory comparison, never an execution grant or a link rewrite.
    internal StockLinkReview ReviewStockLink(ChapterLink link, Guid owner)
    {
        RequireEnabled();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        return ReadBinding(tx, link, owner);
    }

    internal static StockLinkReview CompareStockLink(SqliteTransaction tx, ChapterLink link)
    {
        if (link.Package != MangaDexDiscovery.Package || !Guid.TryParseExact(link.RemoteId, "D", out var remote)
            || remote == Guid.Empty || remote.ToString("D") != link.RemoteId) throw ReviewChanged();
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT l.signer,l.package_sha256,i.sha256,i.signer,i.version_code,i.version_name,i.library_version,i.state,
                (SELECT count(*) FROM json_each(i.sources_json) s WHERE s.value ->> '$.id'=l.source_id),
                (SELECT s.value ->> '$.language' FROM json_each(i.sources_json) s
                    WHERE s.value ->> '$.id'=l.source_id AND s.value ->> '$.name'='MangaDex'),
                l.work_id,l.linked_at,i.installed_at
            FROM extension_work_link l
            LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
            LEFT JOIN native_extension_installed i ON i.package_name=l.package_name
            WHERE l.package_name=$pkg AND l.source_id=$source AND l.remote_id=$remote
                AND coalesce(r.work_id,l.work_id)=$work
            """;
        cmd.Parameters.AddWithValue("$pkg", link.Package);
        cmd.Parameters.AddWithValue("$source", link.SourceId);
        cmd.Parameters.AddWithValue("$remote", link.RemoteId);
        cmd.Parameters.AddWithValue("$work", link.WorkId);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw ReviewChanged();
        string? installed = row.IsDBNull(2) ? null : row.GetString(2);
        var language = link.SourceId switch
        {
            "2499283573021220255" => "en",
            "4505830566611664829" => "fr",
            "6404943692147160087" => "all",
            _ => "unknown"
        };
        var linked = row.GetString(1);
        string? reason = (language, linked) switch
        {
            ("all", _) => "Keep the aggregate link. No equivalent stock source has been qualified.",
            ("unknown", _) => "The saved source is not recognized.",
            (_, not (MangaDexDiscovery.Revision or MangaDexDiscovery.Revision169)) =>
                "The saved revision is outside the adapter migration scope.",
            _ when row.GetString(0) != MangaDexDiscovery.Signer => "The saved signer differs.",
            _ when installed == null => "The extension is not installed.",
            _ when installed != MangaDexDiscovery.Stock169 || row.GetString(3) != MangaDexDiscovery.Signer ||
                row.GetInt64(4) != 106009 || row.GetString(5) != "1.6.9" || row.GetString(6) != "1.6" ||
                row.GetString(7) != "verified-stored-runtime-unavailable" => "The installed package does not match the reviewed stock build.",
            _ when row.GetInt64(8) != 1 || row.IsDBNull(9) || row.GetString(9) != language =>
                "The installed source identity or language differs.",
            _ => null
        };
        return new(language, linked, installed, reason == null, reason ??
            "The installed source identity matches. Native execution remains disabled.",
            Fingerprint(link.Package, link.SourceId, link.RemoteId, link.WorkId, language,
                row.GetString(0), linked, installed ?? "", row.GetString(10), row.GetString(11),
                row.IsDBNull(12) ? "" : row.GetString(12)));
    }
}
