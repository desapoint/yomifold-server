using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record ExtensionMetadataRequest(Guid Selection, string WorkId, string? Revision = null, string[]? Fields = null);
internal sealed record ExtensionMetadataReview(string Revision, MetadataRefreshField[] Fields);

internal sealed partial class LibraryStore
{
    internal static SeriesMetadata? ExtensionMetadata(SqliteCommand command, string id)
    {
        command.Parameters.AddWithValue("$metadata", id);
        return ReadMetadataById(command, "$metadata");
    }
}

internal sealed partial class NativeExtensionStore
{
    internal Task<ExtensionMetadataReview> ReviewMetadataAsync(ExtensionMetadataRequest request, CancellationToken token) =>
        MutateAsync(() =>
        {
            var hit = Selection(request.Selection);
            var selected = hit.Selection;
            var source = selected.Source;
            var option = RequireOption(source, true);
            if (!option.MetadataProvider || option.Isolated || !Guid.TryParseExact(request.WorkId, "N", out _))
                throw new NativeExtensionFailure(409, "Choose a linked metadata source.");
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var cmd = Command(db, tx, """
                SELECT m.id,m.updated_at FROM catalog_work_alias a JOIN series_metadata m ON a.work_key=m.id
                WHERE a.work_id=$work AND EXISTS (
                    SELECT 1 FROM extension_work_link l LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
                    WHERE COALESCE(r.work_id,l.work_id)=$work AND l.package_name=$pkg AND l.source_id=$source
                    AND l.signer=$signer AND l.package_sha256=$hash AND l.remote_id=$remote)
                LIMIT 2
                """, ("$work", request.WorkId), ("$pkg", source.Package), ("$source", source.SourceId),
                ("$signer", source.Signer), ("$hash", source.PackageSha256), ("$remote", selected.RemoteId));
            string id, stamp;
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read()) throw new NativeExtensionFailure(409, "Review the current link before refreshing metadata.");
                id = row.GetString(0);
                stamp = row.GetString(1);
                if (row.Read()) throw new NativeExtensionFailure(409, "Choose a single canonical metadata record.");
            }
            var current = LibraryStore.ExtensionMetadata(cmd, id) ?? throw new NativeExtensionFailure(409, "Metadata changed.");
            var revision = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new { request.Selection, request.WorkId, id, stamp, current })));
            var proposed = new SeriesMetadata(current.Title, current.Kind, null,
                hit.Metadata?.Description is { Length: > 0 and <= 4096 } text ? text : null,
                hit.Metadata?.Status is { Length: > 0 and <= 40 } status ? status : null, null, null, null);
            var reading = new MetadataSourceReading(proposed, ExtensionOrigin(option, selected));
            var changes = MetadataRefreshPlan.Compare(new(id, stamp, current, null, []), [reading], false, "",
                new Dictionary<string, MetadataArtworkProposal>()).Where(f => f.Key is "summary" or "status").ToArray();
            if (request.Fields == null)
                return Task.FromResult(new ExtensionMetadataReview(revision, changes));
            if (revision != request.Revision || request.Fields.Length is < 1 or > 2 ||
                request.Fields.Distinct().Count() != request.Fields.Length ||
                request.Fields.Any(key => !changes.Any(f => f.Key == key && f.Candidates.ContainsKey("extension"))))
                throw new NativeExtensionFailure(409, "Metadata changed. Review the selected fields again.");
            var updated = MetadataRefreshPlan.Apply(current, request.Fields.ToDictionary(key => key, _ => reading));
            Execute(db, tx, """
                UPDATE series_metadata SET summary=$summary, summary_markup=$markup, status=$status,
                    field_origins=$origins, updated_at=$now WHERE id=$id
                """, ("$summary", (object?)updated.Summary ?? DBNull.Value), ("$markup", (object?)updated.SummaryMarkup ?? DBNull.Value),
                ("$status", (object?)updated.Status ?? DBNull.Value), ("$origins", JsonSerializer.Serialize(updated.FieldOrigins)),
                ("$now", Now()), ("$id", id));
            token.ThrowIfCancellationRequested();
            tx.Commit();
            return Task.FromResult(new ExtensionMetadataReview(revision, []));
        }, token);
}
