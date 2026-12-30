namespace MangaOrganizer.Server;

internal sealed partial class InstalledSourceWorker
{
    internal static string? FactoryLanguage(DiscoverySource source) =>
        source.Package != MangaDexDiscovery.Package || source.Signer != MangaDexDiscovery.Signer ||
        source.PackageSha256 != MangaDexDiscovery.Stock169 ? null :
        source.SourceId switch { "2499283573021220255" => "en", "4505830566611664829" => "fr", _ => null };

    internal static bool MatchesFactory(NativeStoredExtension package, NativeExtensionSource source, DiscoverySource key) =>
        package.State == "verified-stored-runtime-unavailable" &&
        package.VersionCode == 106009 && package.VersionName == "1.6.9" && package.LibraryVersion == "1.6" &&
        key == new DiscoverySource(package.PackageName, package.Signer, source.Id, package.Sha256) &&
        source.Name == "MangaDex" && FactoryLanguage(key) is { } language && language == source.Language &&
        package.Sources.Count(s => s.Id == key.SourceId) == 1 && package.Sources.Contains(source);

    // Inventory alone never grants an operation. The owner-approved profile must also match.
    internal static bool BrokerFactoryAvailable(NativeStoredExtension package, NativeExtensionSource source,
        DiscoverySource key) =>
        MatchesFactory(package, source, key) && SupportedUser() && PrivateApkTool.Available &&
        File.Exists(Path.Combine(PrivateApkTool.Root, "FactoryLoader.class")) &&
        File.Exists(Path.Combine(PrivateApkTool.Root, "FactorySearch.class")) &&
        File.Exists(Path.Combine(PrivateApkTool.Root, "api", "fixture", "BrokerSearch.class")) &&
        !File.Exists(Path.Combine(PrivateApkTool.Root, "FactoryProbe.class")) &&
        !File.Exists(Path.Combine(PrivateApkTool.Root, "api", "fixture", "FactoryCheck.class"));

    // The host registers an approved plan. Neither a worker URL nor a saved link can supply one.
    private async Task<DiscoveryPage> RunFactorySearch(DiscoverySource source, DiscoveryQuery query,
        Uri target, bool paired, Func<CancellationToken, Task<(byte[] Packet, StockSearchPage Page)>> respond,
        CancellationToken token)
    {
        if (FactoryLanguage(source) == null || !SupportedUser() || !await Active.WaitAsync(0, token))
            throw new InvalidOperationException();
        try
        {
            using var frame = await VerifiedInput(source, 118194, "106009", "1.6.9", token);
            StockSearchCommand.Write(frame, query, query.Filters?.GetValueOrDefault("status") == "ongoing", paired);
            StockSearchPage? expected = null;
            var slot = new DiscoveryReplySlot(source, target, async ct =>
            {
                _ = artifact(source);
                var reply = await respond(ct);
                ct.ThrowIfCancellationRequested();
                _ = artifact(source);
                expected = reply.Page;
                return reply.Packet;
            });
            frame.Position = 0;
            _ = artifact(source);
            var result = await LaunchWorker(frame, token, ["FactorySearch", "search", source.SourceId], slot);
            token.ThrowIfCancellationRequested();
            _ = artifact(source);
            return (expected ?? throw new InvalidDataException()).Accept(result);
        }
        finally { Active.Release(); }
    }
}
