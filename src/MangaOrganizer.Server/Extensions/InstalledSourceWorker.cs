using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MangaOrganizer.Server;

// Qualified profiles. Identity, transport plan and arguments are host-owned.
internal sealed partial class InstalledSourceWorker(NativeExtensionTransport transport, Func<DiscoverySource, string> artifact,
    InstalledBrowsePlan? plan = null, bool approvedSearch = false)
    : IDiscoveryTransport
{
    private static readonly SemaphoreSlim Active = new(1, 1);
    private const string Package = "eu.kanade.tachiyomi.extension.all.peppercarrot";
    private const string Digest = "9b4db1d74811a61dc3a1e6051eec9123205793d99dbf1e6971edb5152c1006b7";
    internal static readonly DiscoverySource Profile = new(Package,
        "9add655a78e96c4ec7a53ef89dccb557cb5d767489fac5e785d671a5a75d4da2", "279282683217001983", Digest);

    private static readonly DiscoverySource Rebuild = Profile with { PackageSha256 =
        "477762ecb7579319e6fb93725d36818b54e391779ddb677364fb90fbd48cd46b" };

    internal static bool Qualified(DiscoverySource source) => source == Profile || source == Rebuild;

    private static bool SupportedUser()
    {
        if (OperatingSystem.IsWindows()) return true;
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var ids = File.ReadLines("/proc/self/status").FirstOrDefault(s => s.StartsWith("Uid:", StringComparison.Ordinal))
                ?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return ids is { Length: 5 } && ids.Skip(1).All(id => uint.TryParse(id, out var n) && n > 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool Matches(NativeStoredExtension package, NativeExtensionSource source) =>
        package.VersionCode == 106002 && package.VersionName == "1.6.2" && package.LibraryVersion == "1.6" &&
        source.Name == "Pepper&Carrot" && source.Language == "all" &&
        Qualified(new DiscoverySource(package.PackageName, package.Signer, source.Id, package.Sha256)) &&
        PrivateApkTool.Available && File.Exists(Path.Combine(PrivateApkTool.Root, "StockProbe.class")) && SupportedUser();

    public Task<DiscoveryPage> FetchAsync(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (plan == null || plan.Option.Identity != source || plan.Option.OwnerSearch != approvedSearch ||
            !plan.Allows(query.Mode, query.Page)) throw new InvalidOperationException();
        return plan.Run(this, source, query, token);
    }

    private async Task<DiscoveryPage> SingleCatalog(DiscoverySource source, DiscoveryQuery query, CancellationToken token)
    {
        if (!Qualified(source) || query.Mode != DiscoveryMode.Popular || query.Page != 1 || query.Text.Length != 0 ||
            query.Filters?.Count > 0) throw new InvalidOperationException();
        return Parse(await ExecuteAsync(source, null, null, token));
    }

    internal async Task<string> ExecuteAsync(DiscoverySource source, string? language, string? chapter, CancellationToken token)
    {
        if (!Qualified(source) || !SupportedUser() || !await Active.WaitAsync(0, token))
            throw new InvalidOperationException();
        try
        {
            using var frame = await VerifiedInput(source, source == Profile ? 109903 : 109971,
                "106002", "1.6.2", token);
            var metadata = await WorkerMetadata.Fetch(transport, token);
            _ = artifact(source);
            if (language != null)
            {
                if (language is not ("en" or "fr")) throw new InvalidDataException();
                if (chapter != null) DirectReading.CheckPath(language, chapter);
                frame.WriteByte(language == "en" ? (byte)1 : (byte)2);
                frame.WriteByte(checked((byte)(chapter?.Length ?? 0)));
                if (chapter != null) frame.Write(System.Text.Encoding.ASCII.GetBytes(chapter));
            }
            frame.Write(metadata);
            if (language != null)
            {
                await AppendHtml(frame, "/" + language + "/webcomics/peppercarrot.html", 81920, token);
                if (chapter != null) await AppendHtml(frame, chapter, 65536, token);
                _ = artifact(source);
            }
            frame.Position = 0;
            var result = await Launch(frame, token, "StockProbe", language == null ? "browse" : "read");
            token.ThrowIfCancellationRequested();
            _ = artifact(source);
            return result;
        }
        finally { Active.Release(); }
    }

    // Called only after profile admission, under the shared worker semaphore.
    private async Task<MemoryStream> VerifiedInput(DiscoverySource source, int size, string code,
        string version, CancellationToken token)
    {
        var apk = new byte[size];
        await using (var input = File.OpenRead(artifact(source)))
        {
            if (input.Length != size) throw new InvalidDataException();
            await input.ReadExactlyAsync(apk, token);
        }
        if (Convert.ToHexStringLower(SHA256.HashData(apk)) != source.PackageSha256)
            throw new InvalidDataException();
        using var signed = new MemoryStream(apk, writable: false);
        if (await Launch(signed, token, "VerifyPackage", source.Signer, source.Package, code, version)
            != source.PackageSha256) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        _ = artifact(source);
        var frame = new MemoryStream(size + 4096);
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, size);
        frame.Write(length);
        frame.Write(apk);
        return frame;
    }

    private async Task AppendHtml(Stream frame, string path, int maximum, CancellationToken token)
    {
        using var body = new MemoryStream();
        await transport.FetchAsync(new Uri("https://www.peppercarrot.com" + path), body, maximum,
            TimeSpan.FromSeconds(6), token, requiredMediaType: "text/html");
        byte[] bytes = body.ToArray();
        var text = new System.Text.UTF8Encoding(false, true).GetString(bytes);
        if (!text.Contains("<html", StringComparison.OrdinalIgnoreCase) || text.Contains((char)0))
            throw new InvalidDataException();
        byte[] size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
        frame.Write(size);
        frame.Write(bytes);
    }

    internal static DiscoveryPage Parse(string result)
    {
        const string prefix = "\u0001\u0002\u0003\u0004\u0005\u0006V1\t";
        if (result.Length > 256 || !result.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException();
        var fields = result[prefix.Length..].Split('\t');
        if (fields is not ["en", "Pepper&Carrot", "fr", "Pepper&Carrot (FR)"]) throw new InvalidDataException();
        return new([new(fields[0], fields[1]), new(fields[2], fields[3])], false);
    }

    private static Task<string> Launch(Stream input, CancellationToken token, params string[] operation)
        => LaunchWorker(input, token, operation, null);

    private static Task<string> LaunchWorker(Stream input, CancellationToken token, string[] operation, DiscoveryReplySlot? reply,
        CatalogueLocale catalogueLocale = CatalogueLocale.EnglishUS)
    {
        if (!PrivateApkTool.Check()) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        // The signed stock catalog selects extra default results from the JVM locale.
        // Keep its qualified baseline fixed. Reading language is an explicit frame field.
        string[] locale = operation switch
        {
            ["StockProbe", ..] => ["-Duser.language=en", "-Duser.country=US"],
            ["FactoryCatalogue"] => catalogueLocale switch
            {
                CatalogueLocale.EnglishUS => ["-Duser.language=en", "-Duser.country=US"],
                CatalogueLocale.FrenchCanada => ["-Duser.language=fr", "-Duser.country=CA"],
                _ => throw new InvalidDataException()
            },
            _ => []
        };
        return NativeExtensionVerifier.RunAsync(PrivateApkTool.Java,
            ["-XX:+DisableAttachMechanism", "-XX:-UsePerfData", "-XX:+UseSerialGC",
             "-Xmx192m", "-XX:MaxMetaspaceSize=64m", "-XX:ActiveProcessorCount=2", "-Xverify:all",
             "-Xshare:off", "-XX:ReservedCodeCacheSize=32m", "-XX:CompressedClassSpaceSize=32m",
             "-Xss512k", "-XX:+ExitOnOutOfMemoryError", "-XX:-CreateCoredumpOnCrash", "--disable-@files",
             ..locale, "-cp", ".:apksig.jar", ..operation], token, input, reply);
    }
}
