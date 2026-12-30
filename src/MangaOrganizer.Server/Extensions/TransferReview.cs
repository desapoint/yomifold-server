using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record TransferReviewRequest(ChapterLink Link, string ReleaseId, string Decision,
    string Action, string? Expected = null);
internal sealed record TransferPlan(string Folder, string FileName, ChapterTarget Target, string Fingerprint,
    string? Ticket, bool Stale, IntakeOffer? Intake = null);

internal sealed partial class NativeExtensionStore
{
    // Offline preparation only. No dispatch, grant creation or implicit permission to download.
    internal TransferPlan? TransferReview(TransferReviewRequest request, Guid owner, CancellationToken token) =>
        request.Action == "inspect" && IntakeEnabled ? InspectIntake(request, owner, token) :
            ResolveReview(request, owner, token, false);

    private TransferPlan? ResolveReview(TransferReviewRequest request, Guid owner, CancellationToken token, bool recorded)
    {
        if (request.Link is not { } key || owner == Guid.Empty ||
            new[] { key.WorkId, key.Package, key.SourceId, key.RemoteId }.Any(string.IsNullOrWhiteSpace) ||
            !Guid.TryParseExact(request.ReleaseId,"D",out var release) || release == Guid.Empty ||
            !Guid.TryParseExact(request.Decision,"D",out _) ||
            request.Action is not ("inspect" or "queue" or "cancel")) throw ReviewChanged();
        token.ThrowIfCancellationRequested();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: request.Action == "inspect");
        using var scope = Command(db, tx, "SELECT 1 FROM extension_episode_destination WHERE " + DestinationScope +
            " AND decision_id=$decision AND release_id=$release",
            ("$owner",owner), ("$pkg",key.Package), ("$src",key.SourceId), ("$remote",key.RemoteId),
            ("$work",key.WorkId), ("$decision",request.Decision), ("$release",request.ReleaseId));
        if (scope.ExecuteScalar() == null) throw ReviewChanged();
        if (request.Action == "cancel")
        {
            if (!Guid.TryParseExact(request.Expected,"D",out _)) throw ReviewChanged();
            using var remove = Command(db, tx, """
                DELETE FROM extension_transfer_review WHERE owner_id=$owner AND decision_id=$decision AND ticket=$ticket
                """, ("$owner",owner), ("$decision",request.Decision), ("$ticket",request.Expected));
            if (remove.ExecuteNonQuery() != 1) throw ReviewChanged();
            tx.Commit();
            return null;
        }
        using var cmd = Command(db, tx, """
            SELECT f.path,d.path_digest,d.package_sha256,d.signer,d.release_json,m.chapter_id,
                   q.fingerprint,q.ticket,d.root_id
            FROM extension_episode_destination d
            JOIN library_folder f ON f.root_id=d.root_id AND f.managed=1 AND f.kind='import'
            JOIN extension_chapter_match m USING(package_name,source_id,remote_id,release_id,package_sha256,release_json)
            JOIN extension_work_link l USING(package_name,source_id,remote_id,signer)
            JOIN extension_chapter_snapshot s ON s.package_name=d.package_name AND s.source_id=d.source_id
                AND s.remote_id=d.remote_id AND s.package_sha256=d.package_sha256
            LEFT JOIN extension_transfer_review q ON q.decision_id=d.decision_id AND q.owner_id=d.owner_id
            WHERE d.decision_id=$decision AND d.owner_id=$owner AND d.work_id=$work
              AND l.package_sha256=d.package_sha256
              AND EXISTS (SELECT 1 FROM json_each(s.releases) WHERE value=json(d.release_json))
              AND $recorded = EXISTS (SELECT 1 FROM extension_archive_intent a WHERE a.owner_id=d.owner_id
                AND a.package_name=d.package_name AND a.source_id=d.source_id
                AND a.remote_id=d.remote_id AND a.release_id=d.release_id)
            """, ("$decision",request.Decision), ("$owner",owner), ("$work",key.WorkId), ("$recorded",recorded));
        string folder, chapter, binding;
        string? ticket, previous;
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read()) throw ReviewChanged();
            folder = row.GetString(0);
            chapter = row.GetString(5);
            binding = Fingerprint(request.Decision, key.WorkId, key.Package, key.SourceId, key.RemoteId,
                request.ReleaseId, folder, row.GetString(1), row.GetString(2), row.GetString(3),
                row.GetString(4), row.GetString(8));
            previous = row.IsDBNull(6) ? null : row.GetString(6);
            ticket = row.IsDBNull(7) ? null : row.GetString(7);
        }
        var target = LibraryStore.LinkedChapterTargets(tx, key.WorkId, owner)
            .SingleOrDefault(t => t.Id == chapter && !t.Local) ?? throw ReviewChanged();
        var fingerprint = Fingerprint(binding, JsonSerializer.Serialize(target));
        if (request.Action == "queue")
        {
            if (request.Expected != fingerprint || (previous != null && previous != fingerprint)) throw ReviewChanged();
            if (ticket == null)
            {
                ticket = Guid.NewGuid().ToString("D");
                using var add = Command(db, tx, """
                    INSERT INTO extension_transfer_review(decision_id,owner_id,ticket,fingerprint)
                    SELECT $decision,$owner,$ticket,$fingerprint WHERE
                        (SELECT count(*) FROM extension_transfer_review WHERE owner_id=$owner)<100
                    """, ("$decision",request.Decision), ("$owner",owner), ("$ticket",ticket),
                    ("$fingerprint",fingerprint));
                if (add.ExecuteNonQuery() != 1) throw new NativeExtensionFailure(409,"Review queue full.");
            }
        }
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new(folder, $"episode-{release:D}.cbz", target, fingerprint, ticket,
            previous != null && previous != fingerprint);
    }
}
