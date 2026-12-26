using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MangaOrganizer.Server;

internal sealed record NativeExtensionSource(string Id, string Name, string Language);
internal sealed record NativeExtensionEntry(string PackageName, string Name, long VersionCode, string VersionName,
    string LibraryVersion, string ApkUrl, IReadOnlyList<NativeExtensionSource> Sources, string? IconUrl = null)
{
    internal bool Compatible => ApkUrl.Length != 0 && LibraryVersion is ("1.3" or "1.4" or "1.5" or "1.6");
}
internal sealed record NativeExtensionInventory(string Url, string Name, string Signer, IReadOnlyList<NativeExtensionEntry> Entries);
internal sealed class NativeExtensionCatalog(NativeExtensionTransport transport)
{
    internal static bool TrySigner(string? candidate, out string signer)
    {
        signer = (candidate ?? "").Replace(":", "", StringComparison.Ordinal).Trim().ToLowerInvariant();
        return signer.Length == 64 && signer.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }
    internal static string RequireSigner(string? candidate) =>
        TrySigner(candidate, out var signer) ? signer : throw new NativeExtensionFailure(400, "A SHA-256 certificate fingerprint is required.");
    private static JsonDocument Parse(byte[] input)
    {
        try
        {
            var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 24 });
            CheckUnique(document.RootElement);
            return document;
        }
        catch (JsonException) { throw new NativeExtensionFailure(400, "Malformed or unsupported repository JSON."); }
    }
    private static void CheckUnique(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw new NativeExtensionFailure(400, "Duplicate repository JSON field.");
                CheckUnique(property.Value);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var child in node.EnumerateArray()) CheckUnique(child);
    }
    private static JsonElement Field(JsonElement node, string key)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(key, out var value))
            throw new NativeExtensionFailure(400, "Repository is missing required fields.");
        return value;
    }
    private static string Text(JsonElement node, string key, int max = 256)
    {
        var value = Field(node, key);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
            string.IsNullOrWhiteSpace(text) || text.Length > max || text.Any(char.IsControl))
            throw new NativeExtensionFailure(400, "Malformed repository text field.");
        return text;
    }
    private static bool HasValue(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var prop) && prop.ValueKind != JsonValueKind.Null;
    private static long Code(JsonElement node, string key)
    {
        var value = Field(node, key);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var code) || code is < 1 or > 9007199254740991L)
            throw new NativeExtensionFailure(400, "Invalid or unsupported extension version code.");
        return code;
    }
    private static IReadOnlyList<NativeExtensionSource> Sources(JsonElement raw, bool legacy)
    {
        if (raw.ValueKind != JsonValueKind.Array || raw.GetArrayLength() is < 1 or > 128)
            throw new NativeExtensionFailure(400, "Repository requires explicit source identities.");
        List<NativeExtensionSource> result = [];
        HashSet<long> ids = [];
        foreach (var item in raw.EnumerateArray())
        {
            var id = Field(item, "id");
            long number;
            if (!(id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out number) ||
                id.ValueKind == JsonValueKind.String && long.TryParse(id.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number))
                || number == 0 || !ids.Add(number))
                throw new NativeExtensionFailure(400, "Invalid or duplicate source identity.");
            var lang = Text(item, legacy ? "lang" : "language", 24).ToLowerInvariant();
            if (lang != "other" && !Regex.IsMatch(lang, @"^[a-z]{2,3}(?:[-_][a-z0-9]{2,8})*$", RegexOptions.CultureInvariant))
                throw new NativeExtensionFailure(400, "Unsupported source language identifier.");
            result.Add(new(number.ToString(CultureInfo.InvariantCulture), Text(item, "name"), lang));
        }
        return result;
    }
    private static IReadOnlyList<NativeExtensionEntry> Entries(JsonElement list, Uri canonical, bool legacy, bool protobuf = false)
    {
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 5000)
            throw new NativeExtensionFailure(400, "Unsupported repository catalog or too many entries.");
        List<NativeExtensionEntry> entries = [];
        HashSet<string> packages = new(StringComparer.Ordinal);
        var totalSources = 0;
        foreach (var item in list.EnumerateArray())
        {
            var package = Text(item, legacy ? "pkg" : "packageName");
            if (!IsPackage(package) || !packages.Add(package))
                throw new NativeExtensionFailure(400, "Invalid or duplicate extension package.");
            var name = Text(item, "name");
            var version = Text(item, legacy ? "version" : "versionName", 64);
            var code = Code(item, legacy ? "code" : "versionCode");
            if (!Regex.IsMatch(version, @"^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9._-]+)?$", RegexOptions.CultureInvariant))
                throw new NativeExtensionFailure(400, "Invalid extension version.");
            string library, apkUrl;
            if (legacy)
            {
                library = string.Join('.', version.Split('.')[..2]);
                var apk = Text(item, "apk", 180);
                if (!Regex.IsMatch(apk, @"^[A-Za-z0-9_.-]+\.apk$", RegexOptions.CultureInvariant) || apk.Contains("..", StringComparison.Ordinal))
                    throw new NativeExtensionFailure(400, "Invalid repository APK path.");
                apkUrl = new Uri(canonical, "apk/" + apk).AbsoluteUri;
            }
            else
            {
                library = Text(item, "extensionLib", 16);
                var url = NativeExtensionTransport.ParseUrl(Text(Field(item, "resources"), "apkUrl", 2048));
                // Discard cross-origin download destinations entirely for protobuf catalogs.
                apkUrl = NativeExtensionTransport.GitHubRelease(canonical, url) || NativeExtensionTransport.SameOrigin(canonical, url)
                    ? url.AbsoluteUri : protobuf ? string.Empty : throw new NativeExtensionFailure(400, "Unsupported APK origin.");
            }
            var sources = Sources(Field(item, "sources"), legacy);
            totalSources += sources.Count;
            if (totalSources > 40000) throw new NativeExtensionFailure(400, "Repository source count exceeds the supported limit.");
            var iconUrl = !legacy && Field(item, "resources").TryGetProperty("iconUrl", out var icon)
                && icon.ValueKind == JsonValueKind.String
                ? NativeExtensionIcons.Allowed(canonical, icon.GetString())?.AbsoluteUri : null;
            entries.Add(new(package, name, code, version, library, apkUrl, sources, iconUrl));
        }
        return entries;
    }
    internal static bool IsPackage(string value) => value.Length <= 255 &&
        Regex.IsMatch(value, @"^[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant);
    internal async Task<NativeExtensionInventory> ReadAsync(string? requested, CancellationToken cancellation)
    {
        var uri = NativeExtensionTransport.ParseUrl(requested);
        var bytes = await transport.ReadJsonAsync(uri, cancellation);
        var protobuf = uri.AbsolutePath.EndsWith(".pb", StringComparison.OrdinalIgnoreCase);
        using var first = Parse(protobuf ? NativeProtobufIndex.Decode(bytes) : bytes);
        if (first.RootElement.ValueKind == JsonValueKind.Array)
        {
            if (!uri.AbsolutePath.EndsWith("/index.min.json", StringComparison.Ordinal))
                throw new NativeExtensionFailure(400, "Legacy indexes must use index.min.json.");
            var canonical = new Uri(uri, "repo.json");
            using var metadata = Parse(await transport.ReadJsonAsync(canonical, cancellation));
            return ReadLegacy(metadata.RootElement, first.RootElement, canonical);
        }
        if (first.RootElement.ValueKind != JsonValueKind.Object)
            throw new NativeExtensionFailure(400, "Unsupported repository format.");
        if (HasValue(first.RootElement, "meta"))
        {
            if (!uri.AbsolutePath.EndsWith("/repo.json", StringComparison.Ordinal))
                throw new NativeExtensionFailure(400, "Legacy repository metadata must use repo.json.");
            using var index = Parse(await transport.ReadJsonAsync(new Uri(uri, "index.min.json"), cancellation));
            return ReadLegacy(first.RootElement, index.RootElement, uri);
        }
        var name = Text(first.RootElement, "name");
        var signer = RequireSigner(Text(first.RootElement, "signingKey", 128));
        if (HasValue(first.RootElement, "extensionListUrl"))
        {
            var index = NativeExtensionTransport.SameOriginUrl(uri, Text(first.RootElement, "extensionListUrl", 2048));
            using var external = Parse(await transport.ReadJsonAsync(index, cancellation));
            return new(uri.AbsoluteUri, name, signer, Entries(Field(external.RootElement, "extensions"), uri, false));
        }
        return new(uri.AbsoluteUri, name, signer, Entries(Field(Field(first.RootElement, "extensionList"), "extensions"), uri, false, protobuf));
    }
    private static NativeExtensionInventory ReadLegacy(JsonElement metadata, JsonElement index, Uri canonical)
    {
        if (HasValue(metadata, "index_v2"))
            throw new NativeExtensionFailure(400, "Legacy repository redirects to a new index. Add the new HTTPS index explicitly for separate trust review.");
        var meta = Field(metadata, "meta");
        return new(canonical.AbsoluteUri, Text(meta, "name"), RequireSigner(Text(meta, "signingKeyFingerprint", 128)),
            Entries(index, canonical, true));
    }
}
