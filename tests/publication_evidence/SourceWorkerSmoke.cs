using System.Diagnostics;
using MangaOrganizer.Server;

internal static class SourceWorkerSmoke
{
    private static void DirectControls()
    {
        const string ack = "\u0001\u0002\u0003\u0004\u0005\u0006\u0007";
        const string path = "/en/webcomic/ep01_Test.html";
        const string image = "https://www.peppercarrot.com/0_sources/ep01_Test/low-res/en_Pepper-and-Carrot_by-David-Revoy_E01P01.jpg";
        const string row = "\t" + path + "\tVGVzdA==";
        const string prefix = ack + "\bP1\t";
        static void Reject(Action attempt)
        {
            try { attempt(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Unsafe direct reading result accepted.");
        }
        if (DirectReading.Chapters("en", ack+"C1"+row)[path] != "Test" ||
            DirectReading.Pages("en", path, prefix+image).Single().AbsoluteUri != image)
            throw new Exception("Unexpected direct reading result.");
        Reject(() => DirectReading.Chapters("fr", ack+"C1"+row));
        Reject(() => DirectReading.Chapters("en", ack+"C1"+row+row));
        Reject(() => DirectReading.Chapters("en", "C1"+row));
        Reject(() => DirectReading.CheckPath("en", path.Replace("Test", "../other")));
        foreach (string bad in new[] { image+"?x", image+"\n", image.Replace("/en_", "/fr_"),
            image.Replace("ep01", "ep02"), image.Replace("www.peppercarrot.com", "localhost"),
            image+"\t"+image, image.Replace("P01", "%2f.."), image.Replace("https:", "http:") })
            Reject(() => DirectReading.Pages("en", path, prefix+bad));
    }

    internal static async Task RunDex(bool live = false, bool factory = false)
    {
        DirectControls();
        await StockMetadataSmoke.Controls();
        await FactoryMetadataSmoke.Controls();
        var root = Path.GetFullPath("dex-stage");
        Task<string> RunChild(byte[] bytes, params string[] args) => Launch(bytes, CancellationToken.None, null, args);
        async Task<string> Launch(byte[] bytes, CancellationToken cancellation, DiscoveryReplySlot? reply, params string[] args)
        {
            var start = new ProcessStartInfo(Path.Combine(root, "runtime", "bin", "java.exe"))
                { WorkingDirectory = root, UseShellExecute = false };
            foreach (var arg in new[] { "-XX:+DisableAttachMechanism", "-XX:-UsePerfData", "-XX:+UseSerialGC",
                "-Xmx192m", "-XX:MaxMetaspaceSize=64m", "-XX:ActiveProcessorCount=2", "-Xverify:all",
                "-Xshare:off", "-XX:ReservedCodeCacheSize=32m", "-XX:CompressedClassSpaceSize=32m",
                "-Xss512k", "-XX:+ExitOnOutOfMemoryError", "-XX:-CreateCoredumpOnCrash", "-cp", root })
                start.ArgumentList.Add(arg);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            using var input = new MemoryStream(bytes, writable: false);
            if (OperatingSystem.IsWindows()) return await WindowsVerifier.RunAsync(start, input, timeout.Token, reply);
            if (!OperatingSystem.IsLinux() ||
                File.ReadLines("/proc/self/status").First(line => line.StartsWith("Uid:"))
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Skip(1).Any(id => id == "0"))
                throw new PlatformNotSupportedException("Non-root Linux required.");
            start.FileName = Path.Combine(root, "runtime", "bin", "java");
            start.ArgumentList[start.ArgumentList.IndexOf("-cp") + 1] = ".:apksig.jar";
            start.Environment.Clear();
            start.Environment["LANG"] = "C.UTF-8";
            start.Environment["MALLOC_ARENA_MAX"] = "1";
            start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
            using var child = Process.Start(start)!;
            try
            {
                var stdout = reply is null ? NativeExtensionVerifier.ReadBounded(child.StandardOutput, timeout.Token) : null;
                var stderr = NativeExtensionVerifier.ReadBounded(child.StandardError, timeout.Token);
                try { await input.CopyToAsync(child.StandardInput.BaseStream, timeout.Token); }
                catch (IOException error)
                {
                    child.StandardInput.BaseStream.Dispose();
                    await child.WaitForExitAsync(timeout.Token);
                    throw new IOException($"Fixture {args[0]} closed input early (exit {child.ExitCode}): {await stderr}", error);
                }
                if (reply is not null)
                    await reply.ExchangeAsync(child.StandardOutput.BaseStream, child.StandardInput.BaseStream, timeout.Token);
                child.StandardInput.Close();
                stdout ??= NativeExtensionVerifier.ReadBounded(child.StandardOutput, timeout.Token);
                await Task.WhenAll(stdout, stderr, child.WaitForExitAsync(timeout.Token));
                if (child.ExitCode != 0)
                {
                    if (child.ExitCode == 1 && (args[0] == "VerifyPackage" || (await stderr).Contains("Unexpected fixture")))
                        throw new NativeExtensionFailure(400, "Private verifier rejected the package (1).");
                    throw new Exception($"Fixture worker exited {child.ExitCode}: " + await stderr);
                }
                return await stdout;
            }
            finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        }
        if (factory)
        {
            root = Path.GetFullPath("stock-stage");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var input = Console.OpenStandardInput();
            var approved = await FactoryMetadataSmoke.Read(input, deadline.Token);
            await CheckFactory((bytes, args) => Launch(bytes, deadline.Token, null, args), approved);
            return;
        }
        if (live)
        {
            root = Path.GetFullPath("stock-stage");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            byte[] responses;
            using (var hostInput = Console.OpenStandardInput())
                responses = await WorkerMetadata.Read(hostInput, deadline.Token);
            await CheckStockPackage((bytes, args) => Launch(bytes, deadline.Token, null, args), responses);
            return;
        }
        using var metadata = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync("fixtures/public-fixture.json"));
        var signer = metadata.RootElement.GetProperty("signers").GetProperty("trusted").GetString()!;
        var digest = metadata.RootElement.GetProperty("digests").GetProperty("v1.apk").GetString()!;
        var apk = await File.ReadAllBytesAsync("fixtures/v1.apk");
        if (apk.Length is 0 or > 65536 || Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(apk)) != digest)
            throw new Exception("Wrong test revision");
        if (await RunChild(apk, "VerifyPackage", signer, "org.yomifold.synthetic.fixture", "1", "1.4.1") != digest)
            throw new Exception("Synthetic verifier result mismatch");
        try
        {
            await RunChild(apk[..^1], "DexProbe", "converter.jar");
            throw new Exception("Changed fixture accepted");
        }
        catch (NativeExtensionFailure failure) when (failure.Message == "Private verifier rejected the package (1).") { }
        if (await RunChild(apk, "DexProbe", "converter.jar") != "synthetic-instance")
            throw new Exception("Synthetic DEX construction failed");
        Console.WriteLine("Verified fixed signed DEX in isolation and rejected changed input.");
        var sourceApk = await File.ReadAllBytesAsync("fixtures/source.apk");
        var revision = metadata.RootElement.GetProperty("digests").GetProperty("source.apk").GetString()!;
        if (sourceApk.Length is 0 or > 65536 ||
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sourceApk)) != revision ||
            await RunChild(sourceApk, "VerifyPackage", signer, "org.yomifold.synthetic.fixture", "1", "1.4.1") != revision)
            throw new Exception("Signed source verification failed.");
        var source = new DiscoverySource("org.yomifold.synthetic.fixture", signer, "8557254305307731218", revision);
        var second = source with { SourceId = "-712345678901234567" };
        await DiscoveryBrokerSmoke.Run(source);
        await DiscoveryBrokerSmoke.CheckSlot();
        string text = Guid.NewGuid().ToString("N");
        byte[] title = System.Text.Encoding.ASCII.GetBytes(text);
        byte[] frame = Frame(source, new(DiscoveryMode.Latest, 1), sourceApk, title);
        foreach (byte[] invalid in new byte[][] {
            Frame(source, new(DiscoveryMode.Latest, 1), sourceApk[..^1], title),
            frame[..^1], [.. frame, 0], [.. frame[..^1], (byte)'z'] })
        {
            try
            {
                await RunChild(invalid, "DexProbe", "converter.jar", "source");
                throw new Exception("Changed source or invalid response accepted");
            }
            catch (NativeExtensionFailure failure) when (failure.Message == "Private verifier rejected the package (1).") { }
        }

        var transport = new SignedTransport(async (selected, query, token) =>
        {
            if (selected != source && selected != second) throw new Exception();
            byte[] request = Frame(selected, query, sourceApk);
            var slot = new DiscoveryReplySlot(ct => DiscoveryBrokerSmoke.Run(selected, text, ct, operation: query));
            var response = await Launch(request, token, slot, "DexProbe", "converter.jar", "source");
            if (response == selected.SourceId + "|empty") return new DiscoveryPage([], false);
            var fields = response.Split('|');
            if (fields.Length != 3 || fields[0] != selected.SourceId || fields[1] != "/series/a" || fields[2] != text)
                throw new Exception("Unexpected brokered discovery result.");
            return new DiscoveryPage([new(fields[1], fields[2], new(null, null, null, null, FixtureArtwork.Address))], false);
        });
        var service = new ExtensionDiscovery(transport);
        var enabled = new[] { source, second }.ToDictionary(x => x, _ => new DiscoveryCapabilities(true, true, true, false));
        async Task Expect(DiscoveryQuery query, int count)
        {
            var result = await service.BrowseAsync(enabled, [source], query).SingleAsync();
            if (result.Status != DiscoveryStatus.Success || result.Page?.Items.Count != count)
                throw new Exception("Unexpected signed source result for " + query.Mode);
        }
        await Expect(new(DiscoveryMode.Popular, 1), 1);
        await Expect(new(DiscoveryMode.Latest, 1), 1);
        await Expect(new(DiscoveryMode.Popular, 2), 0);
        await Expect(new(DiscoveryMode.Search, 1, "absent"), 0);
        var search = new DiscoveryQuery(DiscoveryMode.Search, 1, text);
        var matches = await service.BrowseAsync(enabled, [source, second], search).ToListAsync();
        var selections = matches.Select(result => result.SelectItem("/series/a")
            ?? throw new Exception("Missing signed result.")).ToArray();
        if (selections.Length != 2 || selections[0].Source == selections[1].Source)
            throw new Exception("Lost distinct source identities.");
        transport.Offline = source;
        var degraded = await service.BrowseAsync(enabled, [source, second], search).ToListAsync();
        if (degraded.Single(x => x.Source == source).Status != DiscoveryStatus.Failed ||
            degraded.Single(x => x.Source == second).SelectItem("/series/a") != selections.Single(x => x.Source == second))
            throw new Exception("Source outage changed the other result.");
        transport.Offline = null;
        await Review(selections, service, sourceApk, text);
        Console.WriteLine("Passed signed factory discovery, source outage and SQLite reviewed association.");
        if (OperatingSystem.IsWindows())
        {
            root = Path.GetFullPath("stock-stage");
            await CheckStockPackage(RunChild);
            await CheckFactory(RunChild);
        }
    }

    private static async Task CheckOperation(Func<byte[], string[], Task<string>> run,
        byte[] apk, string language, int index)
    {
        string source = language == "en" ? "2499283573021220255" : "4505830566611664829";
        string mode = index switch { 0 => "popular", 1 => "latest", _ => "ongoing" };
        string page = index == 3 ? "2" : "1";
        var replies = await File.ReadAllBytesAsync($"stock-inputs/factory-{language}-{index}.bin");
        if (replies.Length is < 1 or > 16392) throw new InvalidDataException();
        var frame = new byte[4 + apk.Length + replies.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, apk.Length);
        apk.CopyTo(frame, 4);
        replies.CopyTo(frame, 4 + apk.Length);
        string ack = index == 1 ? "\u0001\u0002" : "\u0001";
        string key = index == 3 ? "22222222-2222-4222-8222-222222222222" : "11111111-1111-4111-8111-111111111111";
        string next = index == 2 ? "true" : "false";
        if (await run(frame, ["FactoryProbe", "operation", source, mode, page]) != $"{ack}/manga/{key}:{next}:factory=62")
            throw new InvalidDataException($"Incorrect {language} {mode} page {page}");
    }

    private static async Task CheckFactory(Func<byte[], string[], Task<string>> run, byte[]? metadata = null)
    {
        const string signer = "9add655a78e96c4ec7a53ef89dccb557cb5d767489fac5e785d671a5a75d4da2";
        const string digest = "2861e4d1407dd697ba016af584b0a0b846a524e7d8f20948e2237bd87af55d04";
        const string package = "eu.kanade.tachiyomi.extension.all.mangadex";
        var path = metadata is null ? "stock-inputs/tachiyomi-all.mangadex-v1.6.9.apk" : "stock-inputs/installed.apk";
        if (new FileInfo(path).Length != 118194) throw new InvalidDataException();
        var apk = await File.ReadAllBytesAsync(path);
        if (apk.Length != 118194 || Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(apk)) != digest ||
            await run(apk, ["VerifyPackage", signer, package, "106009", "1.6.9"]) != digest)
            throw new InvalidDataException("Factory identity mismatch");
        if (metadata is not null)
        {
            using var message = new MemoryStream();
            foreach (var part in new[] { apk, metadata })
            {
                var length = new byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, part.Length);
                message.Write(length);
                message.Write(part);
            }
            if (await run(message.ToArray(), ["FactoryProbe", "approved-search"]) != "\u0001factory=62")
                throw new InvalidDataException("Unexpected live search result");
            await CheckOperation(run, apk, "fr", 3);
            Console.WriteLine("Installed signed factory returned the approved work in English.");
            return;
        }
        var replies = await File.ReadAllBytesAsync("stock-inputs/factory.bin");
        if (replies.Length is < 1 or > 40980) throw new InvalidDataException();
        var frame = new byte[4 + apk.Length + replies.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, apk.Length);
        apk.CopyTo(frame, 4);
        replies.CopyTo(frame, 4 + apk.Length);
        if (await run(frame, ["FactoryProbe"]) != "\u0001\u0002\u0003\u0004\u0005factory=62")
            throw new InvalidDataException("Unexpected factory response");
        foreach (string language in new[] { "en", "fr" })
        {
            for (var index = 0; index < 4; index++)
                await CheckOperation(run, apk, language, index);
            var source = language == "en" ? "2499283573021220255" : "4505830566611664829";
            var data = await File.ReadAllBytesAsync($"stock-inputs/factory-{language}-reader.bin");
            if (data.Length != 6060) throw new InvalidDataException();
            var bridge = await ReaderPolicySmoke.Transcript(source, data);
            var projected = bridge.Frames(ReaderPolicySmoke.Owner);
            var input = new byte[4 + apk.Length + projected.Length];
            frame.AsSpan(0, 4 + apk.Length).CopyTo(input);
            projected.CopyTo(input, 4 + apk.Length);
            const string prefix = "/data/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/";
            var expected = $"\u0001\u0002\u0003R1\t{language}\t/manga/11111111-1111-4111-8111-111111111111" +
                $"\t/chapter/22222222-2222-4222-8222-222222222222\t{prefix}one.jpg\t{prefix}two.jpg\tfactory=62";
            var report = await run(input, ["FactoryProbe", "reader", source]);
            if (report != expected)
                throw new InvalidDataException("Reader identity or ordering failed");
            var packet = bridge.Command(ReaderPolicySmoke.Owner);
            var command = new byte[4 + apk.Length + packet.Length];
            frame.AsSpan(0, 4 + apk.Length).CopyTo(command);
            packet.CopyTo(command, 4 + apk.Length);
            var packaged = await run(command, ["FactoryReader", "read", source]);
            await ReaderPolicySmoke.VerifyReport(bridge, packaged);
            await ReaderPolicySmoke.BridgeControls(source, data, report);
        }
        Console.WriteLine("Signed stock factory passed offline Popular, Latest, search and sorted page checks.");
    }

    private static async Task CheckStockPackage(Func<byte[], string[], Task<string>> run, byte[]? live = null)
    {
        const string signer = "9add655a78e96c4ec7a53ef89dccb557cb5d767489fac5e785d671a5a75d4da2";
        const string digest = "477762ecb7579319e6fb93725d36818b54e391779ddb677364fb90fbd48cd46b";
        const string package = "eu.kanade.tachiyomi.extension.all.peppercarrot";
        var apk = await File.ReadAllBytesAsync("stock-inputs/tachiyomi-all.peppercarrot-v1.6.2.apk");
        if (apk.Length != 109971 || Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(apk)) != digest)
            throw new Exception("Unreviewed stock APK");
        try
        {
            await run(apk, ["VerifyPackage", new string('0', 64), package, "106002", "1.6.2"]);
            throw new Exception("Wrong signer accepted");
        }
        catch (NativeExtensionFailure e) when (e.Status == 400) { }
        if (await run(apk, ["VerifyPackage", signer, package, "106002", "1.6.2"]) != digest)
            throw new Exception("Stock signer verification failed");

        var replies = live ?? await File.ReadAllBytesAsync("stock-inputs/replies.bin");
        if (replies.Length == 0 || replies.Length > (live is null ? 4096 : 212992 + 24)) throw new Exception("Invalid offline transcript");
        var frame = new byte[4 + apk.Length + replies.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, apk.Length);
        apk.CopyTo(frame, 4);
        replies.CopyTo(frame, 4 + apk.Length);
        var result = await run(frame, ["StockProbe"]);
        _ = InstalledSourceWorker.Parse(result);
        const string prefix = "\u0001\u0002\u0003\u0004\u0005\u0006V1\t";
        if (!result.StartsWith(prefix, StringComparison.Ordinal) || result.Length > 256)
            throw new InvalidDataException("Unexpected stock request sequence or result");
        var fields = result[prefix.Length..].Split('\t');
        if (fields.Length != 4) throw new InvalidDataException();
        DiscoveryItem popular = new(fields[0], fields[1]);
        DiscoveryItem details = new(fields[2], fields[3]);
        if (popular != new DiscoveryItem("en", "Pepper&Carrot") ||
            details != new DiscoveryItem("fr", "Pepper&Carrot (FR)")) throw new InvalidDataException();
        Console.WriteLine($"Stock Popular {popular.Title}, filtered details {details.Title}, live metadata = {live != null}.");
    }

    private sealed class SignedTransport(Func<DiscoverySource, DiscoveryQuery, CancellationToken, Task<DiscoveryPage>> fetch)
        : IDiscoveryTransport
    {
        public DiscoverySource? Offline { get; set; }
        public Task<DiscoveryPage> FetchAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token) =>
            Offline == source ? throw new IOException("Synthetic outage") : fetch(source, query, token);
    }

    private static byte[] Frame(DiscoverySource source, DiscoveryQuery query, byte[] apk, byte[]? reply = null)
    {
        byte[] text = System.Text.Encoding.UTF8.GetBytes(query.Text);
        if (text.Length > 64 || reply is { Length: not 32 } || apk.Length > 65536) throw new ArgumentException();
        var frame = new byte[16 + text.Length + (reply?.Length ?? 0) + apk.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(frame,
            long.Parse(source.SourceId, System.Globalization.CultureInfo.InvariantCulture));
        frame[8] = query.Mode switch { DiscoveryMode.Popular => 1, DiscoveryMode.Latest => 2,
            DiscoveryMode.Search => 3, _ => throw new ArgumentException() };
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(9), checked((ushort)query.Page));
        frame[11] = (byte)text.Length;
        text.CopyTo(frame, 12);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(12 + text.Length), apk.Length);
        apk.CopyTo(frame, 16 + text.Length);
        reply?.CopyTo(frame, 16 + text.Length + apk.Length);
        return frame;
    }

    // A second signed source, explicitly scoped to a generated image on the test broker.
    private sealed class FixtureArtwork(DiscoverySource source, string remote) : ISourceArtwork, IChapterFeed
    {
        internal const string Address = "https://uploads.mangadex.org/covers/11111111-1111-1111-1111-111111111111/generated.png";
        public string? Provider(DiscoverySource key) => key == source ? "mangadex" : null;
        public string? Validate(ExtensionSelection selection, string? url) =>
            selection.Source == source && selection.RemoteId == remote && url == Address ? url : null;
        public int Lookups { get; private set; }
        public Task<string?> Lookup(ExtensionSelection selection, CancellationToken token)
        {
            Lookups++;
            return Task.FromResult(Validate(selection, Address));
        }
        public Task<SourceFeed> ReadAsync(DiscoverySource key, Guid series, CancellationToken token) =>
            key == source && series.ToString("D") == remote ? Task.FromResult(new SourceFeed([], false)) : throw new InvalidDataException();
    }

    internal static async Task GeneratedArtworkReview()
    {
        using var metadata = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync("fixtures/public-fixture.json"));
        var signer = metadata.RootElement.GetProperty("signers").GetProperty("trusted").GetString()!;
        var revision = metadata.RootElement.GetProperty("digests").GetProperty("source.apk").GetString()!;
        var apk = await File.ReadAllBytesAsync("fixtures/source.apk");
        if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(apk)) != revision)
            throw new InvalidDataException();
        var source = new DiscoverySource("org.yomifold.synthetic.fixture", signer, "8557254305307731218", revision);
        var second = source with { SourceId = "-712345678901234567" };
        string title = Guid.NewGuid().ToString("N");
        var remote = Guid.NewGuid().ToString("D");
        var service = new ExtensionDiscovery(new SignedTransport((_, _, _) => Task.FromResult(
            new DiscoveryPage([new(remote, title, new("Proposed summary", "ongoing", null, null, FixtureArtwork.Address))], false))));
        await Review([new(source, remote), new(second, remote)], service, apk, title);
        Console.WriteLine("Generated multi-source artwork review and offline restart passed.");
    }

    internal static async Task ArtworkControls()
    {
        await AcquireCover(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAwAAAASCAIAAADgy6hbAAAAFUlEQVR4nGMQkdMgiBhGFY0qorciAL6oS/F3VggQAAAAAElFTkSuQmCC"));
    }

    private static async Task<ProviderCoverDownload> AcquireCover(byte[] generated, Func<SourceCoverRequest, Task>? save = null)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var service = new ProviderArtworkService($"http://{listener.LocalEndpoint}",
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderArtworkService>.Instance);
        var source = new DiscoverySource(MangaDexDiscovery.Package, MangaDexDiscovery.Signer, "2499283573021220255", MangaDexDiscovery.Revision);
        ISourceArtwork policy = new MangaDexDiscovery(null!);
        SourceCoverRequest approved = new(service, true, _ => false);
        var selection = new ExtensionSelection(source, "11111111-1111-1111-1111-111111111111");
        var path = $"/covers/{selection.RemoteId}/generated.png";
        var address = "https://uploads.mangadex.org" + path;
        if (await NativeExtensionStore.DownloadSourceCover(approved with { Consent = false, Automatic = _ => true }, policy, selection, address, token) != null ||
            await NativeExtensionStore.DownloadSourceCover(approved with { Consent = null }, policy, selection, address, token) != null ||
            await NativeExtensionStore.DownloadSourceCover(approved, policy, selection with { Source = source with { PackageSha256 = new string('a', 64) } }, address, token) != null ||
            await NativeExtensionStore.DownloadSourceCover(approved, policy, selection with { RemoteId = "other" }, address, token) != null ||
            await NativeExtensionStore.DownloadSourceCover(approved, policy, selection with { Source = source with { Signer = "other" } }, address, token) != null ||
            await NativeExtensionStore.DownloadSourceCover(approved, policy, selection, "https://fixture.invalid" + path, token) != null ||
            listener.Pending()) throw new Exception("Unapproved artwork request.");
        async Task Serve()
        {
            using var connection = await listener.AcceptTcpClientAsync(token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            if (await reader.ReadLineAsync(token) != $"GET {path} HTTP/1.1") throw new Exception("Wrong artwork path.");
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {generated.Length}\r\nConnection: close\r\n\r\n"), token);
            await stream.WriteAsync(generated, token);
        }
        var serving = Serve();
        if (save != null) await save(approved);
        var image = await NativeExtensionStore.DownloadSourceCover(approved, policy, selection, address, token)
            ?? throw new Exception("Generated source artwork rejected.");
        await serving;
        if (!image.SourceSha256.SequenceEqual(System.Security.Cryptography.SHA256.HashData(generated)))
            throw new Exception("Source artwork digest mismatch.");
        return image;
    }

    private static async Task Review(ExtensionSelection[] selections, ExtensionDiscovery service, byte[] apk, string title)
    {
        var directory = Directory.CreateTempSubdirectory("signed-review-");
        try
        {
            DatabaseMigrations.Apply(directory.FullName);
            using var db = ServerStore.CreateConnection(directory.FullName);
            db.Open();
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            var source = selections[0].Source;
            cmd.Parameters.AddWithValue("$signer", source.Signer);
            cmd.Parameters.AddWithValue("$hash", source.PackageSha256);
            cmd.Parameters.AddWithValue("$package", source.Package);
            cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(
                selections.Select(s => new { id = s.Source.SourceId, name = "Synthetic", language = "en" })));
            cmd.CommandText = """
                INSERT INTO catalog_work(id,first_key) VALUES ('work','original'),('other','unrelated');
                INSERT INTO native_extension_installed VALUES
                    ($package,'fixture','https://example.invalid','Synthetic',1,'1.4.1','1.4',$signer,$hash,$ids,
                     'now','verified-stored-runtime-unavailable');
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                INSERT INTO series_metadata(id, series_key, title, kind, updated_at)
                    VALUES ('original','alpha','Alpha','manga','now'),('unrelated','beta','Beta','manga','now');
                INSERT INTO catalog_work_alias(work_key,work_id) VALUES ('original','work'),('unrelated','other');
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
            cmd.Transaction = null;
            var artifacts = Directory.CreateDirectory(Path.Combine(directory.FullName, "native-extension-artifacts"));
            var file = Path.Combine(artifacts.FullName, source.PackageSha256 + ".apk");
            await File.WriteAllBytesAsync(file, apk);
            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
            var policy = new FixtureArtwork(source, selections[0].RemoteId);
            using var store = new NativeExtensionStore(directory.FullName, builder.Configuration, builder.Environment,
                new ApprovedDiscovery(service, key => selections.Any(s => s.Source == key) ? new(true,true,true,false) : null, Artwork: policy, Chapters: policy, Metadata: key => key == source));
            await store.SetEnabledAsync(true, default);
            if (store.Snapshot(null, null, null).BrowseSources?.Count != 2) throw new Exception("Source approval mismatch.");
            foreach (var selected in selections)
            {
                var page = await store.BrowseAsync(new(selected.Source, "search", 1, title), default);
                var hit = page.Hits.Single();
                var target = store.Review(new(hit.Selection, "Alpha")).Single();
                if (hit.RemoteId != selected.RemoteId || hit.Title != title || target.WorkId != "work" ||
                    await store.LinkAsync(new(hit.Selection, target.WorkId), default) != "Added" ||
                    await store.LinkAsync(new(hit.Selection, target.WorkId), default) != "AlreadyLinked")
                    throw new Exception("Unexpected reviewed association.");
                try { await store.LinkAsync(new(hit.Selection, "other"), default); throw new Exception("Conflict accepted."); }
                catch (NativeExtensionFailure e) when (e.Status == 409) { }
            }
            if (store.SourceSeries(1, "Alpha").Items.Count != 2)
                throw new Exception("Linked source listing lost a source.");
            // Separate scenario, retaining the verified package and both original works.
            cmd.CommandText = "SELECT COUNT(*) FROM extension_work_link WHERE work_id='work' AND package_sha256=$hash";
            if ((long)cmd.ExecuteScalar()! != 2) throw new Exception("Missing signed associations.");
            cmd.CommandText = "DELETE FROM extension_work_link";
            cmd.ExecuteNonQuery();
            var first = (await store.BrowseAsync(new(source, "popular", 1, ""), default)).Hits.Single();
            try { await store.AddSeriesAsync(new(first.Selection, false), default); throw new Exception("Confirmation skipped."); }
            catch (NativeExtensionFailure e) when (e.Status == 400) { }
            var review = new MetadataChange(title, "manga", null, "Owner-reviewed summary", null, null, null);
            try
            {
                await store.AddSeriesAsync(new(first.Selection, true, Edited: review with { Title = "  " }), default);
                throw new Exception("Invalid edited title accepted.");
            }
            catch (NativeExtensionFailure e) when (e.Status == 400) { }
            var picture = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAwAAAASCAIAAADgy6hbAAAAFUlEQVR4nGMQkdMgiBhGFY0qorciAL6oS/F3VggQAAAAAElFTkSuQmCC");
            if (first.Metadata?.Cover != FixtureArtwork.Address) throw new Exception("Missing approved cover.");
            WorkChoice created = null!;
            var downloaded = await AcquireCover(picture, async artwork =>
            {
                created = await store.AddSeriesAsync(new(first.Selection, true, Edited: review, SaveSourceCover: true), default, artwork);
            });
            try { await store.AddSeriesAsync(new(first.Selection, true), default); throw new Exception("Duplicate accepted."); }
            catch (NativeExtensionFailure e) when (e.Status == 409) { }
            var alternate = selections.Single(x => x.Source != source);
            var other = (await store.BrowseAsync(new(alternate.Source, "latest", 1, ""), default)).Hits.Single();
            if (other.Metadata?.Cover != null) throw new Exception("Another source inherited artwork access.");
            try { await store.AddSeriesAsync(new(other.Selection, true), default); throw new Exception("Title collision accepted."); }
            catch (NativeExtensionFailure e) when (e.Status == 409) { }
            if (store.Review(new(other.Selection, title, Automatic: true)).Single().WorkId != created.WorkId ||
                store.Review(new(other.Selection, title)).Single() != created ||
                await store.LinkAsync(new(other.Selection, created.WorkId), default) != "Added")
                throw new Exception("Missing new series in reviewed targets.");
            cmd.CommandText = "SELECT COUNT(*) FROM series_metadata WHERE summary='Owner-reviewed summary'";
            if ((long)cmd.ExecuteScalar()! != 1) throw new Exception("Link changed owner metadata.");
            var saved = store.SourceSeries(1, title).Items;
            if (saved.Count != 2 || saved.Any(x => x.WorkId != created.WorkId || x.Title != title))
                throw new Exception("New series lost a source.");
            cmd.CommandText = "SELECT COUNT(*) FROM series_metadata";
            if ((long)cmd.ExecuteScalar()! != 3) throw new Exception("Duplicate metadata created.");
            var library = new LibraryStore(directory.FullName, () => []);
            var rootId = Guid.NewGuid();
            cmd.Parameters.AddWithValue("$root", rootId);
            cmd.Parameters.AddWithValue("$created", created.WorkId);
            cmd.CommandText = """
                INSERT INTO library_root(id,path_key,state) VALUES ($root,'generated-root','complete');
                INSERT INTO library_folder(root_id,path,kind) VALUES ($root,'generated-root','both');
                """;
            cmd.ExecuteNonQuery();
            // Generated artwork only. An explicit choice or a previous successful fetch always wins.
            cmd.CommandText = "SELECT work_key FROM catalog_work_alias WHERE work_id=$created";
            var artworkId = (string)cmd.ExecuteScalar()!;

            if (Guid.TryParseExact(first.RemoteId, "D", out _))
            {
                var request = new ExtensionMetadataRequest(first.Selection, created.WorkId);
                try { await store.ReviewMetadataAsync(request with { Selection = other.Selection }, default); throw new Exception("Unregistered source accepted."); }
                catch (NativeExtensionFailure e) when (e.Status == 409) { }
                var proposal = await store.ReviewMetadataAsync(request, default);
                if (proposal.Fields.Length != 2) throw new Exception("Incomplete metadata review.");
                try { await store.ReviewMetadataAsync(request with { WorkId = Guid.NewGuid().ToString("N") }, default); throw new Exception(); }
                catch (NativeExtensionFailure e) when (e.Status == 409) { }
                var apply = request with { Revision = proposal.Revision, Fields = ["status"] };
                try { await store.ReviewMetadataAsync(apply with { Fields = ["cover"] }, default); throw new Exception("Unexpected artwork edit."); }
                catch (NativeExtensionFailure e) when (e.Status == 409) { }
                await store.ReviewMetadataAsync(apply, default);
                try { await store.ReviewMetadataAsync(apply with { Fields = ["summary"] }, default); throw new Exception(); }
                catch (NativeExtensionFailure e) when (e.Status == 409) { }
                var key = new ChapterLink(created.WorkId, source.Package, source.SourceId, first.RemoteId);
                cmd.CommandText = "DELETE FROM series_cover_preference WHERE series_id=$artId";
                cmd.Parameters.AddWithValue("$artId", artworkId);
                if (cmd.ExecuteNonQuery() != 1) throw new Exception("New cover missing.");
                await AcquireCover(picture, async request =>
                {
                    await store.RefreshChaptersAsync(key, default, request with { Consent = false });
                    if (policy.Lookups != 0) throw new Exception("Unapproved cover lookup.");
                    await store.RefreshChaptersAsync(key, default, request);
                    await store.RefreshChaptersAsync(key, default, request);
                    if (policy.Lookups != 1) throw new Exception("Missing or repeated cover lookup.");
                });
            }
            await File.WriteAllBytesAsync(file, apk[..^1]);
            try { await store.BrowseAsync(new(source, "popular", 1, ""), default); throw new Exception("Modified APK accepted."); }
            catch (NativeExtensionFailure e) when (e.Status == 409) { }
            try { store.Review(new(Guid.NewGuid(), "")); throw new Exception("Unknown selection accepted."); }
            catch (NativeExtensionFailure e) when (e.Status == 409) { }
            await store.SetEnabledAsync(false, default);
            if (store.SourceSeries(1, null).Items.Count != 2) throw new Exception("Disabling hid saved series.");
            picture = downloaded.Encoded;
            using (var coverTx = db.BeginTransaction())
            {
                // A subsequent write must not replace the saved or refreshed artwork.
                NativeExtensionStore.SaveSourceCover(coverTx, artworkId, new([1,2,3], new byte[32], "https://fixture.invalid/replacement"));
                coverTx.Commit();
            }
            var remote = library.ReadSeries(rootId, 0, 50, SeriesFilters.Empty, view: "library", withSources: true);
            var card = remote.Items.Single();
            var restarted = new LibraryStore(directory.FullName, () => []);
            if (!card.HasCover || card.RootId != Guid.Empty || !LibraryEndpoints.IsSeriesKey(card.Key) ||
                restarted.ReadSeriesDetails(card.RootId, card.Key, Guid.NewGuid(), true)?.WorkId != created.WorkId ||
                restarted.ReadCover(card.RootId, card.Key, thumbnail: true) is not { Data.Length: > 0, ProviderUrl: null } ||
                restarted.ReadCover(card.RootId, card.Key, highResolution: true)?.Data?.SequenceEqual(picture) != true ||
                restarted.ReadCover(card.RootId, new string('0', 32) + artworkId) != null)
                throw new Exception("Offline linked artwork or route isolation failed.");
            var savedMetadata = restarted.ReadSeriesDetails(card.RootId, card.Key, Guid.NewGuid(), true)!.Metadata!;
            if (Guid.TryParse(first.RemoteId, out _) && (savedMetadata.Status != "ongoing" ||
                savedMetadata.Summary != "Owner-reviewed summary" || savedMetadata.FieldOrigins?.GetValueOrDefault("status")?.Source != "extension"))
                throw new Exception("Selective metadata review lost edits or provenance.");
            if (savedMetadata.FieldOrigins?.GetValueOrDefault("title") is not { Source: "extension", Reference: { } reference } ||
                savedMetadata.FieldOrigins.GetValueOrDefault("summary")?.Source != "manual" ||
                savedMetadata.FieldOrigins.GetValueOrDefault("cover")?.Reference != reference)
                throw new Exception("Reviewed extension provenance or manual edits lost.");
            using var provenance = System.Text.Json.JsonDocument.Parse(reference);
            if (provenance.RootElement.GetProperty("RemoteId").GetString() != first.RemoteId ||
                provenance.RootElement.GetProperty("Language").GetString() != "en" ||
                provenance.RootElement.GetProperty("Source").GetProperty("SourceId").GetString() != source.SourceId)
                throw new Exception("Another source replaced the original attribution.");
            if (restarted.SaveLinkedMetadata(card.Key, savedMetadata with { Summary = "Offline synopsis" }, false, null, null) == null ||
                library.ReadSeriesDetails(card.RootId, card.Key, Guid.NewGuid(), true)?.Metadata?.Summary != "Offline synopsis" ||
                library.ReadCover(card.RootId, card.Key, highResolution: true)?.Data?.SequenceEqual(picture) != true)
                throw new Exception("Editing the linked series lost metadata or artwork.");
            if (remote.Total != 1 || remote.Items.Single().SourceWork != created.WorkId ||
                library.ReadSeries(rootId, 0, 50, SeriesFilters.Empty, view: "library").Total != 0)
                throw new Exception("Remote title absent or leaked into local-only inventory.");
            cmd.CommandText = """
                INSERT INTO library_content(id,sha256) VALUES ('content',zeroblob(32));
                INSERT INTO library_file(id,root_id,relative_path,extension,size,modified_at,content_id,series_key)
                    VALUES ('file',$root,'Sample/Ch.1.cbz','cbz',30,'2026-01-01','content','sample');
                INSERT INTO series_metadata_binding SELECT $root,'sample',work_key FROM catalog_work_alias WHERE work_id=$created;
                INSERT INTO content_metadata(content_id,metadata_id) SELECT 'content',work_key FROM catalog_work_alias WHERE work_id=$created;
                """;
            cmd.ExecuteNonQuery();
            var mixed = library.ReadSeries(rootId, 0, 50, SeriesFilters.Empty, view: "library", withSources: true);
            if (restarted.ReadSeriesDetails(card.RootId, card.Key, Guid.NewGuid(), true) != null ||
                restarted.ReadSeriesDetails(rootId, "sample", Guid.NewGuid(), true, includeSources: true)?.HasLinkedSources != true ||
                mixed.Total != 1 || mixed.Items.Single() is not { SourceWork: null, FileCount: 1, Key: "sample" })
                throw new Exception("Two source links shadowed or duplicated the published file.");
            var resultPage = library.ReadAssociationSeries("", 0, 10, publishedOnly: true);
            var pastEnd = library.ReadAssociationSeries("", 10, 10, publishedOnly: true);
            if (resultPage.Total != 1 || resultPage.Items.Single() is not { HasCover: true, SeriesKey: "sample" } ||
                resultPage.Items.Single().RootId != rootId || pastEnd.Total != 1 || pastEnd.Items.Count != 0 ||
                library.ReadAssociationSeries("absent fixture", 0, 10, publishedOnly: true).Total != 0)
                throw new Exception("Association page totals, cover location or null file-title handling changed.");
            cmd.CommandText = """
                UPDATE library_file SET series_title='Local alternate fixture' WHERE id='file';
                INSERT INTO series_metadata_provider(series_id,provider,external_id)
                SELECT work_key,'anilist','123456' FROM catalog_work_alias WHERE work_id=$created;
                """;
            cmd.ExecuteNonQuery();
            if (!library.ReadRoots().Single(r => r.Id == rootId).HasCovers ||
                library.ReadAssociationSeries("Local alternate", 0, 10, publishedOnly: true).Items.Single().Id != artworkId ||
                library.ReadAssociationSeries("anilist:123456", 0, 10, publishedOnly: true).Items.Single().Id != artworkId)
                throw new Exception("Published title or exact provider association lookup failed.");
            cmd.CommandText = "UPDATE content_metadata SET reviewed_locations_only=1 WHERE content_id='content'";
            cmd.ExecuteNonQuery();
            if (library.ReadAssociationSeries("Local alternate", 0, 10, publishedOnly: true).Total != 0 ||
                library.ReadAssociationSeries("anilist:123456", 0, 10, publishedOnly: true).Total != 0)
                throw new Exception("Unreviewed file location leaked into published lookup.");


        }
        finally { directory.Delete(recursive: true); }
    }
}
