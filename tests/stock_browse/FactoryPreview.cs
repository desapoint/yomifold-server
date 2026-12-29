using System.Buffers.Binary;
using System.Text;

namespace MangaOrganizer.Server;

// Test assembly only. Only an approved live result is eligible for Library review.
internal sealed partial class InstalledSourceWorker
{
    private static string? FactoryLanguage(DiscoverySource source) =>
        source.Package != MangaDexDiscovery.Package || source.Signer != MangaDexDiscovery.Signer ||
        source.PackageSha256 != "2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04" ? null :
        source.SourceId switch { "2499283573021220255" => "en", "4505830566611664829" => "fr", _ => null };

    internal static BrowseOption? FactoryOption(NativeStoredExtension package, NativeExtensionSource source,
        DiscoverySource key) =>
        package.VersionCode == 106009 && package.VersionName == "1.6.9" && package.LibraryVersion == "1.6" &&
        source.Name == "MangaDex" && FactoryLanguage(key) is { } language && language == source.Language &&
        PrivateApkTool.Available && SupportedUser() && File.Exists(Path.Combine(PrivateApkTool.Root, "FactorySearch.class")) &&
#if STOCK_SEARCH_ONLY
        !File.Exists(Path.Combine(PrivateApkTool.Root, "FactoryProbe.class"))
#if STOCK_PAGING_AUDIT
        && language == "en"
        ? new(key, source.Name, language, new(false, false, true, true), ["ongoing"], Isolated: true, Preview: true,
            TwoPagePreview: true, ExecutionNotice: "Allow isolated MangaDex 1.6.9 metadata audit via api.mangadex.org. English School ongoing, first two pages in ascending chapter upload order. Read-only results. No Library changes.")
#else
        ? new(key, source.Name, language, new(false, false, true, true), ["ongoing", "completed"], Isolated: true, Preview: true,
            ExecutionNotice: "Allow isolated MangaDex 1.6.9 search for Ubunchu via api.mangadex.org. English and French only. Ongoing uses ascending chapter upload order.")
#endif
#else
        File.Exists(Path.Combine(PrivateApkTool.Root, "FactoryProbe.class"))
        ? new(key, source.Name, language, new(true, true, true, true), ["ongoing", "completed"], Isolated: true, Preview: true,
            ExecutionNotice: "Allow isolated MangaDex 1.6.9 qualification. Only Ubunchu searches (English or French, default, completed or ongoing sorted by chapter upload ascending) contact api.mangadex.org. Popular, Latest and Yomifold ongoing searches use generated records.")
#endif
        : null;

#if !STOCK_SEARCH_ONLY
    private static async Task<byte[]> Fixture(string name, CancellationToken token)
    {
        using var data = typeof(InstalledSourceWorker).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException();
        if (data.Length < 1 || data.Length > (name == "factory-preview-verbose.bin" ? 128 * 1024 : 16392)) throw new InvalidDataException();
        var bytes = new byte[data.Length];
        await data.ReadExactlyAsync(bytes, token);
        return bytes;
    }

#endif
    private async Task<DiscoveryPage> FactoryPage(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
    {
        string language = FactoryLanguage(source) ?? throw new InvalidDataException();
        int operation = (query.Mode, query.Text, query.Page, query.Filters?.GetValueOrDefault("status")) switch
        {
#if !STOCK_SEARCH_ONLY
            (DiscoveryMode.Popular, "", 1, null) => 0,
            (DiscoveryMode.Latest, "", 1, null) => 1,
            (DiscoveryMode.Search, "Yomifold" or "Yomifold café & tea + 1", 1 or 2, "ongoing") => query.Page + 1,
#endif
#if STOCK_PAGING_AUDIT
            (DiscoveryMode.Search, "School", 1 or 2, "ongoing") when language == "en" => 5,
#else
            (DiscoveryMode.Search, "Ubunchu", 1, null or "completed" or "ongoing") => 4,
#endif
            _ => throw new InvalidDataException()
        };
        if (!SupportedUser() || !await Active.WaitAsync(0, token)) throw new InvalidOperationException();
        try
        {
            using var frame = await VerifiedInput(source, 118194, "106009", "1.6.9", token);
            StockSearchPage? search = null;
            SourceMetadata? approvedMetadata = null;
            DiscoveryReplySlot? slot = null;
            string[] args;
            if (query.Mode == DiscoveryMode.Search)
            {
                var filter = query.Filters?.GetValueOrDefault("status");
                StockSearchCommand.Write(frame, query, uploadedAscending: filter == "ongoing", paired: operation is 2 or 5);
#if !STOCK_SEARCH_ONLY
                bool generated = operation is 2 or 3;
                // The generated plan only authenticates the request against a fixture.
                // The network callback below accepts the independently pinned live plan only.
                var target = generated
                    ? new Uri("https://api.mangadex.org/manga?limit=20&offset=" + (query.Page == 1 ? "0" : "20") +
                        "&includes%5B%5D=cover_art&title=" + Uri.EscapeDataString(query.Text) +
                        "&contentRating%5B%5D=safe&status%5B%5D=ongoing&order%5BlatestUploadedChapter%5D=asc" +
                        "&includedTagsMode=AND&excludedTagsMode=OR")
                    : FactoryMetadataSmoke.Plan(filter);
#elif STOCK_PAGING_AUDIT
                var target = FactoryMetadataSmoke.PagingPlan(query.Page);
#else
                var target = FactoryMetadataSmoke.Plan(filter);
#endif
                slot = new DiscoveryReplySlot(source, target, async ct =>
                {
                    _ = artifact(source);
#if !STOCK_SEARCH_ONLY
                    if (generated)
                    {
                        var firstPage = language == "fr" ? "factory-preview-verbose.bin" : "factory-preview-full.bin";
                        var bytes = await Fixture(operation == 2 ? firstPage : $"factory-{language}-3.bin", ct);
                        if (operation == 2)
                        {
                            using var packetStream = new MemoryStream();
                            search = StockSearchPage.WriteSearchPage(bytes, packetStream);
                            return packetStream.ToArray();
                        }
                        if (bytes.Length < 5 || BinaryPrimitives.ReadInt32BigEndian(bytes) != bytes.Length - 4)
                            throw new InvalidDataException();
                        search = StockSearchPage.Bind(bytes.AsMemory(4), query.Page, true);
                        return bytes;
                    }
#endif
#if STOCK_PAGING_AUDIT
                    if (operation == 5)
                    {
                        using var projected = new MemoryStream();
                        search = await FactoryMetadataSmoke.Paging(transport, source, query.Page, projected, ct);
                        _ = artifact(source);
                        return projected.ToArray();
                    }
#endif
                    if (operation != 4 || query.Text != "Ubunchu") throw new InvalidDataException();
                    var approved = await FactoryMetadataSmoke.Approved(transport, source, filter, ct);
                    byte[] packet = new byte[4 + approved.Length];
                    BinaryPrimitives.WriteInt32BigEndian(packet, approved.Length);
                    approved.CopyTo(packet, 4);
                    if (filter == "ongoing")
                    {
                        search = StockSearchPage.BindEmpty(approved);
                        _ = artifact(source);
                        return packet;
                    }
                    search = StockSearchPage.Bind(approved, query.Page, false);
                    using var document = System.Text.Json.JsonDocument.Parse(approved);
                    var attributes = document.RootElement.GetProperty("data")[0].GetProperty("attributes");
                    var status = attributes.GetProperty("status").GetString();
                    var languageCode = attributes.GetProperty("originalLanguage").GetString();
                    int year = attributes.GetProperty("year").GetInt32();
                    if ((filter == "completed" && status != "completed") || status is not ("ongoing" or "completed" or "hiatus" or "cancelled") ||
                        year is < 1000 or > 2100 || languageCode is not { Length: 2 } ||
                        !languageCode.All(char.IsAsciiLetterLower)) throw new InvalidDataException();
                    approvedMetadata = new(null, status, year, languageCode, null);
                    _ = artifact(source);
                    return packet;
                });
                args = ["FactorySearch", "search", source.SourceId];
            }
            else
            {
#if STOCK_SEARCH_ONLY
                throw new InvalidDataException();
#else
                frame.Write(await Fixture($"factory-{language}-{operation}.bin", token));
                args = ["FactoryProbe", "preview", "operation", source.SourceId,
                    operation == 0 ? "popular" : "latest", "1"];
#endif
            }
            frame.Position = 0;
            _ = artifact(source);
            var result = await LaunchWorker(frame, token, args, slot);
            if (slot != null && search == null) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            _ = artifact(source);
            if (search != null)
            {
                var accepted = search.Accept(result);
                if (approvedMetadata == null) return accepted;
                if (operation != 4 || accepted.HasNext || accepted.Items.Count != 1)
                    throw new InvalidDataException();
                var live = accepted.Items[0] with { VerifiedLive = true, Metadata = approvedMetadata };
                return new([live], false);
            }
#if STOCK_SEARCH_ONLY
            throw new InvalidDataException();
#else
            var prefix = operation == 1 ? "\u0001\u0002/manga/" : "\u0001/manga/";
            if (result.Length > 600 || !result.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException();
            string[] fields = result[prefix.Length..].Split('\t');
            if (fields is not [_, _, "0" or "1", "factory=62"] || !Guid.TryParseExact(fields[0], "D", out _))
                throw new InvalidDataException();
            var title = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(fields[1]));
            return new([new(fields[0], title)], fields[2] == "1");
#endif
        }
        finally { Active.Release(); }
    }
}
