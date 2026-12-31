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
                pin.Entry == "Direct" ? new("catalogue.example.org", "/popular") : null));
        }
        CatalogueResponses.Inputs = (root, pins);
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
        foreach (var pin in Inputs.Pins)
        {
            var url = "https://catalogue.example.org/" + pin.Entry;
            if (request.RequestUri?.AbsoluteUri == url + ".apk")
                return Task.FromResult(new HttpResponseMessage { Content =
                    new ByteArrayContent(File.ReadAllBytes(Path.Combine(Inputs.Root, pin.Entry + ".apk"))) });
            if (request.RequestUri?.AbsoluteUri != url + ".json") continue;
            NativeExtensionSource[] sources = pin.Entry == "Direct"
                ? [new("70001", "Valley", "en")] : [new("70002", "Harbor", "en"), new("70003", "Harbor", "fr")];
            var entry = new { packageName = pin.Package, name = sources[0].Name, versionName = "1.6.1",
                versionCode = 1, extensionLib = "1.6", resources = new { apkUrl = url + ".apk" }, sources };
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new {
                signingKey = pin.Signer, name = pin.Entry, extensionList = new { extensions = new[] {entry} }
            })});
        }
        throw new HttpRequestException("Unplanned URL");
    }
}
