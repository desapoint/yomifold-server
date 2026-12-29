using MangaOrganizer.Server;

internal static class MangaDexDiscoverySmoke
{
    internal static void Run()
    {
        var source = new DiscoverySource(MangaDexDiscovery.Package, MangaDexDiscovery.Signer,
            "2499283573021220255", MangaDexDiscovery.Revision);
        SnapshotTest().GetAwaiter().GetResult();
        var seriesId = Guid.NewGuid();
        var releaseId = Guid.NewGuid();
        var feedUrl = MangaDexDiscovery.ChapterUrl(source, seriesId, 3);
        if (feedUrl.GetLeftPart(UriPartial.Path) != $"https://api.mangadex.org/manga/{seriesId:D}/feed" ||
            !feedUrl.Query.Contains("offset=150&") || !feedUrl.Query.Contains("translatedLanguage%5B%5D=en"))
            throw new Exception("Unexpected chapter plan.");
        byte[] Page(Guid parent, string? external = null) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {
            result = "ok", total = 1, offset = 0,
            data = new[] { new { id = releaseId, type = "chapter",
                relationships = new[] { new { type = "manga", id = parent } },
                attributes = new { chapter = "2.5", volume = "1", translatedLanguage = "en",
                    title = "Generated", pages = 3, version = 2, externalUrl = external } } }
        });
        var feed = MangaDexDiscovery.ChapterPage(Page(seriesId), source, seriesId, 0);
        if (feed.Partial || feed.Releases.Single() != new SourceRelease(releaseId.ToString(), 2, "2.5", "1", "en", "Generated", 3)
            || MangaDexDiscovery.ChapterPage(Page(seriesId, "https://example.invalid"), source, seriesId, 0).Releases.Length != 0)
            throw new Exception("Release identity or external reader failure.");
        try
        {
            MangaDexDiscovery.ChapterPage(Page(Guid.NewGuid()), source, seriesId, 0);
            throw new Exception("Accepted another work's release.");
        }
        catch (InvalidDataException) { }
        var english = new NativeExtensionSource(source.SourceId, "MangaDex", "en");
        var package = new NativeStoredExtension("fixture", "https://example.invalid", source.Package, "MangaDex",
            106009, "1.6.9", "1.6", source.Signer, MangaDexDiscovery.Revision169, [english], "now", "verified-stored-runtime-unavailable");
        if (!MangaDexDiscovery.Matches(package, english) ||
            MangaDexDiscovery.Matches(package with { Sha256 = MangaDexDiscovery.Revision }, english) ||
            MangaDexDiscovery.Matches(package with { VersionCode = 106010 }, english) ||
            MangaDexDiscovery.Matches(package, english with { Language = "fr" }))
            throw new Exception("MangaDex version or source mismatch.");
        var search = new DiscoveryQuery(DiscoveryMode.Search, 2, "x&offset=77#fragment");
        var filtered = search with { Filters = new Dictionary<string,string> { ["status"] = "completed" } };
        if (!MangaDexDiscovery.Plan(source,filtered).Query.Contains("status%5B%5D=completed"))
            throw new Exception("Missing publication status.");
        try
        {
            MangaDexDiscovery.Plan(source, search with { Filters = new Dictionary<string,string> { ["status"] = "completed&limit=20" } });
            throw new Exception("Unvalidated search filter.");
        }
        catch (ArgumentException) { }
        var plan = MangaDexDiscovery.Plan(source, search);
        if (plan.GetLeftPart(UriPartial.Path) != "https://api.mangadex.org/manga" ||
            !plan.Query.Contains("title=x%26offset%3D77%23fragment") || !plan.Query.Contains("offset=3&") ||
            !plan.Query.Contains("contentRating%5B%5D=safe") ||
            !plan.Query.Contains("availableTranslatedLanguage%5B%5D=en") || plan.Fragment != "")
            throw new Exception("Unsafe metadata plan.");
        foreach (var other in new[] { source with { Package = "org.other.test" },
            source with { SourceId = "42" }, source with { Signer = new string('0', 64) },
            source with { PackageSha256 = new string('a', 64) } })
        {
            try { MangaDexDiscovery.Plan(other, search); throw new Exception("Unexpected MangaDex approval."); }
            catch (InvalidOperationException) { }
        }
        var result = MangaDexDiscovery.Parse("""
            {"result":"ok","offset":0,"total":4,"data":[
                {"type":"manga","id":"11111111-1111-1111-1111-111111111111","attributes":{"contentRating":"safe","title":{"ja-ro":"Alpha"},
                    "year":2020,"description":{"en":"Generated summary"},"originalLanguage":"ja","status":"completed"},
                    "relationships":[{"type":"cover_art","attributes":{"fileName":"../wrong.jpg"}},
                        {"type":"cover_art","attributes":{"fileName":"test.png"}}]},
                {"type":"manga","id":"22222222-2222-2222-2222-222222222222","attributes":{"contentRating":"suggestive","title":{"en":"Beta"}}},
                {"type":"manga","id":"not-an-id","attributes":{"contentRating":"safe","title":{"en":"Gamma"}}}]}
            """u8.ToArray(), 1);
        if (!result.HasNext || result.Items.Single().Title != "Alpha") throw new Exception("Metadata filtering failed.");
        if (result.Items.Single().Metadata != new SourceMetadata("Generated summary","completed",2020,"ja",
            "https://uploads.mangadex.org/covers/11111111-1111-1111-1111-111111111111/test.png"))
            throw new Exception("Source metadata or cover validation failed.");
        Console.WriteLine("Passed MangaDex plan, identity and metadata checks.");
    }

    private sealed class Generated : IDiscoveryTransport, IChapterFeed
    {
        public bool Offline;
        public int Revision = 1;
        public Task<DiscoveryPage> FetchAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
            => throw new NotSupportedException();

        public Task<SourceFeed> ReadAsync(DiscoverySource source, Guid series, CancellationToken token)
        {
            if (Offline && source.SourceId == "1") throw new IOException();
            return Task.FromResult(new SourceFeed([new(series.ToString(), Revision, "2", null, "en", source.SourceId, 4)], false));
        }
    }

    private static async Task SnapshotTest()
    {
        var directory = Directory.CreateTempSubdirectory("chapter-cache-");
        try
        {
            DatabaseMigrations.Apply(directory.FullName);
            using var db = ServerStore.CreateConnection(directory.FullName);
            db.Open();
            using var cmd = db.CreateCommand();
            byte[] bytes = [1, 2, 3];
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var artifacts = Directory.CreateDirectory(Path.Combine(directory.FullName, "native-extension-artifacts"));
            var file = Path.Combine(artifacts.FullName, hash + ".apk");
            await File.WriteAllBytesAsync(file, bytes);
            var a = new ChapterLink("work", "org.synthetic.dual", "1", Guid.NewGuid().ToString());
            var b = a with { SourceId = "2" };
            cmd.Parameters.AddWithValue("$hash", hash);
            cmd.Parameters.AddWithValue("$signer", new string('a', 64));
            cmd.Parameters.AddWithValue("$remote", a.RemoteId);
            cmd.Parameters.AddWithValue("$root", Guid.NewGuid());
            cmd.CommandText = """
                INSERT INTO catalog_work(id,first_key) VALUES ('work','generated');
                INSERT INTO catalog_work_alias(work_key,work_id) VALUES ('generated','work');
                INSERT INTO canonical_chapter(id,work_key,source,volume,label,kind)
                    VALUES ('gap','generated','','','2','chapter');
                INSERT INTO chapter_publication_declaration VALUES ('gap','owner',1,1,'now');
                INSERT INTO library_root(id,path_key,state) VALUES ($root,'generated-root','complete');
                INSERT INTO library_folder(root_id,path,kind) VALUES ($root,'generated-root','both');
                INSERT INTO library_content(id,sha256) VALUES ('content',zeroblob(32));
                INSERT INTO library_file(id,root_id,relative_path,extension,size,modified_at,content_id,series_key,chapter_hint)
                    VALUES ('file',$root,'Sample/Ch.1.cbz','cbz',30,'2026-01-01','content','sample','1');
                INSERT INTO series_metadata(id,series_key,title,kind,updated_at)
                    VALUES ('generated','sample','Sample','manga','now');
                INSERT INTO series_metadata_binding VALUES ($root,'sample','generated');
                INSERT INTO canonical_chapter(id,work_key,source,volume,label,kind)
                    VALUES ('local','generated','','','1','chapter');
                INSERT INTO content_metadata(content_id,metadata_id) VALUES ('content','generated');
                INSERT INTO content_chapter VALUES ('content','','1');
                INSERT INTO native_extension_installed VALUES
                    ('org.synthetic.dual','fixture','https://example.invalid','Synthetic',1,'1.4.1','1.4',$signer,$hash,
                     '[{"id":"1","name":"A","language":"en"},{"id":"2","name":"B","language":"en"}]',
                     'now','verified-stored-runtime-unavailable');
                INSERT INTO extension_work_link VALUES
                    ('org.synthetic.dual','1',$remote,$signer,$hash,'work','now'),
                    ('org.synthetic.dual','2',$remote,$signer,$hash,'work','now');
                """;
            cmd.ExecuteNonQuery();
            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
            var generated = new Generated();
            using var store = new NativeExtensionStore(directory.FullName, builder.Configuration, builder.Environment,
                new ApprovedDiscovery(new ExtensionDiscovery(generated), _ => new(true,true,true,false), Chapters: generated));
            await store.SetEnabledAsync(true, default);
            var saved = await store.RefreshChaptersAsync(a, default);
            generated.Offline = true;
            try { await store.RefreshChaptersAsync(a, default); throw new Exception("Outage accepted."); }
            catch (NativeExtensionFailure e) when (e.Status == 502) { }
            await store.RefreshChaptersAsync(b, default);
            await store.RefreshChaptersAsync(b, default);
            if (store.Chapters(a).Feed.Releases.Single() != saved.Feed.Releases.Single() ||
                store.Chapters(b).Feed.Releases.Single().Title != "2") throw new Exception("Source cache collision.");
            try { store.Chapters(a with { WorkId = "other" }); throw new Exception("Cross-work read."); }
            catch (NativeExtensionFailure e) when (e.Status == 404) { }
            var owner = Guid.NewGuid();
            cmd.Parameters.AddWithValue("$owner", owner);
            cmd.CommandText = """
                INSERT INTO reading_progress(owner_id,content_id,page_index,page_count,revision,updated_at,scroll_offset,manifest)
                VALUES ($owner,'content',2,4,3,'2026-01-01',57,$hash)
                """;
            cmd.ExecuteNonQuery();
            var match = new ReleaseMatch(a, saved.RefreshedAt!, saved.Feed.Releases.Single().Id, null, "gap");
            await store.MatchReleaseAsync(match, owner, default);
            StockLinkReviewSmoke.Run(db);
            await ReviewedTransferSmoke.Run(directory.FullName, store, owner, new(a, match.RefreshedAt, match.ReleaseId, "gap"));
            var review = store.ReviewReleases(a, owner);
            if (!review.Targets.Any(x => x.Id == "local" && x.Local) || review.Targets.Single(x => x.Id == "gap").Local || review.Matches[match.ReleaseId] != "gap" ||
                store.ReviewReleases(b, owner).Matches.Count != 0) throw new Exception("Gap or source identity lost.");
            var other = match with { Link = b, RefreshedAt = store.Chapters(b).RefreshedAt! };
            await store.MatchReleaseAsync(other, owner, default);
            if (store.ReviewReleases(b, owner).Matches[match.ReleaseId] != "gap")
                throw new Exception("Second source could not fill the same gap.");
            foreach (var invalid in new[] { match, match with { Expected = "gap", ChapterId = "other" },
                match with { Expected = "gap", ChapterId = null, RefreshedAt = "old" } })
            {
                try { await store.MatchReleaseAsync(invalid, owner, default); throw new Exception("Invalid review accepted."); }
                catch (NativeExtensionFailure e) when (e.Status == 409) { }
            }
            await store.MatchReleaseAsync(match with { Expected = "gap", ChapterId = null }, owner, default);
            try
            {
                store.AuthorizeTransfer(new(a, match.RefreshedAt, match.ReleaseId, "gap"), owner);
                throw new Exception("Removed match authorized.");
            }
            catch (NativeExtensionFailure e) when (e.Status == 409) { }
            if (store.ReviewReleases(a, owner).Matches.Count != 0) throw new Exception("Undo failed.");
            if (store.ReviewReleases(b, owner).Matches[match.ReleaseId] != "gap")
                throw new Exception("Undo crossed sources.");
            generated.Revision++;
            await store.RefreshChaptersAsync(b, default);
            if (store.ReviewReleases(b, owner).Matches.Count != 0) throw new Exception("Old revision reused.");
            cmd.CommandText = """
                SELECT COUNT(*) FROM reading_progress WHERE owner_id=$owner AND content_id='content'
                  AND page_index=2 AND page_count=4 AND revision=3 AND scroll_offset=57 AND manifest=$hash
                """;
            if ((long)cmd.ExecuteScalar()! != 1) throw new Exception("Review changed local progress.");
            await File.WriteAllBytesAsync(file, [4]);
            try { await store.RefreshChaptersAsync(b, default); throw new Exception("Changed package accepted."); }
            catch (NativeExtensionFailure e) when (e.Status == 409) { }
        }
        finally { directory.Delete(true); }
    }
}
