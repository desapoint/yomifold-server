using MangaOrganizer.Server;
using Microsoft.Data.Sqlite;

internal static class StockLinkReviewSmoke
{
    internal static void Run(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        var link = new ChapterLink("work", MangaDexDiscovery.Package, "2499283573021220255", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("$p", link.Package);
        cmd.Parameters.AddWithValue("$r", link.RemoteId);
        cmd.Parameters.AddWithValue("$s", MangaDexDiscovery.Signer);
        cmd.Parameters.AddWithValue("$old", MangaDexDiscovery.Revision);
        cmd.Parameters.AddWithValue("$next", MangaDexDiscovery.Stock169);
        cmd.Parameters.AddWithValue("$sameVersion", MangaDexDiscovery.Revision169);
        cmd.CommandText = """
            INSERT INTO series_cover_preference(series_id,label,data) VALUES ('generated','manual',x'1234');
            INSERT INTO catalog_work(id,first_key) VALUES ('previous','previous');
            INSERT INTO catalog_work_redirect VALUES ('previous','work');
            INSERT INTO extension_work_link VALUES
              ($p,'2499283573021220255',$r,$s,$old,'previous','original'),
              ($p,'4505830566611664829',$r,$s,$sameVersion,'work','original'),
              ($p,'6404943692147160087',$r,$s,$old,'work','original');
            INSERT INTO native_extension_installed VALUES
              ($p,'fixture','https://example.invalid','MangaDex',106009,'1.6.9','1.6',$s,$sameVersion,
              '[{"id":"2499283573021220255","name":"MangaDex","language":"en"},{"id":"4505830566611664829","name":"MangaDex","language":"fr"}]',
              'now','verified-stored-runtime-unavailable');
            """;
        cmd.ExecuteNonQuery();
        StockLinkReview Review(ChapterLink input) => NativeExtensionStore.CompareStockLink(tx, input);
        if (Review(link).IdentityMatches) throw new Exception("Version alone accepted");
        tx.Save("upgrade");
        cmd.CommandText = "UPDATE native_extension_installed SET sha256=$next WHERE package_name=$p";
        cmd.ExecuteNonQuery();
        if (Review(link) is not { IdentityMatches: true, Language: "en" } ||
            Review(link with { SourceId = "4505830566611664829" }) is not { IdentityMatches: true, Language: "fr" } ||
            Review(link with { SourceId = "6404943692147160087" }).IdentityMatches)
            throw new Exception("Lost source language boundary");
        var owner = Guid.NewGuid();
        var bind = new StockDecision(link, "bind", Review(link).Fingerprint, null);
        var saved = NativeExtensionStore.ApplyStockDecision(tx, bind, owner);
        if (saved.Decision == null || NativeExtensionStore.ReadBinding(tx, link, Guid.NewGuid()).Decision != null)
            throw new Exception("Invalid owner scope");
        var key = new DiscoverySource(link.Package, MangaDexDiscovery.Signer, link.SourceId, MangaDexDiscovery.Stock169);
        var english = new NativeExtensionSource(key.SourceId, "MangaDex", "en");
        var french = new NativeExtensionSource("4505830566611664829", "MangaDex", "fr");
        var installed = new NativeStoredExtension("fixture", "https://example.invalid", key.Package, "MangaDex",
            106009, "1.6.9", "1.6", key.Signer, key.PackageSha256, [english, french], "now",
            "verified-stored-runtime-unavailable");
        var frKey = key with { SourceId = french.Id };
        if (!InstalledSourceWorker.MatchesFactory(installed, english, key)
            || !InstalledSourceWorker.MatchesFactory(installed, french, frKey)
            || InstalledSourceWorker.MatchesFactory(installed, french, key)
            || InstalledSourceWorker.MatchesFactory(installed with { Sources = [english, english] }, english, key)
            || InstalledSourceWorker.MatchesFactory(installed with { Sources = [french] }, english, key)
            || InstalledSourceWorker.MatchesFactory(installed with { State = "removed" }, english, key)
            || InstalledSourceWorker.MatchesFactory(installed with { Signer = "other" }, english, key)
            || InstalledSourceWorker.MatchesFactory(installed with { Sha256 = MangaDexDiscovery.Revision169 }, english, key))
            throw new Exception("Factory identity mismatch");
        var option = new BrowseOption(key, "MangaDex", "en", new(true, true, true, true), Isolated: true);
        var scoped = NativeExtensionStore.RegisterSearch(installed, option with {
            Preview = true, Modes = new(false, false, true, true), StatusOptions = ["ongoing"], ExecutionNotice = "generated"
        });
        var approvals = new FactoryApprovals();
        if (InstalledSourceWorker.ValidOwnerTitle(" ") || InstalledSourceWorker.ValidOwnerTitle("bad\nquery")
            || InstalledSourceWorker.ValidOwnerTitle(new string('x', 257))) throw new Exception("Invalid title accepted");
        var target = InstalledSourceWorker.OwnerTarget(new(DiscoveryMode.Search, 2, "A&B# +",
            new Dictionary<string,string> { ["status"] = "ongoing" }));
        if (target.Host != "api.mangadex.org" || !target.AbsoluteUri.Contains("title=A%26B%23%20%2B&contentRating%5B%5D=safe")
            || !target.Query.Contains("offset=20")) throw new Exception("Unsafe search plan");
        var first = new BrowseRequest(key, "search", 1, "Yomifold", "ongoing", true, approvals.Approve(owner, scoped, "Yomifold"));
        var second = first with { Page = 2 };
        void Deny(FactoryApprovals store, Guid user, BrowseOption profile, BrowseRequest request)
        {
            try
            {
                using var denied = store.Begin(user, profile, request, default);
                throw new Exception("Unexpected factory approval");
            }
            catch (NativeExtensionFailure) { }
        }
        Deny(new FactoryApprovals(), owner, scoped, first);
        Deny(approvals, Guid.NewGuid(), scoped, first);
        Deny(approvals, owner, scoped with { ApprovalScope = "stale" }, first);
        Deny(approvals, owner, scoped, first with { Identity = frKey });
        Deny(approvals, owner, scoped, first with { Mode = "popular" });
        Deny(approvals, owner, scoped, second);
        using var active = approvals.Begin(owner, scoped, first, default);
        Deny(approvals, owner, scoped, first);
        Deny(approvals, owner, scoped, second);
        approvals.Complete(owner, scoped, first, new([new("one", "One")], true));
        Deny(approvals, owner, scoped, second with { Query = "other" });
        using var next = approvals.Begin(owner, scoped, second, default);
        approvals.Complete(owner, scoped, second, new([new("two", "Two")], false));
        Deny(approvals, owner, scoped, second);
        approvals.Revoke(owner, first.Approval!.Value);
        if (!next.IsCancellationRequested) throw new Exception("Revocation did not cancel the session");
        Deny(approvals, owner, scoped, first);
        var duplicate = first with { Approval = approvals.Approve(owner, scoped, "Yomifold") };
        using var initial = approvals.Begin(owner, scoped, duplicate, default);
        approvals.Complete(owner, scoped, duplicate, new([new("one", "One")], true));
        duplicate = duplicate with { Page = 2 };
        using var repeated = approvals.Begin(owner, scoped, duplicate, default);
        try
        {
            approvals.Complete(owner, scoped, duplicate, new([new("one", "One")], false));
            throw new Exception("Overlapping stock pages accepted");
        }
        catch (NativeExtensionFailure) { }
        var replacement = first with { Approval = approvals.Approve(owner, scoped, "Yomifold") };
        approvals.Clear();
        Deny(approvals, owner, scoped, replacement);
        ReviewedTarget? Target(BrowseOption route, Guid user) =>
            NativeExtensionStore.BrowseLinks(db, route, user, [link.RemoteId], tx)[link.RemoteId];
        if (Target(option, owner) != new ReviewedTarget("work", saved.Decision)
            || Target(option, Guid.NewGuid()) != null
            || Target(option with { Language = "fr" }, owner) != null
            || Target(option with { Identity = key with { PackageSha256 = MangaDexDiscovery.Revision } }, owner) != null
            || Target(option with { Language = "fr", Identity = key with { SourceId = "4505830566611664829" } }, owner) != null)
            throw new Exception("Browse did not isolate reviewed work by owner, language and revision");
        foreach (var bad in new[] { bind, bind with { Action = "revoke", Expected = "stale" },
            bind with { Action = "revoke", Expected = saved.Decision, Fingerprint = "stale" },
            bind with { Link = link with { SourceId = "4505830566611664829" } } })
        {
            try { NativeExtensionStore.ApplyStockDecision(tx, bad, owner); throw new Exception("Accepted stale review"); }
            catch (NativeExtensionFailure failure) when (failure.Status == 409) { }
        }
        tx.Save("revoke");
        if (NativeExtensionStore.ApplyStockDecision(tx, bind with { Action = "revoke", Expected = saved.Decision }, owner)
            .Decision != null) throw new Exception("Revocation failed");
        if (Target(option, owner) != null) throw new Exception("Revoked Browse target retained");
        tx.Rollback("revoke");
        if (Target(option, owner)?.Decision != saved.Decision) throw new Exception("Lost Browse target on rollback");
        if (NativeExtensionStore.ReadBinding(tx, link, owner) != saved) throw new Exception("Rollback lost binding");
        cmd.CommandText = "UPDATE native_extension_installed SET installed_at='reinstalled' WHERE package_name=$p";
        cmd.ExecuteNonQuery();
        if (NativeExtensionStore.ReadBinding(tx, link, owner).Decision != null)
            throw new Exception("Reinstall retained approval");
        try { NativeExtensionStore.ApplyStockDecision(tx, bind, owner); throw new Exception("Stale install accepted"); }
        catch (NativeExtensionFailure e) when (e.Status == 409) { }
        foreach (var sourceId in new[] { link.SourceId, "4505830566611664829" })
        {
            var selection = new ExtensionSelection(new(link.Package, MangaDexDiscovery.Signer,
                sourceId, MangaDexDiscovery.Stock169), link.RemoteId);
            if (ExtensionWorkLinks.Attach(tx, "work", selection) != new WorkLinkResult(WorkLinkOutcome.AlreadyLinked, "work"))
                throw new Exception("Stock identity did not reuse the canonical work");
        }
        cmd.CommandText = """
            SELECT count(*) FROM extension_work_link WHERE package_name=$p AND remote_id=$r AND
              ((source_id='2499283573021220255' AND package_sha256=$old AND work_id='previous') OR
               (source_id='4505830566611664829' AND package_sha256=$sameVersion AND work_id='work'))
            """;
        if (Convert.ToInt64(cmd.ExecuteScalar()) != 2) throw new Exception("Reattachment changed provenance");
        try { Review(link with { WorkId = "other" }); throw new Exception("Wrong work accepted"); }
        catch (NativeExtensionFailure e) when (e.Status == 409) { }
        cmd.CommandText = "UPDATE native_extension_installed SET signer=$old WHERE package_name=$p";
        cmd.ExecuteNonQuery();
        if (Review(link).IdentityMatches) throw new Exception("Changed signer accepted");
        tx.Rollback("upgrade");
        if (Review(link).IdentityMatches) throw new Exception("Stale review survived rollback");
        cmd.CommandText = """
            SELECT (SELECT count(*) FROM extension_work_link WHERE package_name=$p AND linked_at='original')=3
              AND EXISTS (SELECT 1 FROM series_cover_preference WHERE series_id='generated' AND data=x'1234')
              AND EXISTS (SELECT 1 FROM reading_progress WHERE content_id='content' AND page_index=2 AND scroll_offset=57)
              AND EXISTS (SELECT 1 FROM extension_chapter_match WHERE chapter_id='gap')
            """;
        if (Convert.ToInt64(cmd.ExecuteScalar()) != 1) throw new Exception("Review changed library evidence");
        tx.Rollback();
        Console.WriteLine("Adapter identity review, source separation and rollback passed.");
    }
}
