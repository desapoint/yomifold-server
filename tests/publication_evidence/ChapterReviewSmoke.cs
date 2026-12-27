using MangaOrganizer.Server;
using Microsoft.Data.Sqlite;

internal static class ChapterReviewSmoke
{
    private sealed class Synthetic : IDiscoveryTransport
    {
        internal bool FirstOffline;
        public Task<DiscoveryPage> FetchAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
        {
            if (FirstOffline && source.SourceId == "1") throw new IOException("Synthetic outage");
            return Task.FromResult(new DiscoveryPage([new("same-id", "Work A")], false));
        }
    }

    internal static async Task Run(SqliteConnection db)
    {
        var signer = new string('a', 64);
        var hash = new string('b', 64);
        var first = new DiscoverySource("org.synthetic.dual", signer, "1", hash);
        var second = first with { SourceId = "2" };
        var transport = new Synthetic();
        var discovery = new ExtensionDiscovery(transport);
        var enabled = new[] { first, second }.ToDictionary(x => x, _ => new DiscoveryCapabilities(true, true, true, false));
        async Task<List<DiscoveryResult>> Search() => await discovery.BrowseAsync(enabled, [first, second],
            new(DiscoveryMode.Search, 1, "Work A")).ToListAsync();
        var page = await Search();
        var a = page.Single(r => r.Source == first).SelectItem("same-id")!;
        var b = page.Single(r => r.Source == second).SelectItem("same-id")!;
        transport.FirstOffline = true;
        var degraded = await Search();
        if (degraded.Single(r => r.Source == first).Status != DiscoveryStatus.Failed ||
            degraded.Single(r => r.Source == second).SelectItem("same-id") != b)
            throw new Exception("One outage affected both sources.");

        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$signer", signer);
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.CommandText = """
            INSERT OR IGNORE INTO catalog_work(id,first_key) VALUES ('review-work','a-id');
            INSERT OR IGNORE INTO catalog_work_alias(work_key,work_id)
                SELECT 'a-id',id FROM catalog_work WHERE first_key='a-id';
            INSERT INTO canonical_chapter(id,work_key,source,volume,label,kind)
                VALUES ('review-gap','a-id','','','9','chapter');
            INSERT INTO reading_progress(owner_id,content_id,page_index,page_count,revision,updated_at,scroll_offset,manifest)
                VALUES ('review-owner','content',12,139,4,'2026-01-01',321,$hash);
            INSERT INTO native_extension_installed VALUES
                ('org.synthetic.dual','repo','https://example.invalid','Dual',1,'1','1.4',$signer,$hash,
                '[{"id":"1"},{"id":"2"}]','now','verified-stored-runtime-unavailable');
            """;
        cmd.ExecuteNonQuery();
        string Scalar(string sql)
        {
            cmd.CommandText = sql;
            return cmd.ExecuteScalar()?.ToString() ?? throw new Exception(sql);
        }
        var work = Scalar("SELECT work_id FROM catalog_work_alias WHERE work_key='a-id'");
        var count = Scalar("SELECT COUNT(*) FROM catalog_work");
        foreach (var selection in new[] { a, b })
            if (ExtensionWorkLinks.Attach(tx, work, selection).Outcome != WorkLinkOutcome.Added)
                throw new Exception("Reviewed source association failed.");
        var local = Scalar("SELECT content_id FROM content_chapter WHERE chapter='7' AND volume='2'");
        var alt = new ReviewedChapterOffer(work, "target-a", a, "opaque-7", "vol-x", "release");
        var options = ExtensionChapterReview.Read(tx, work, "target-a", [local], [alt, alt with { Series = b }]);
        if (options.HasGapCandidate || options.LocalContent.Single() != "content" || options.Alternatives.Count != 2)
            throw new Exception("Local release or source alternatives lost.");
        var gap = new ReviewedChapterOffer(work, "review-gap", b, "opaque-9", null, "release");
        var missing = ExtensionChapterReview.Read(tx, work, "review-gap", [], [gap, gap,
            gap with { Series = b with { RemoteId = "unlinked" } }]);
        if (!missing.HasGapCandidate || missing.Alternatives.Single() != gap)
            throw new Exception("Expected a single reviewed gap candidate.");
        cmd.CommandText = "UPDATE native_extension_installed SET sha256=$signer WHERE package_name='org.synthetic.dual'";
        cmd.ExecuteNonQuery();
        if (ExtensionChapterReview.Read(tx, work, "review-gap", [], [gap]).HasGapCandidate ||
            Scalar("SELECT COUNT(*) FROM catalog_work") != count ||
            Scalar("SELECT COUNT(*) FROM reading_progress WHERE owner_id='review-owner' AND content_id='content' AND page_index=12 AND page_count=139 AND revision=4 AND scroll_offset=321 AND manifest=$hash") != "1")
            throw new Exception("Stale package, duplicate work or changed reading position.");
        tx.Rollback();
        Console.WriteLine("Passed two-source review, independent outage, gap options and local position preservation.");
    }
}
