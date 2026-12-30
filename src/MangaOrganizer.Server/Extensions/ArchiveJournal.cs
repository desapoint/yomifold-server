using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record ArchiveImportReview(string FileId, string ContentId, ChapterTarget Chapter);

internal sealed partial class NativeExtensionStore
{
    internal void RecordIntent(Guid owner, string folder, ArchiveReceipt receipt, CancellationToken token)
    {
        if (receipt.File is not { Links: 1, Index: > 0 } ||
            receipt.Length is < 1 or > ReviewedPageTransfer.ChapterLimit + 65536 ||
            receipt.Digest is not { Length: 64 } || !receipt.Digest.All(char.IsAsciiHexDigitLower))
            throw ReviewChanged();
        Journal(owner, folder, receipt.Decision, receipt.Grant.Key, receipt, token);
    }

    internal ArchiveReceipt RecoverIntent(Guid owner, string folder, Guid decision, TransferKey key, CancellationToken token)
    {
        var saved = Journal(owner, folder, decision, key, null, token);
        if (saved.Preparing != null) throw ReviewChanged();
        saved.Verify(folder, saved.Grant, decision, () =>
        {
            if (Journal(owner, folder, decision, key, null, token) != saved) throw ReviewChanged();
        }, token);
        return saved;
    }

    // An explicit, reviewed draft only. Never infer a canonical chapter from the file name.
    internal void StageReviewedArchive(Guid owner, string folder, Guid decision, TransferKey key,
        ArchiveImportReview review, CancellationToken token)
    {
        var verified = RecoverIntent(owner, folder, decision, key, token);
        Journal(owner, folder, decision, key, null, token, review, verified);
    }

    private ArchiveReceipt Journal(Guid owner, string folder, Guid decision, TransferKey key,
        ArchiveReceipt? pending, CancellationToken token,
        ArchiveImportReview? review = null, ArchiveReceipt? verified = null, Action? place = null)
    {
        token.ThrowIfCancellationRequested();
        if (owner == Guid.Empty || decision == Guid.Empty || !Path.IsPathFullyQualified(folder) ||
            RegularFile.DirectoryIdentity(folder) is not { } identity) throw ReviewChanged();
        var grant = ResolveTransfer(key, owner, episodeJournal: true);
        var link = key.Link;
        using var db = Open();
        if (pending != null)
        {
            using var sync = Command(db, null, "PRAGMA synchronous=FULL");
            sync.ExecuteNonQuery();
        }
        // Only the final pinned no-replace operation runs under the writer lock. No hashing or network.
        using var tx = db.BeginTransaction(deferred: pending == null && review == null && place == null);
        CheckTransfer(db, tx, grant);
        using var scope = Command(db, tx, """
            SELECT d.root_id,d.path_digest FROM extension_episode_destination d
            JOIN library_folder f ON f.root_id=d.root_id
            JOIN library_root r ON r.id=f.root_id
            WHERE d.owner_id=$owner AND d.decision_id=$decision AND d.work_id=$work
              AND d.package_name=$pkg AND d.source_id=$source AND d.remote_id=$remote
              AND d.release_id=$release AND d.signer=$signer AND d.package_sha256=$hash
              AND d.release_json=$json AND f.kind='import' AND f.managed=1 AND f.path=$path
              AND r.state NOT IN ('unavailable','queued','scanning','paused')
            """, ("$owner",owner), ("$decision",decision.ToString("D")), ("$work",link.WorkId),
            ("$pkg",link.Package), ("$source",link.SourceId), ("$remote",link.RemoteId),
            ("$release",key.ReleaseId), ("$signer",grant.Source.Signer), ("$hash",grant.Source.PackageSha256),
            ("$json",JsonSerializer.Serialize(grant.Release)), ("$path",folder));
        string root, digest;
        using (var row = scope.ExecuteReader())
        {
            if (!row.Read()) throw ReviewChanged();
            root = row.GetString(0);
            digest = row.GetString(1);
        }
        if (digest != Fingerprint(root, folder, identity)) throw ReviewChanged();
        if (pending != null)
        {
            using var insert = Command(db, tx, """
                INSERT INTO extension_archive_intent
                    (decision_id,owner_id,package_name,source_id,remote_id,release_id,root_id,path_digest,receipt)
                VALUES ($decision,$owner,$pkg,$src,$remote,$release,$root,$digest,$receipt)
                ON CONFLICT DO NOTHING
                """, ("$decision",decision.ToString("D")), ("$owner",owner), ("$pkg",link.Package),
                ("$src",link.SourceId), ("$remote",link.RemoteId), ("$release",key.ReleaseId),
                ("$root",root), ("$digest",digest), ("$receipt",JsonSerializer.Serialize(pending)));
            insert.ExecuteNonQuery();
        }
        using var read = Command(db, tx, """
            SELECT receipt FROM extension_archive_intent WHERE decision_id=$decision AND owner_id=$owner
                AND root_id=$root AND path_digest=$digest
            """, ("$decision",decision.ToString("D")), ("$owner",owner), ("$root",root), ("$digest",digest));
        if (read.ExecuteScalar() is not string json || JsonSerializer.Deserialize<ArchiveReceipt>(json) is not { } saved ||
            saved.Grant != grant || saved.DirectoryId != identity || saved.Decision != decision ||
            (pending != null && saved != pending)) throw ReviewChanged();
        token.ThrowIfCancellationRequested();
        if (InstalledSourceWorker.Qualified(grant.Source))
        {
            if (saved.Ticket == null || saved.ReviewFingerprint == null) throw ReviewChanged();
            using var ticket = Command(db, tx, """
                SELECT 1 FROM extension_transfer_review WHERE owner_id=$owner AND decision_id=$decision
                    AND ticket=$ticket AND fingerprint=$fingerprint
                """, ("$owner",owner), ("$decision",decision.ToString("D")), ("$ticket",saved.Ticket),
                ("$fingerprint",saved.ReviewFingerprint));
            if (ticket.ExecuteScalar() == null) throw ReviewChanged();
            var target = LibraryStore.LinkedChapterTargets(tx, link.WorkId, owner)
                .SingleOrDefault(t => t.Id == key.ChapterId && !t.Local) ?? throw ReviewChanged();
            var binding = Fingerprint(decision.ToString("D"), link.WorkId, link.Package, link.SourceId, link.RemoteId,
                key.ReleaseId, folder, digest, grant.Source.PackageSha256, grant.Source.Signer,
                JsonSerializer.Serialize(grant.Release), root);
            if (Fingerprint(binding, JsonSerializer.Serialize(target)) != saved.ReviewFingerprint) throw ReviewChanged();
        }
        if (review != null)
        {
            if (verified != saved || review.Chapter.Id != key.ChapterId || review.Chapter.Local ||
                string.IsNullOrWhiteSpace(review.Chapter.Label) ||
                !LibraryStore.LinkedChapterTargets(tx, link.WorkId, owner).Contains(review.Chapter))
                throw ReviewChanged();
            using var file = Command(db, tx, """
                SELECT 1 FROM library_file f JOIN library_content c ON c.id=f.content_id
                WHERE f.id=$file AND f.content_id=$content AND f.root_id=$root AND f.relative_path=$path
                    AND f.size=$size AND c.sha256=$sha
                """, ("$file",review.FileId), ("$content",review.ContentId), ("$root",root),
                ("$path",$"episode-{Guid.ParseExact(key.ReleaseId, "D"):D}.cbz"),
                ("$size",saved.Length), ("$sha",Convert.FromHexString(saved.Digest)));
            if (file.ExecuteScalar() == null) throw ReviewChanged();
            var chapter = JsonSerializer.Serialize(review.Chapter);
            using var claim = Command(db, tx, """
                UPDATE extension_archive_intent SET staged_file=$file, staged_content=$content, staged_chapter=$chapter
                WHERE decision_id=$decision AND owner_id=$owner AND staged_file IS NULL
                """, ("$decision",decision.ToString("D")), ("$owner",owner), ("$file",review.FileId),
                ("$content",review.ContentId), ("$chapter",chapter));
            if (claim.ExecuteNonQuery() != 1 ||
                !LibraryStore.StageArchiveCoverage(tx, root, review)) throw ReviewChanged();
            token.ThrowIfCancellationRequested();
        }
        if (place != null)
        {
            // Revocation and placement serialize on this writer. Cancellation observed
            // before the syscall wins. Once linked, recovery must retain the receipt.
            if (verified != saved || saved.Ticket == null || saved.Preparing != null) throw ReviewChanged();
            token.ThrowIfCancellationRequested();
            place();
        }
        tx.Commit();
        return saved;
    }
}
