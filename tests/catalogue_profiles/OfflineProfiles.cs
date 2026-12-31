using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record OfflinePin(string Package, string Entry, string Signer, string Sha, int Size);

internal sealed partial class NativeExtensionStore
{
    internal async Task SeedOfflineCatalogues()
    {
        var data = new DirectoryInfo(dataDirectory);
        if (data.Name != "data" || data.Parent is not { } temp || !temp.Name.StartsWith("catalogue-") ||
            !File.Exists(Path.Combine(temp.FullName, "fixture.marker"))) throw new InvalidOperationException();
        var root = Environment.GetEnvironmentVariable("OFFLINE_CATALOGUES") ?? throw new InvalidOperationException();
        var pins = JsonSerializer.Deserialize<OfflinePin[]>(File.ReadAllText(Path.Combine(root, "profiles.json")),
            JsonSerializerOptions.Web) ?? throw new InvalidDataException();
        Directory.CreateDirectory(artifacts);
        using var db = Open();
        Execute(db, null, "INSERT INTO native_extension_settings VALUES(1,1)");
        foreach (var pin in pins)
        {
            if (pin.Entry is not ("Direct" or "Collection") || pin.Package != "org.yomifold." + pin.Entry.ToLowerInvariant()
                || pin.Size is < 1 or > 65536 || pin.Sha.Length != 64 || pin.Sha.Any(c => !char.IsAsciiHexDigitLower(c)))
                throw new InvalidDataException();
            var path = ArtifactPath(pin.Sha);
            File.Copy(Path.Combine(root, pin.Entry + ".apk"), path);
            var entry = new NativeExtensionEntry(pin.Package, pin.Entry, 1, "1.6.1", "1.6", "https://example.invalid", []);
            if (await verifier.VerifyAsync(path, entry, pin.Signer, default) != pin.Sha) throw new InvalidDataException();
            var rows = await InstalledSourceWorker.DiscoverOffline(pin, path);
            Execute(db, null, """
                INSERT INTO native_extension_installed VALUES ($pkg,'fixture','https://example.invalid',$name,
                  1,'1.6.1','1.6',$signer,$sha,$sources,'now','verified-stored-runtime-unavailable');
                """, ("$pkg", pin.Package), ("$name", pin.Entry), ("$signer", pin.Signer), ("$sha", pin.Sha),
                ("$sources", Serialize(rows)));
        }
    }
}

internal sealed partial class InstalledSourceWorker
{
    private static readonly Dictionary<DiscoverySource, InstalledBrowsePlan> OfflinePlans = [];
    internal static async Task<NativeExtensionSource[]> DiscoverOffline(OfflinePin pin, string path)
    {
        if (!SupportedUser() || !await Active.WaitAsync(0)) throw new InvalidOperationException();
        try
        {
            using var frame = new MemoryStream();
            var apk = await File.ReadAllBytesAsync(path);
            if (apk.Length != pin.Size) throw new InvalidDataException();
            frame.Write(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(apk.Length)));
            frame.Write(apk);
            frame.Write(new byte[9]);
            frame.Position = 0;
            var sources = CatalogueProjection.Parse(await Launch(frame, default, "ProfileProbe"));
            foreach (var projection in sources)
            {
                var row = projection.Source;
                var key = new DiscoverySource(pin.Package, pin.Signer, row.Id, pin.Sha);
                OfflinePlans.Add(key, projection.Bind(key, new(true, true, true, true), 2,
                    $"Allow isolated offline browsing for {row.Name} ({row.Language}). No network.",
                    async (worker, identity, query, token) =>
                {
                    if (identity != key || !SupportedUser() || !await Active.WaitAsync(0, token))
                        throw new InvalidOperationException();
                    try
                    {
                        using var input = await worker.VerifiedInput(key, pin.Size, "1", "1.6.1", token);
                        projection.Write(input, query);
                        input.Position = 0;
                        var result = await Launch(input, token, "ProfileProbe");
                        token.ThrowIfCancellationRequested();
                        return projection.Read(result, query.Page);
                    }
                    finally { Active.Release(); }
                }));
            }
            return sources.Select(p => p.Source).ToArray();
        }
        finally { Active.Release(); }
    }
}
