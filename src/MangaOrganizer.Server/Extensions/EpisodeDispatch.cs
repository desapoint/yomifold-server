using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

// Internal only. Never accept page data, a filename, or an intake path from a client.
internal sealed record EpisodeDispatch(ChapterLink Link, string ReleaseId, string Decision,
    string Ticket, string Fingerprint, Guid Session);

internal sealed class LinkedSessionPages(byte[][] images) : IReviewedPageProvider
{
    public Task<PageSession> OpenAsync(TransferGrant grant, Action authorize, CancellationToken token)
    {
        void Verify(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            authorize();
            var link = grant.Key.Link;
            var release = grant.Release;
            if (grant.Source.Package != link.Package || grant.Source.SourceId != link.SourceId ||
                release.EpisodePath == null || release.Title == null || images.Length != release.Pages ||
                grant.Key.ReleaseId != release.Id || images.Sum(page => (long)page.Length) > ReviewedPageTransfer.ChapterLimit)
                throw new InvalidDataException();
            DirectReading.CheckPath(link.RemoteId, release.EpisodePath);
            if (NativeExtensionStore.EpisodeRelease(new(grant.Source, link.RemoteId),
                release.EpisodePath, release.Title, images) != release) throw new InvalidDataException();
        }
        Verify(token);
        int next = 0;
        return Task.FromResult(new PageSession((index, limit, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (index != next++ || index >= images.Length || images[index].Length > limit)
                throw new InvalidDataException();
            return Task.FromResult(new PagePayload(images[index], "image/jpeg"));
        }, ct =>
        {
            if (next != images.Length) throw new InvalidDataException();
            Verify(ct);
            return Task.CompletedTask;
        }));
    }
}

internal sealed partial class NativeExtensionStore
{
    private TransferPlan RequireTicket(EpisodeDispatch request, Guid owner, bool recorded, CancellationToken token)
    {
        var plan = ResolveReview(new(request.Link, request.ReleaseId, request.Decision, "inspect"), owner, token, recorded);
        if (plan == null || plan.Stale || plan.Fingerprint != request.Fingerprint ||
            !Guid.TryParseExact(request.Ticket, "D", out _) || plan.Ticket != request.Ticket) throw ReviewChanged();
        return plan;
    }

    // Resume only an already-recorded publication. Resolve the path and key from the
    // server journal, never from the reader or caller, and repeat all current checks.
    internal ArchiveReceipt RecoverEpisode(Guid owner, Guid decision, string ticket, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (owner == Guid.Empty || decision == Guid.Empty || !Guid.TryParseExact(ticket, "D", out _))
            throw ReviewChanged();
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT a.receipt,f.path FROM extension_archive_intent a
            JOIN extension_transfer_review q USING(owner_id,decision_id)
            JOIN library_folder f ON f.root_id=a.root_id
            WHERE a.owner_id=$owner AND a.decision_id=$decision AND q.ticket=$ticket
            """, ("$owner",owner), ("$decision",decision.ToString("D")), ("$ticket",ticket));
        ArchiveReceipt saved;
        string folder;
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read()) throw ReviewChanged();
            saved = System.Text.Json.JsonSerializer.Deserialize<ArchiveReceipt>(row.GetString(0)) ?? throw ReviewChanged();
            folder = row.GetString(1);
        }
        if (saved.Ticket != ticket || saved.Decision != decision || !InstalledSourceWorker.Qualified(saved.Grant.Source) ||
            RecoverIntent(owner, folder, decision, saved.Grant.Key, token) != saved) throw ReviewChanged();
        return saved;
    }

    // A foreground operation only. A saved ticket never triggers this on startup.
    internal async Task<ArchiveReceipt> DispatchEpisodeAsync(EpisodeDispatch request, Guid owner, CancellationToken token)
    {
        if (!await directSlot.WaitAsync(0, token)) throw new NativeExtensionFailure(429, "Reader busy.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var ct = deadline.Token;
            var plan = RequireTicket(request, owner, false, ct);
            if (directPages.Get<OpenPages>(request.Session) is not { Link: { } linked } open ||
                linked.WorkId != request.Link.WorkId || linked.Series != open.Hit ||
                open.Hit.RemoteId != request.Link.RemoteId ||
                !InstalledSourceWorker.Qualified(open.Hit.Source)) throw ReviewChanged();
            var snapshot = ReadSnapshot(request.Link).Snapshot;
            var key = new TransferKey(request.Link, snapshot.RefreshedAt ?? throw ReviewChanged(),
                request.ReleaseId, plan.Target.Id);
            var grant = ResolveTransfer(key, owner, episodeJournal: true);
            if (grant.Source != open.Hit.Source || open.Episode.Path != grant.Release.EpisodePath ||
                open.Episode.Title != grant.Release.Title) throw ReviewChanged();
            var decision = Guid.ParseExact(request.Decision, "D");
            var identity = RegularFile.DirectoryIdentity(plan.Folder) ?? throw ReviewChanged();
            if (!AvailableFolder(plan.Folder, plan.FileName)) throw ReviewChanged();
            ArchiveReceipt? intent = null;
            bool enteredPlacement = false;
            void Check()
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(directPages.Get<OpenPages>(request.Session), open)) throw ReviewChanged();
                using var db = Open();
                CheckTransfer(db, null, grant);
                using var cmd = Command(db, null, """
                    SELECT d.root_id,d.path_digest FROM extension_episode_destination d
                    JOIN extension_transfer_review q ON q.decision_id=d.decision_id AND q.owner_id=d.owner_id
                    JOIN library_folder f ON f.root_id=d.root_id
                    WHERE d.owner_id=$owner AND d.decision_id=$decision AND q.ticket=$ticket
                        AND q.fingerprint=$fingerprint AND f.kind='import' AND f.managed=1 AND f.path=$folder
                    """, ("$owner",owner), ("$decision",request.Decision), ("$ticket",request.Ticket),
                    ("$fingerprint",request.Fingerprint), ("$folder",plan.Folder));
                using var row = cmd.ExecuteReader();
                if (!row.Read() || row.GetString(1) != Fingerprint(row.GetString(0), plan.Folder, identity))
                    throw ReviewChanged();
            }
            var transfer = new ReviewedPageTransfer(new LinkedSessionPages(open.Images));
            var archive = await transfer.AcquireAsync(grant, Check, ct);
            void FinalCheck()
            {
                Check();
                if (RequireTicket(request, owner, intent != null, ct) != plan ||
                    ResolveTransfer(key, owner, episodeJournal: true) != grant) throw ReviewChanged();
            }
            try
            {
                PinnedArchivePublication.Publish(plan.Folder, identity, Guid.ParseExact(key.ReleaseId, "D"),
                    archive, FinalCheck, ct, physical =>
                    {
                        FinalCheck();
                        var staged = new ArchiveReceipt(grant, decision, identity, physical,
                            archive.Bytes.Length, archive.Digest, request.Ticket, request.Fingerprint, Guid.NewGuid());
                        RecordIntent(owner, plan.Folder, staged, ct);
                        intent = staged;
                    }, place =>
                    {
                        // Durable boundary before a link can possibly have been attempted.
                        var armed = intent! with { Preparing = null };
                        using (var db = Open())
                        {
                            Execute(db, null, "PRAGMA synchronous=FULL");
                            using var arm = Command(db, null, """
                                UPDATE extension_archive_intent SET receipt=$armed
                                WHERE owner_id=$owner AND decision_id=$decision AND receipt=$prior AND staged_file IS NULL
                                """, ("$owner",owner), ("$decision",request.Decision),
                                ("$prior",System.Text.Json.JsonSerializer.Serialize(intent)),
                                ("$armed",System.Text.Json.JsonSerializer.Serialize(armed)));
                            if (arm.ExecuteNonQuery() != 1) throw ReviewChanged();
                        }
                        intent = armed;
                        Journal(owner, plan.Folder, decision, key, null, ct, verified: armed, place: () =>
                        {
                            if (!ReferenceEquals(directPages.Get<OpenPages>(request.Session), open)) throw ReviewChanged();
                            enteredPlacement = true;
                            place();
                        });
                    });
            }
            catch when (intent != null && !enteredPlacement)
            {
                // This invocation never entered the link syscall. Only retire its exact
                // receipt. After a crash or uncertain link, never infer absence from a path.
                using var db = Open();
                Execute(db, null, """
                    DELETE FROM extension_archive_intent WHERE decision_id=$decision AND owner_id=$owner
                        AND receipt=$receipt AND staged_file IS NULL
                    """, ("$decision",request.Decision), ("$owner",owner),
                    ("$receipt",System.Text.Json.JsonSerializer.Serialize(intent)));
                throw;
            }
            FinalCheck();
            return RecoverIntent(owner, plan.Folder, decision, key, ct);
        }
        finally { directSlot.Release(); }
    }
}
