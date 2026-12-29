using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace MangaOrganizer.Server;

internal sealed partial class NativeExtensionStore
{
    internal static StockLinkReview ReadBinding(SqliteTransaction tx, ChapterLink link, Guid owner)
    {
        var review = CompareStockLink(tx, link);
        if (!review.IdentityMatches) return review;
        using var cmd = Command(tx.Connection!, tx, """
            SELECT decision FROM extension_stock_binding WHERE package_name=$p AND source_id=$s
                AND remote_id=$r AND owner_id=$o AND fingerprint=$f AND work_id=$w
            """, ("$p", link.Package), ("$s", link.SourceId), ("$r", link.RemoteId),
            ("$o", owner.ToString("D")), ("$f", review.Fingerprint), ("$w", link.WorkId));
        return review with { Decision = cmd.ExecuteScalar() as string };
    }

    internal Task<StockLinkReview> DecideStockAsync(StockDecision request, Guid owner, CancellationToken token) =>
        MutateAsync(() =>
        {
            RequireEnabled();
            token.ThrowIfCancellationRequested();
            if (request.Link == null || owner == Guid.Empty) throw ReviewChanged();
            if (request.Action == "bind")
            {
                UpgradeBackup.RequireOrdinaryPath(artifacts);
                var apk = new FileInfo(ArtifactPath(MangaDexDiscovery.Stock169));
                if (!apk.Exists || apk.Length != 118194 || RegularFile.Read(apk, apk.Length, apk.LastWriteTimeUtc, handle =>
                {
                    byte[] bytes = new byte[118194];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int count = RandomAccess.Read(handle, bytes.AsSpan(read), read);
                        if (count == 0) throw ReviewChanged();
                        read += count;
                    }
                    return Convert.ToHexStringLower(SHA256.HashData(bytes));
                }) != MangaDexDiscovery.Stock169) throw ReviewChanged();
            }
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            var result = ApplyStockDecision(tx, request, owner);
            token.ThrowIfCancellationRequested();
            tx.Commit();
            return Task.FromResult(result);
        }, token);

    internal static StockLinkReview ApplyStockDecision(SqliteTransaction tx, StockDecision request, Guid owner)
    {
        var link = request.Link;
        var review = ReadBinding(tx, link, owner);
        if (!review.IdentityMatches || request.Fingerprint != review.Fingerprint ||
            request.Expected != review.Decision || owner == Guid.Empty) throw ReviewChanged();
        const string key = "package_name=$p AND source_id=$s AND remote_id=$r AND owner_id=$o";
        using var cmd = Command(tx.Connection!, tx, "DELETE FROM extension_stock_binding WHERE " + key,
            ("$p", link.Package), ("$s", link.SourceId), ("$r", link.RemoteId), ("$o", owner.ToString("D")));
        if (request.Action == "revoke" && review.Decision != null)
        {
            if (cmd.ExecuteNonQuery() != 1) throw ReviewChanged();
        }
        else if (request.Action == "bind" && review.Decision == null)
        {
            cmd.ExecuteNonQuery(); // Discard stale evidence after a canonical redirect.
            cmd.CommandText = """
                INSERT INTO extension_stock_binding(package_name,source_id,remote_id,owner_id,
                    work_id,language,linked_sha256,installed_sha256,fingerprint,decision,reviewed_at)
                VALUES ($p,$s,$r,$o,$w,$lang,$old,$new,$f,$id,strftime('%Y-%m-%dT%H:%M:%fZ','now'))
                """;
            cmd.Parameters.AddWithValue("$w", link.WorkId);
            cmd.Parameters.AddWithValue("$lang", review.Language);
            cmd.Parameters.AddWithValue("$old", review.LinkedRevision);
            cmd.Parameters.AddWithValue("$new", review.InstalledRevision!);
            cmd.Parameters.AddWithValue("$f", review.Fingerprint);
            cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            cmd.ExecuteNonQuery();
        }
        else throw ReviewChanged();
        return ReadBinding(tx, link, owner);
    }
}
