using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record IntakeOffer(string Action, string Revision, Guid? Confirmation);
internal sealed record IntakeConfirmation(Guid Confirmation, string Action);

internal sealed partial class NativeExtensionStore
{
    private sealed record IntakeChoice(Guid Owner, EpisodeDispatch Request, string Action, Guid Root,
        ArchiveReceipt? Receipt, ArchiveImportReview? Review)
    {
        internal int Used;
    }

    private TransferPlan InspectIntake(TransferReviewRequest request, Guid owner, CancellationToken token)
    {
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT d.root_id,d.package_sha256,a.receipt,a.staged_file
            FROM extension_episode_destination d LEFT JOIN extension_archive_intent a USING(owner_id,decision_id)
            WHERE d.owner_id=$owner AND d.decision_id=$decision
            """, ("$owner",owner), ("$decision",request.Decision));
        Guid root;
        string revision;
        ArchiveReceipt? receipt;
        bool staged;
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read()) throw ReviewChanged();
            root = Guid.Parse(row.GetString(0));
            revision = row.GetString(1);
            receipt = row.IsDBNull(2) ? null :
                JsonSerializer.Deserialize<ArchiveReceipt>(row.GetString(2)) ?? throw ReviewChanged();
            staged = !row.IsDBNull(3);
        }
        var plan = ResolveReview(request, owner, token, receipt != null) ?? throw ReviewChanged();
        if (plan.Stale || plan.Ticket == null) return plan;
        // An ordinary saved review never confers the right to publish. Only an
        // installed, pinned isolated reader can supply this exact episode.
        var (source, snapshot) = ReadSnapshot(request.Link);
        if (source == null || !InstalledSourceWorker.Qualified(source) || source.PackageSha256 != revision)
            return plan;
        var grant = ResolveTransfer(new(request.Link, snapshot.RefreshedAt ?? throw ReviewChanged(),
            request.ReleaseId,plan.Target.Id),owner,episodeJournal:true);
        if (grant.Source != source || (receipt != null && receipt.Grant != grant)) throw ReviewChanged();
        TransferPlan Offer(string action, Guid session = default, ArchiveImportReview? review = null)
        {
            var id = Guid.NewGuid();
            var dispatch = new EpisodeDispatch(request.Link, request.ReleaseId, request.Decision,
                plan.Ticket, plan.Fingerprint, session);
            selections.Set(id, new IntakeChoice(owner,dispatch,action,root,receipt,review),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(2)));
            return plan with { Intake = new(action,revision,id) };
        }

        if (receipt == null)
        {
            foreach (var id in directPages.Keys.OfType<Guid>())
            {
                if (directPages.Get<OpenPages>(id) is not { Link: { } link } open ||
                    link.WorkId != request.Link.WorkId || open.Hit.RemoteId != request.Link.RemoteId ||
                    open.Hit.Source.PackageSha256 != revision || open.Hit.Source.Package != request.Link.Package ||
                    open.Hit.Source.SourceId != request.Link.SourceId || !InstalledSourceWorker.Qualified(open.Hit.Source))
                    continue;
                if (link.Series == open.Hit && grant.Source == open.Hit.Source &&
                    grant.Release.EpisodePath == open.Episode.Path && grant.Release.Title == open.Episode.Title &&
                    EpisodeRelease(open.Hit,open.Episode.Path,open.Episode.Title,open.Images) == grant.Release)
                    return Offer("publish",id);
            }
            return plan with { Intake = new("reopen",revision,null) };
        }
        if (receipt.Ticket != plan.Ticket || receipt.ReviewFingerprint != plan.Fingerprint) throw ReviewChanged();
        if (staged) return plan with { Intake = new("submitted",revision,null) };
        if (receipt.Preparing != null) return Offer("retire");
        using var scan = Command(db,null, """
            SELECT f.id,f.content_id FROM library_file f JOIN library_content c ON c.id=f.content_id
            WHERE f.root_id=$root AND f.relative_path=$path AND f.size=$size AND c.sha256=$sha
            """, ("$root",root), ("$path",plan.FileName), ("$size",receipt.Length),
            ("$sha",Convert.FromHexString(receipt.Digest)));
        using var file = scan.ExecuteReader();
        if (!file.Read()) return Offer("scan");
        var review = new ArchiveImportReview(file.GetString(0),file.GetString(1),plan.Target);
        if (file.Read()) throw ReviewChanged();
        return Offer("stage",review:review);
    }

    internal async Task ConfirmIntakeAsync(IntakeConfirmation input, Guid owner, LibraryStore library,
        LibraryScanQueue scans, CancellationToken token)
    {
        if (selections.Get<IntakeChoice>(input.Confirmation) is not { } choice ||
            choice.Owner != owner || input.Action != choice.Action || Interlocked.Exchange(ref choice.Used,1) != 0)
            throw ReviewChanged();
        selections.Remove(input.Confirmation);
        var request = choice.Request;
        var plan = RequireTicket(request,owner,choice.Receipt != null,token);
        var decision = Guid.Parse(request.Decision);
        if (choice.Action == "retire" && choice.Receipt?.Preparing != null)
        {
            // Compare-and-delete only an unarmed preparation. The publisher must win its
            // durable compare-and-swap before it may enter the final placement transaction.
            if (!directSlot.Wait(0,token)) throw ReviewChanged();
            try
            {
                using var db = Open();
                using var remove = Command(db,null, """
                    DELETE FROM extension_archive_intent WHERE decision_id=$decision AND owner_id=$owner
                      AND receipt=$receipt AND staged_file IS NULL
                    """, ("$decision",request.Decision), ("$owner",owner),
                    ("$receipt",JsonSerializer.Serialize(choice.Receipt)));
                if (remove.ExecuteNonQuery() != 1) throw ReviewChanged();
                return;
            }
            finally { directSlot.Release(); }
        }
        if (choice.Action == "publish") await DispatchEpisodeAsync(request,owner,token);
        else
        {
            var verified = RecoverEpisode(owner,decision,request.Ticket,token);
            if (verified != choice.Receipt) throw ReviewChanged();
            if (choice.Action == "stage" && choice.Review is { } draft)
            {
                StageReviewedArchive(owner,plan.Folder,decision,verified.Grant.Key,draft,token);
                return;
            }
            if (choice.Action != "scan") throw ReviewChanged();
        }
        token.ThrowIfCancellationRequested();
        if (!library.TryGetRoot(choice.Root,out var root) || root == null || root.Path != plan.Folder)
            throw ReviewChanged();
        scans.Queue(root,false);
    }
}
