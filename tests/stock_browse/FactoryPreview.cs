using System.Buffers.Binary;
using System.Security.Cryptography;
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
        PrivateApkTool.Available && File.Exists(Path.Combine(PrivateApkTool.Root, "FactoryProbe.class")) && SupportedUser()
        ? new(key, source.Name, language, new(true, true, true, true), ["ongoing", "completed"], Isolated: true, Preview: true,
            ExecutionNotice: "Allow isolated MangaDex 1.6.9 qualification. Only Ubunchu searches (English or French, default or completed) contact api.mangadex.org. Popular, Latest and Yomifold ongoing searches use generated records.")
        : null;

    private static async Task<byte[]> Fixture(string name, CancellationToken token)
    {
        using var data = typeof(InstalledSourceWorker).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException();
        if (data.Length is < 1 or > 16392) throw new InvalidDataException();
        var bytes = new byte[data.Length];
        await data.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    private async Task<DiscoveryPage> FactoryPage(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
    {
        string language = FactoryLanguage(source) ?? throw new InvalidDataException();
        int operation = (query.Mode, query.Text, query.Page, query.Filters?.GetValueOrDefault("status")) switch
        {
            (DiscoveryMode.Popular, "", 1, null) => 0,
            (DiscoveryMode.Latest, "", 1, null) => 1,
            (DiscoveryMode.Search, "Yomifold" or "Yomifold café & tea + 1", 1 or 2, "ongoing") => query.Page + 1,
            (DiscoveryMode.Search, "Ubunchu", 1, null or "completed") => 4,
            _ => throw new InvalidDataException()
        };
        if (!SupportedUser() || !await Active.WaitAsync(0, token)) throw new InvalidOperationException();
        try
        {
            var apk = new byte[118194];
            await using (var file = File.OpenRead(artifact(source)))
            {
                if (file.Length != apk.Length) throw new InvalidDataException();
                await file.ReadExactlyAsync(apk, token);
            }
            if (Convert.ToHexStringLower(SHA256.HashData(apk)) != source.PackageSha256) throw new InvalidDataException();
            using var signed = new MemoryStream(apk, false);
            if (await Launch(signed, token, "VerifyPackage", source.Signer, source.Package, "106009", "1.6.9")
                != source.PackageSha256) throw new InvalidDataException();
            _ = artifact(source);
            using var frame = new MemoryStream();
            void Append(byte[] bytes)
            {
                Span<byte> length = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
                frame.Write(length);
                frame.Write(bytes);
            }
            Append(apk);
            StockSearchPage? search = null;
            SourceMetadata? approvedMetadata = null;
            DiscoveryReplySlot? slot = null;
            string[] args;
            if (query.Mode == DiscoveryMode.Search)
            {
                bool generated = operation is 2 or 3;
                bool completed = query.Filters?.GetValueOrDefault("status") == "completed";
                StockSearchCommand.Write(frame, query, uploadedAscending: generated, paired: operation == 2);
                // The generated plan only authenticates the request against a fixture.
                // The network callback below accepts the independently pinned live plan only.
                var target = generated
                    ? new Uri("https://api.mangadex.org/manga?limit=20&offset=" + (query.Page == 1 ? "0" : "20") +
                        "&includes%5B%5D=cover_art&title=" + Uri.EscapeDataString(query.Text) +
                        "&contentRating%5B%5D=safe&status%5B%5D=ongoing&order%5BlatestUploadedChapter%5D=asc" +
                        "&includedTagsMode=AND&excludedTagsMode=OR")
                    : FactoryMetadataSmoke.Plan(completed);
                slot = new DiscoveryReplySlot(source, target, async ct =>
                {
                    _ = artifact(source);
                    if (generated)
                    {
                        var bytes = await Fixture(operation == 2 ? "factory-preview-full.bin" : $"factory-{language}-3.bin", ct);
                        if (operation == 2)
                        {
                            using var packetStream = new MemoryStream();
                            search = StockSearchPage.WritePairedPreview(bytes, packetStream);
                            return packetStream.ToArray();
                        }
                        if (bytes.Length < 5 || BinaryPrimitives.ReadInt32BigEndian(bytes) != bytes.Length - 4)
                            throw new InvalidDataException();
                        search = StockSearchPage.Bind(bytes.AsMemory(4), query.Page, true);
                        return bytes;
                    }
                    if (operation != 4 || query.Text != "Ubunchu") throw new InvalidDataException();
                    var approved = await FactoryMetadataSmoke.Approved(transport, source, completed, ct);
                    search = StockSearchPage.Bind(approved, query.Page, false);
                    using var document = System.Text.Json.JsonDocument.Parse(approved);
                    var attributes = document.RootElement.GetProperty("data")[0].GetProperty("attributes");
                    var status = attributes.GetProperty("status").GetString();
                    var languageCode = attributes.GetProperty("originalLanguage").GetString();
                    int year = attributes.GetProperty("year").GetInt32();
                    if ((completed && status != "completed") || status is not ("ongoing" or "completed" or "hiatus" or "cancelled") ||
                        year is < 1000 or > 2100 || languageCode is not { Length: 2 } ||
                        !languageCode.All(char.IsAsciiLetterLower)) throw new InvalidDataException();
                    approvedMetadata = new(null, status, year, languageCode, null);
                    _ = artifact(source);
                    byte[] packet = new byte[4 + approved.Length];
                    BinaryPrimitives.WriteInt32BigEndian(packet, approved.Length);
                    approved.CopyTo(packet, 4);
                    return packet;
                });
                args = ["FactoryProbe", "preview", "search", source.SourceId];
            }
            else
            {
                frame.Write(await Fixture($"factory-{language}-{operation}.bin", token));
                args = ["FactoryProbe", "preview", "operation", source.SourceId,
                    operation == 0 ? "popular" : "latest", "1"];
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
            var prefix = operation == 1 ? "\u0001\u0002/manga/" : "\u0001/manga/";
            if (result.Length > 600 || !result.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException();
            string[] fields = result[prefix.Length..].Split('\t');
            if (fields is not [_, _, "0" or "1", "factory=62"] || !Guid.TryParseExact(fields[0], "D", out _))
                throw new InvalidDataException();
            var title = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(fields[1]));
            return new([new(fields[0], title)], fields[2] == "1");
        }
        finally { Active.Release(); }
    }
}
