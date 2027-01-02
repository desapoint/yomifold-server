using System.Collections.Concurrent;

namespace MangaOrganizer.Server;

internal enum CatalogueLocale { EnglishUS, FrenchCanada }

internal sealed record CatalogueReview(string Token, bool Active, string[] Operations, string[] Destinations, string? Entry, int Count, string? InventoryHash, string? Dex);
internal sealed record CatalogueDecision(string PackageName, string Token, string Action);

// Registered by the trusted host only. No repository or user input selects the command.
internal sealed record ReviewedCatalogue(string Package, string Signer, string Sha, int Size,
    int Code, string Version, string Library, string Policy, DiscoveryCapabilities Modes, CatalogueRoute? Popular = null,
    CatalogueBatch? Batch = null, CatalogueLocale Locale = CatalogueLocale.EnglishUS,
    CatalogueRoute? Latest = null, CatalogueRoute? Search = null,
    string? Entry = null, int Count = 0, string? InventoryHash = null, string? Dex = null)
{
    internal CatalogueReview Review(string token, bool active)
    {
        var operations = new List<string>();
        if (Modes.Popular) operations.Add("Popular");
        if (Modes.Latest) operations.Add("Latest");
        if (Modes.Search) operations.Add(Modes.Filters ? "Search with filters" : "Search");
        var destinations = new List<string>();
        foreach (var mode in new[] { DiscoveryMode.Popular, DiscoveryMode.Latest, DiscoveryMode.Search })
            if (Route(mode) is { } route)
                destinations.Add($"{mode} GET https://{route.Host}{route.Path}");
        if (Batch != null) destinations.Add(Batch.Notice);
        return new(token, active, operations.ToArray(), destinations.ToArray(), Entry, Count, InventoryHash, Dex);
    }

    internal CatalogueRoute? Route(DiscoveryMode mode) => mode switch
    {
        DiscoveryMode.Popular => Popular,
        DiscoveryMode.Latest => Latest,
        DiscoveryMode.Search => Search,
        _ => throw new InvalidDataException()
    };

    internal string Notice(NativeExtensionSource source)
    {
        if (Batch != null)
            return $"Allow isolated Popular for {source.Name}. Fixed GET requests (208 KiB total): {Batch.Notice}";
        var routes = new List<string>();
        foreach (var mode in new[] { DiscoveryMode.Popular, DiscoveryMode.Latest, DiscoveryMode.Search })
            if (Route(mode) is { } route)
                routes.Add($"{mode} GET https://{route.Host}{route.Path}");
        if (routes.Count == 0) return $"Allow isolated offline browsing for {source.Name} ({source.Language}). No network.";
        return $"Allow isolated browsing for {source.Name} ({source.Language}). {string.Join(", ", routes)}. " +
            "One request per page (pages 1–2, 8 KiB each)." +
            (Search == null ? "" : " Search sends the search text and selected filter values.");
    }
}

// Only a compiled host plan can supply the ordered, validated metadata responses.
internal sealed class CatalogueBatch(IEnumerable<(string Url, string Type, int Limit)> plan, Action<int, byte[]> validate)
{
    private readonly (string Url, string Type, int Limit)[] resources = plan.ToArray();
    internal int Count => resources.Length;
    internal string Notice => string.Join(", ", resources.Select(r => r.Url));
    internal string Binding => System.Text.Json.JsonSerializer.Serialize(resources.Select(r => new { r.Url, r.Type, r.Limit }));
    internal async Task Append(Stream input, NativeExtensionTransport transport, CancellationToken token)
    {
        if (Count is < 1 or > 4) throw new InvalidDataException();
        input.WriteByte((byte)Count);
        int[] ceilings = [128, 49152, 163840, 24576];
        for (int slot = 0; slot < Count; slot++)
        {
            var (url, type, limit) = resources[slot];
            if (limit < 1 || limit > ceilings[slot] || type is not ("text/plain" or "text/html" or "application/json"))
                throw new InvalidDataException();
            if (url.Length > 512 || url.Any(c => c < 33 || c > 126) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                !uri.IsDefaultPort || uri.UserInfo != "" || uri.Fragment != "" || uri.AbsoluteUri != url)
                throw new InvalidDataException();
            input.WriteByte((byte)(url.Length >> 8));
            input.WriteByte((byte)url.Length);
            input.Write(System.Text.Encoding.ASCII.GetBytes(url));
        }
        var data = await WorkerMetadata.FetchPlan(resources, validate, transport, token);
        token.ThrowIfCancellationRequested();
        if (data.Length is < 1 or > 212992 + 16) throw new InvalidDataException();
        input.Write(data);
    }
}

// One fixed path, no credentials, dynamic hosts, headers or extension-supplied query strings.
internal sealed record CatalogueRoute(string Host, string Path, bool IncludeLanguage = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool OmitDefaults = false)
{
    internal Uri ForRequest(CatalogueProjection projection, DiscoveryQuery query)
    {
        var url = Target(query.Page).AbsoluteUri;
        if (IncludeLanguage) url += "&lang=" + Uri.EscapeDataString(projection.Source.Language);
        if (query.Mode == DiscoveryMode.Search)
        {
            url += "&q=" + Uri.EscapeDataString(query.Text);
            for (int i = 0; i < projection.Filters.Length; i++)
            {
                int value = projection.Choice(query, i);
                if (OmitDefaults && value == projection.Defaults[i]) continue;
                url += $"&{projection.Filters[i].Key}=" + value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (url.Length > 512) throw new InvalidDataException("Catalogue route exceeds its budget.");
            }
        }
        if (url.Length > 512) throw new InvalidDataException("Catalogue route exceeds its budget.");
        var target = new Uri(url);
        if (target.AbsoluteUri != url || target.Host != Host || target.AbsolutePath != Path || target.Fragment != "")
            throw new InvalidDataException();
        return target;
    }

    internal Uri Target(int page)
    {
        if (page is < 1 or > 2 || Host.Length > 200 || Uri.CheckHostName(Host) != UriHostNameType.Dns ||
            !Host.Contains('.') || Host.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-')) ||
            Path.Length is < 2 or > 200 || Path[0] != '/' || Path.Contains("//", StringComparison.Ordinal) ||
            Path.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_')))
            throw new InvalidDataException();
        var url = $"https://{Host}{Path}?page={page}";
        var target = new Uri(url);
        if (target.Host != Host || target.AbsoluteUri != url) throw new InvalidDataException();
        return target;
    }
}

internal sealed partial class NativeExtensionStore
{
    private readonly Dictionary<string, ReviewedCatalogue> reviewedCatalogues = CatalogueManifest.Load();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> runningCatalogues = new();
    private sealed record CatalogueBinding(ReviewedCatalogue Profile, string Binding, CatalogueReview Review,
        CatalogueProjection[] Sources);

    private void StopCatalogues(string? package = null)
    {
        foreach (var pair in runningCatalogues)
            if (package == null || package == pair.Key)
                try { pair.Value.Cancel(); } catch (ObjectDisposedException) { }
    }

    private CatalogueBinding? CatalogueState(NativeStoredExtension installed)
    {
        if (catalogueOwner == Guid.Empty || !reviewedCatalogues.TryGetValue(installed.Sha256, out var profile) ||
            installed.PackageName != profile.Package ||
            installed.Signer != profile.Signer || installed.Sha256 != profile.Sha ||
            installed.VersionCode != profile.Code || installed.VersionName != profile.Version ||
            installed.LibraryVersion != profile.Library) return null;
        var binding = Fingerprint("offline-discovery-v1", catalogueOwner.ToString("D"), profile.Policy, profile.Locale.ToString(),
            System.Text.Json.JsonSerializer.Serialize(new { profile.Popular, profile.Latest, profile.Search, Batch = profile.Batch?.Binding }),
            profile.Package, profile.Signer, profile.Sha, System.Text.Json.JsonSerializer.Serialize(profile.Modes),
            installed.RepositoryId, installed.InstalledAt,
            Serialize(installed.Sources));
        using var db = Open();
        using var command = Command(db, null, """
            SELECT decision,schema_text FROM extension_catalogue_consent
            WHERE package_name=$pkg AND binding=$binding AND owner_id=$owner
            """, ("$pkg", profile.Package), ("$binding", binding), ("$owner", catalogueOwner.ToString("D")));
        using var reader = command.ExecuteReader();
        bool saved = reader.Read();
        var token = Fingerprint(binding, saved ? reader.GetString(0) : "new");
        if (!saved || reader.IsDBNull(1)) return new(profile, binding, profile.Review(token, false), []);
        var sources = CatalogueProjection.Parse(reader.GetString(1));
        CheckSources(installed, sources);
        return new(profile, binding, profile.Review(token, true), sources);
    }

    private static void CheckSources(NativeStoredExtension package, CatalogueProjection[] projections)
    {
        if (!package.Sources.OrderBy(s => s.Id, StringComparer.Ordinal).SequenceEqual(
                projections.Select(p => p.Source).OrderBy(s => s.Id, StringComparer.Ordinal)))
            throw new NativeExtensionFailure(409, "Discovered sources differ from the installed catalog.");
    }

    internal Task<bool> DecideCatalogueAsync(Guid owner, CatalogueDecision decision, CancellationToken token) =>
        MutateAsync(async () =>
        {
            if (owner == Guid.Empty || owner != catalogueOwner || decision.PackageName is not { Length: > 0 and <= 255 })
                throw ReviewChanged();
            using var db = Open();
            var package = FindInstalled(db, decision.PackageName) ?? throw ReviewChanged();
            var state = CatalogueState(package) ?? throw ReviewChanged();
            if (decision.Token != state.Review.Token ||
                decision.Action != (state.Review.Active ? "revoke" : "discover")) throw ReviewChanged();
            string? schema = null;
            if (decision.Action == "discover")
            {
                if (!verifier.Available || package.State != Stored) throw ReviewChanged();
                string Artifact(DiscoverySource key)
                {
                    var path = ArtifactPath(key.PackageSha256);
                    UpgradeBackup.RequireOrdinaryPath(artifacts);
                    UpgradeBackup.RequireOrdinaryPath(path);
                    return path;
                }
                var key = new DiscoverySource(package.PackageName, package.Signer, package.Sources.First().Id, package.Sha256);
                var worker = new InstalledSourceWorker(transport, Artifact);
                var rows = CatalogueProjection.Parse(await worker.InvokeCatalogue(state.Profile, key, null, null, token));
                CheckSources(package, rows);
                schema = rows[0].Schema;
            }
            token.ThrowIfCancellationRequested();
            Execute(db, null, """
                INSERT INTO extension_catalogue_consent(package_name,owner_id,binding,decision,schema_text)
                VALUES ($pkg,$owner,$binding,$decision,$schema)
                ON CONFLICT(package_name) DO UPDATE SET owner_id=excluded.owner_id,binding=excluded.binding,
                    decision=excluded.decision,schema_text=excluded.schema_text
                """, ("$pkg", package.PackageName), ("$owner", owner.ToString("D")), ("$binding", state.Binding),
                ("$decision", Guid.NewGuid().ToString("N")), ("$schema", (object?)schema ?? DBNull.Value));
            StopCatalogues(package.PackageName);
            return schema != null;
        }, token);

    private IEnumerable<BrowseOption> CatalogueOptions(NativeStoredExtension package, CatalogueBinding state)
    {
        foreach (var source in state.Sources)
        {
            var key = new DiscoverySource(package.PackageName, package.Signer, source.Source.Id, package.Sha256);
            int pages = state.Profile.Batch == null ? 2 : 1;
            var plan = source.Bind(key, state.Profile.Modes, pages,
                state.Profile.Notice(source.Source),
                async (worker, identity, query, token) =>
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (identity != key || !runningCatalogues.TryAdd(key.Package, stop)) throw ReviewChanged();
                    try
                    {
                        var result = await worker.InvokeCatalogue(state.Profile, identity, source, query, stop.Token);
                        stop.Token.ThrowIfCancellationRequested();
                        return source.Read(result, query.Page);
                    }
                    finally { runningCatalogues.TryRemove(key.Package, out _); }
                });
            yield return plan.Option with { Plan = plan, MaxPage = pages, CatalogueGrant = Fingerprint("browse", state.Review.Token) };
        }
    }
}

internal sealed partial class InstalledSourceWorker
{
    internal async Task<string> InvokeCatalogue(ReviewedCatalogue profile, DiscoverySource key,
        CatalogueProjection? projection, DiscoveryQuery? query, CancellationToken token)
    {
        if (!SupportedUser() || profile.Package != key.Package || profile.Signer != key.Signer ||
            profile.Sha != key.PackageSha256 || profile.Size is < 1 or > 512 * 1024 ||
            !await Active.WaitAsync(0, token)) throw new InvalidOperationException();
        try
        {
            using var input = await VerifiedInput(key, profile.Size,
                profile.Code.ToString(System.Globalization.CultureInfo.InvariantCulture), profile.Version, token);
            DiscoveryReplySlot? reply = null;
            string expected = "";
            if (projection == null && query == null) input.Write(new byte[9]);
            else if (projection?.Source.Id == key.SourceId && query != null)
            {
                var route = profile.Route(query.Mode);
                var batch = profile.Batch;
                var target = projection.Write(input, query, route, batch != null);
                if (batch != null)
                {
                    if (profile.Popular != null || query.Mode != DiscoveryMode.Popular || query.Page != 1)
                        throw new InvalidDataException();
                    await batch.Append(input, transport, token);
                    _ = artifact(key);
                    expected = "\u0001\u0002\u0003\u0004"[..batch.Count];
                }
                if (target != null)
                {
                    reply = new DiscoveryReplySlot(key, target, async ct =>
                    {
                        _ = artifact(key);
                        using var body = new MemoryStream();
                        await transport.FetchAsync(target, body, 8192, TimeSpan.FromSeconds(5), ct,
                            requiredMediaType: "text/plain");
                        ct.ThrowIfCancellationRequested();
                        _ = artifact(key);
                        if (body.Length is < 1 or > 8192) throw new InvalidDataException();
                        var packet = new byte[4 + body.Length];
                        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(packet, (int)body.Length);
                        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(packet.AsSpan(4));
                        return packet;
                    });
                }
            }
            else throw new InvalidDataException();
            input.Position = 0;
            var result = await LaunchWorker(input, token, ["FactoryCatalogue"], reply, profile.Locale);
            if (reply != null) expected = "\u0001";
            if (!result.StartsWith(expected, StringComparison.Ordinal)) throw new InvalidDataException();
            result = result[expected.Length..];
            token.ThrowIfCancellationRequested();
            _ = artifact(key);
            return result;
        }
        finally { Active.Release(); }
    }
}
