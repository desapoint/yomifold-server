using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record OfflinePin(string Package, string Entry, string Signer, string Sha, int Size);

internal sealed partial class NativeExtensionStore
{
    internal void ConfigureOfflineCatalogues()
    {
        var data = new DirectoryInfo(dataDirectory);
        if (data.Name != "data" || data.Parent is not { } temp || !temp.Name.StartsWith("catalogue-") ||
            !File.Exists(Path.Combine(temp.FullName, "fixture.marker"))) throw new InvalidOperationException();
        var root = Environment.GetEnvironmentVariable("OFFLINE_CATALOGUES") ?? throw new InvalidOperationException();
        var pins = JsonSerializer.Deserialize<OfflinePin[]>(File.ReadAllText(Path.Combine(root, "profiles.json")),
            JsonSerializerOptions.Web) ?? throw new InvalidDataException();
        foreach (var pin in pins)
        {
            if (pin.Entry is not ("Direct" or "Collection") || pin.Package != "org.yomifold." + pin.Entry.ToLowerInvariant())
                throw new InvalidDataException();
            reviewedCatalogues.Add(pin.Package, new(pin.Package, pin.Signer, pin.Sha, pin.Size, 1, "1.6.1",
                "1.6", "offline-qualification-v1", new(true, true, true, true),
                pin.Entry == "Direct" ? new("catalogue.example.org", "/popular") : null,
                Latest: pin.Entry == "Collection" ? new("harbor.example.org", "/catalog/latest", true) : null,
                Search: pin.Entry == "Direct" ? new("catalogue.example.org", "/search")
                    : new("harbor.example.org", "/catalog/search", true, OmitDefaults: true)));
        }
        var stock = InstalledSourceWorker.Profile;
        var apk = Environment.GetEnvironmentVariable("CATALOGUE_STOCK_APK") ?? throw new InvalidDataException();
        int size = checked((int)new FileInfo(apk).Length);
        if (size is not (109903 or 109971)) throw new InvalidDataException();
        stock = stock with { PackageSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(apk))) };
        if (!InstalledSourceWorker.Qualified(stock)) throw new InvalidDataException();
        reviewedCatalogues.Add(stock.Package, new(stock.Package, stock.Signer, stock.PackageSha256, size, 106002,
            "1.6.2", "1.6", "offline-stock-v1", new(true, false, false, false), Batch: WorkerMetadata.PopularBatch(),
            Locale: Environment.GetEnvironmentVariable("OFFLINE_CATALOGUE_LOCALE") switch
            {
                "fr-CA" => CatalogueLocale.FrenchCanada,
                "en-US" => CatalogueLocale.EnglishUS,
                _ => throw new InvalidDataException()
            }));
        CatalogueResponses.Inputs = (root, [..pins, new(stock.Package,"Stock",stock.Signer,stock.PackageSha256,size)]);
    }
}

// Replace only the HTTP response layer. The ordinary repository parser, installation,
// verifier, owner checks and database are used throughout.
internal sealed class CatalogueResponses : HttpMessageHandler
{
    internal static (string Root, OfflinePin[] Pins) Inputs;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri is
            "https://catalogue.example.org/popular?page=1" or "https://catalogue.example.org/popular?page=2")
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("Popular") });
        if (request.Method != HttpMethod.Get) throw new HttpRequestException("Expected GET");
        foreach (int page in new[] { 1, 2 })
        {
            var text = request.RequestUri?.AbsoluteUri switch
            {
                var u when u == $"https://catalogue.example.org/search?page={page}&q=map&filter0=1" => "map finished",
                var u when u == $"https://catalogue.example.org/search?page={page}&q=map&filter0=0" => "map open",
                var u when u == $"https://harbor.example.org/catalog/latest?page={page}&lang=fr" => "Latest",
                var u when u == $"https://harbor.example.org/catalog/search?page={page}&lang=fr&q=map&filter0=1&filter1=2&filter2=3&filter98=1" => "map Summer 2",
                var u when u == $"https://harbor.example.org/catalog/search?page={page}&lang=en&q=a%20%26%20b" => "escaped",
                _ => null
            };
            if (text != null) return Task.FromResult(new HttpResponseMessage { Content = new StringContent(text) });
        }
        const string host = "https://www.peppercarrot.com";
        static HttpResponseMessage Text(string value, string type = "text/html") =>
            new() { Content = new StringContent(value, System.Text.Encoding.UTF8, type) };
        var response = request.RequestUri?.AbsoluteUri switch
        {
            host + "/0_sources/last_updated.txt" => Text("1700000000\n14/11/2023\t22:13:20","text/plain"),
            host + "/0_sources/episodes.json" => Text("""[{"name":"test","translated_languages":["en","fr"]}]""","application/json"),
            host + "/0_sources/langs.json" => Text("""{"en":{"local_name":"English","iso_code":"en","translators":[]},"fr":{"local_name":"French","iso_code":"fr","translators":[]}}""","application/json"),
            "https://framagit.org/search?project_id=76196&search=core/mod-header.php:4" =>
                Text("<title>core/mod-header.php:4 \u00b7 Search \u00b7 GitLab</title><div class='search-results'></div>"),
            _ => null
        };
        if (response != null && request.Method == HttpMethod.Get) return Task.FromResult(response);
        foreach (var pin in Inputs.Pins)
        {
            var url = "https://catalogue.example.org/" + pin.Entry;
            if (request.RequestUri?.AbsoluteUri == url + ".apk")
                return Task.FromResult(new HttpResponseMessage { Content =
                    new ByteArrayContent(File.ReadAllBytes(pin.Entry == "Stock" ? Environment.GetEnvironmentVariable("CATALOGUE_STOCK_APK")! : Path.Combine(Inputs.Root, pin.Entry + ".apk"))) });
            if (request.RequestUri?.AbsoluteUri != url + ".json") continue;
            NativeExtensionSource[] sources = pin.Entry == "Stock"
                ? [new(InstalledSourceWorker.Profile.SourceId, "Pepper&Carrot", "all")] : pin.Entry == "Direct"
                ? [new("70001", "Valley", "en")] : [new("70002", "Harbor", "en"), new("70003", "Harbor", "fr")];
            var entry = new { packageName = pin.Package, name = sources[0].Name, versionName = pin.Entry == "Stock" ? "1.6.2" : "1.6.1",
                versionCode = pin.Entry == "Stock" ? 106002 : 1, extensionLib = "1.6", resources = new { apkUrl = url + ".apk" }, sources };
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new {
                signingKey = pin.Signer, name = pin.Entry, extensionList = new { extensions = new[] {entry} }
            })});
        }
        throw new HttpRequestException("Unplanned URL");
    }
}
