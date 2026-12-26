using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ExtensionSelection(DiscoverySource Source, string RemoteId, string PackageSha256);
internal enum WorkLinkOutcome { Added, AlreadyLinked, Conflict, Unavailable }
internal sealed record WorkLinkResult(WorkLinkOutcome Outcome, string? WorkId = null);

internal static class ExtensionWorkLinks
{
    // Caller owns the reviewed association transaction. Never derive work IDs from titles.
    internal static WorkLinkResult Attach(SqliteTransaction transaction, string target, ExtensionSelection selection)
    {
        var source = selection.Source;
        ExtensionDiscovery.Validate(source);
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(selection.RemoteId) ||
            selection.RemoteId.Length > 2048 || selection.RemoteId.Any(char.IsControl) ||
            selection.PackageSha256?.Length != 64 || !NativeExtensionCatalog.TrySigner(selection.PackageSha256, out var hash) ||
            hash != selection.PackageSha256) throw new ArgumentException("Invalid extension selection.");

        using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$target", target);
        command.Parameters.AddWithValue("$package", source.Package);
        command.Parameters.AddWithValue("$source", source.SourceId);
        command.Parameters.AddWithValue("$signer", source.Signer);
        command.Parameters.AddWithValue("$digest", hash);
        command.Parameters.AddWithValue("$remote", selection.RemoteId);
        command.CommandText = """
            SELECT COALESCE(r.work_id,w.id) FROM catalog_work w
            LEFT JOIN catalog_work_redirect r ON r.previous_id=w.id
            WHERE w.id=$target AND EXISTS (
                SELECT 1 FROM native_extension_installed i, json_each(i.sources_json) s
                WHERE i.package_name=$package AND i.signer=$signer AND i.sha256=$digest
                    AND i.state='verified-stored-runtime-unavailable'
                    AND json_extract(s.value,'$.id')=$source
            )
            """;
        if (command.ExecuteScalar() is not string work) return new(WorkLinkOutcome.Unavailable);
        command.Parameters.AddWithValue("$work", work);
        command.CommandText = """
            INSERT INTO extension_work_link(package_name,source_id,remote_id,signer,package_sha256,work_id,linked_at)
            VALUES($package,$source,$remote,$signer,$digest,$work,strftime('%Y-%m-%dT%H:%M:%fZ','now'))
            ON CONFLICT(package_name,source_id,remote_id) DO NOTHING
            """;
        if (command.ExecuteNonQuery() == 1) return new(WorkLinkOutcome.Added, work);
        command.CommandText = """
            SELECT COALESCE(r.work_id,l.work_id) FROM extension_work_link l
            LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
            WHERE l.package_name=$package AND l.source_id=$source AND l.remote_id=$remote AND l.signer=$signer
            """;
        return command.ExecuteScalar() is string current && current == work
            ? new(WorkLinkOutcome.AlreadyLinked, work) : new(WorkLinkOutcome.Conflict);
    }
}
