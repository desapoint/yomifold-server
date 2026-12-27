using MangaOrganizer.Server;

internal static class MangaDexDiscoverySmoke
{
    internal static void Run()
    {
        var source = new DiscoverySource(MangaDexDiscovery.Package, MangaDexDiscovery.Signer,
            "2499283573021220255", MangaDexDiscovery.Revision);
        var english = new NativeExtensionSource(source.SourceId, "MangaDex", "en");
        var package = new NativeStoredExtension("fixture", "https://example.invalid", source.Package, "MangaDex",
            106009, "1.6.9", "1.6", source.Signer, MangaDexDiscovery.Revision169, [english], "now", "verified-stored-runtime-unavailable");
        if (!MangaDexDiscovery.Matches(package, english) ||
            MangaDexDiscovery.Matches(package with { Sha256 = MangaDexDiscovery.Revision }, english) ||
            MangaDexDiscovery.Matches(package with { VersionCode = 106010 }, english) ||
            MangaDexDiscovery.Matches(package, english with { Language = "fr" }))
            throw new Exception("MangaDex version or source mismatch.");
        var search = new DiscoveryQuery(DiscoveryMode.Search, 2, "x&offset=77#fragment");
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
                {"type":"manga","id":"11111111-1111-1111-1111-111111111111","attributes":{"contentRating":"safe","title":{"ja-ro":"Alpha"}}},
                {"type":"manga","id":"22222222-2222-2222-2222-222222222222","attributes":{"contentRating":"suggestive","title":{"en":"Beta"}}},
                {"type":"manga","id":"not-an-id","attributes":{"contentRating":"safe","title":{"en":"Gamma"}}}]}
            """u8.ToArray(), 1);
        if (!result.HasNext || result.Items.Single().Title != "Alpha") throw new Exception("Metadata filtering failed.");
        Console.WriteLine("Passed MangaDex plan, identity and metadata checks.");
    }
}
