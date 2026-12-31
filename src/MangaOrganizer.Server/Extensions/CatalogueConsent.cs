using System.Collections.Concurrent;

namespace MangaOrganizer.Server;

internal sealed record CatalogueReview(string Token, bool Active);
internal sealed record CatalogueDecision(string PackageName, string Token, string Action);

// Registered by the trusted host only. No repository or user input selects the command.
internal sealed record ReviewedCatalogue(string Package, string Signer, string Sha, int Size,
    int Code, string Version, string Library, string Policy, DiscoveryCapabilities Modes, CatalogueRoute? Popular = null);

// One fixed path, no credentials, dynamic hosts, headers or extension-supplied query strings.
internal sealed record CatalogueRoute(string Host, string Path)
{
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
    private readonly Dictionary<string, ReviewedCatalogue> reviewedCatalogues = new(StringComparer.Ordinal);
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
        if (catalogueOwner == Guid.Empty || !reviewedCatalogues.TryGetValue(installed.PackageName, out var profile) ||
            installed.Signer != profile.Signer || installed.Sha256 != profile.Sha ||
            installed.VersionCode != profile.Code || installed.VersionName != profile.Version ||
            installed.LibraryVersion != profile.Library) return null;
        var binding = Fingerprint("offline-discovery-v1", catalogueOwner.ToString("D"), profile.Policy, profile.Popular?.Target(1).AbsoluteUri ?? "offline",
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
        if (!saved || reader.IsDBNull(1)) return new(profile, binding, new(token, false), []);
        var sources = CatalogueProjection.Parse(reader.GetString(1));
        CheckSources(installed, sources);
        return new(profile, binding, new(token, true), sources);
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
            var plan = source.Bind(key, state.Profile.Modes, 2,
                state.Profile.Popular is { } route
                    ? $"Allow isolated browsing for {source.Source.Name} ({source.Source.Language}). Popular permits one GET https://{route.Host}{route.Path} per page (page 1 or 2, 8 KiB)."
                    : $"Allow isolated offline browsing for {source.Source.Name} ({source.Source.Language}). No network.",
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
            yield return plan.Option with { Plan = plan, MaxPage = plan.MaxPage, CatalogueGrant = Fingerprint("browse", state.Review.Token) };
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
            if (projection == null && query == null) input.Write(new byte[9]);
            else if (projection?.Source.Id == key.SourceId && query != null)
            {
                var target = query.Mode == DiscoveryMode.Popular ? profile.Popular?.Target(query.Page) : null;
                projection.Write(input, query, target != null);
                if (target != null)
                {
                    var url = System.Text.Encoding.ASCII.GetBytes(target.AbsoluteUri);
                    input.WriteByte((byte)(url.Length >> 8));
                    input.WriteByte((byte)url.Length);
                    input.Write(url);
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
            var result = await LaunchWorker(input, token, ["FactoryCatalogue"], reply);
            if (reply != null)
                result = result.StartsWith('\u0001') ? result[1..] : throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            _ = artifact(key);
            return result;
        }
        finally { Active.Release(); }
    }
}
