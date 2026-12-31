using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed record NativeRepository(string Id, string Url, string Name, string Signer, string RefreshedAt, string Status);
internal sealed record NativeStoredExtension(string RepositoryId, string RepositoryUrl, string PackageName, string Name,
    long VersionCode, string VersionName, string LibraryVersion, string Signer, string Sha256, IReadOnlyList<NativeExtensionSource> Sources,
    string InstalledAt, string State, bool HasIcon = false, CatalogueReview? Catalogue = null);
internal sealed record NativeCatalogItem(string RepositoryId, string PackageName, string Name, long VersionCode,
    string VersionName, string LibraryVersion, string Signer, IReadOnlyList<string> Languages, IReadOnlyList<NativeExtensionSource> Sources,
    bool Installed, bool UpdateAvailable, bool Compatible, bool CatalogOnly, bool HasIcon);
internal sealed record NativeRepositorySnapshot(bool Enabled, bool VerificationAvailable, bool RuntimeAvailable, string Status,
    IReadOnlyList<NativeRepository> Repositories, IReadOnlyList<NativeCatalogItem> Catalog, IReadOnlyList<NativeStoredExtension> Installed,
    int CatalogTotal, bool CatalogTruncated, IReadOnlyList<string> CatalogLanguages, bool LockedOff = false, IReadOnlyList<BrowseOption>? BrowseSources = null);

internal sealed partial class NativeExtensionStore(string dataDirectory, IConfiguration config, IWebHostEnvironment environment,
    ApprovedDiscovery? discovery = null, Guid catalogueOwner = default) : IDisposable
{
    private readonly NativeExtensionIcons icons = new();
    public void Dispose() { icons.Dispose(); selections.Dispose(); directPages.Dispose(); directSlot.Dispose(); mutation.Dispose(); }

    private readonly NativeExtensionTransport transport = new(config, environment);
    private readonly NativeExtensionVerifier verifier = new(config);
    private readonly SemaphoreSlim mutation = new(1, 1);
    private readonly string artifacts = Path.Combine(dataDirectory, "native-extension-artifacts");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string Stored = "verified-stored-runtime-unavailable";
    private const int CatalogLimit = 1000;
    private readonly string? configured = config["YOMIFOLD_NATIVE_REPOSITORIES_ENABLED"];
    private bool LockedOff => configured is not (null or "" or "1");
    private bool Enabled
    {
        get
        {
            if (LockedOff) return false;
            using var db = Open();
            using var command = Command(db, null, "SELECT enabled FROM native_extension_settings WHERE singleton=1");
            return command.ExecuteScalar() is long value ? value == 1 : configured == "1";
        }
    }

    internal async Task SetEnabledAsync(bool enabled, CancellationToken token)
    {
        if (LockedOff) throw new NativeExtensionFailure(403, "Repository manager disabled by server configuration.");
        if (!await mutation.WaitAsync(0, token)) throw new NativeExtensionFailure(409, "Another extension repository operation is running.");
        try
        {
            using var db = Open();
            searchApprovals.Clear();
            selections.Clear();
            directPages.Clear();
            using var tx = db.BeginTransaction();
            Execute(db, tx, """
                INSERT INTO native_extension_settings(singleton,enabled) VALUES(1,$enabled)
                ON CONFLICT(singleton) DO UPDATE SET enabled=excluded.enabled
                """, ("$enabled", enabled ? 1 : 0));
            if (!enabled)
                Execute(db, tx, "UPDATE extension_catalogue_consent SET schema_text=NULL,decision=lower(hex(randomblob(16)))");
            tx.Commit();
            if (!enabled) StopCatalogues();
        }
        finally { mutation.Release(); }
    }

    private SqliteConnection Open()
    {
        var connection = ServerStore.CreateConnection(dataDirectory);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
        return connection;
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? transaction, string sql, params (string, object)[] args)
    {
        var command = db.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (key, value) in args) command.Parameters.AddWithValue(key, value);
        return command;
    }
    private static void Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object)[] args)
    {
        using var command = Command(db, tx, sql, args); command.ExecuteNonQuery();
    }
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static string Serialize(IReadOnlyList<NativeExtensionSource> sources) => JsonSerializer.Serialize(sources, JsonOptions);
    private static IReadOnlyList<NativeExtensionSource> Deserialize(string json) =>
        JsonSerializer.Deserialize<List<NativeExtensionSource>>(json, JsonOptions) ?? [];
    private static NativeRepository ReadRepository(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5));
    private static NativeStoredExtension ReadStored(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5),
            reader.GetString(6), reader.GetString(7), reader.GetString(8), Deserialize(reader.GetString(9)), reader.GetString(10), reader.GetString(11));
    private static NativeExtensionEntry ReadEntry(SqliteDataReader reader, int offset = 0) =>
        new(reader.GetString(offset), reader.GetString(offset + 1), reader.GetInt64(offset + 2), reader.GetString(offset + 3),
            reader.GetString(offset + 4), reader.GetString(offset + 5), Deserialize(reader.GetString(offset + 6)),
            reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7));
    private const string StoredFields = "repository_id,repository_url,package_name,name,version_code,version_name,library_version,signer,sha256,sources_json,installed_at,state";
    private const string CatalogFields = "package_name,name,version_code,version_name,library_version,apk_url,sources_json,icon_url";
    private const string RepositoryFields = "id,url,name,signer,refreshed_at,status";

    internal async Task<byte[]?> IconAsync(string id, string package, CancellationToken token)
    {
        if (!Enabled || !NativeExtensionCatalog.IsPackage(package)) return null;
        Uri? icon;
        using (var db = Open())
        using (var command = Command(db, null, """
            SELECT r.url,c.icon_url FROM native_extension_catalog c
            JOIN native_extension_repository r ON r.id=c.repository_id
            WHERE c.repository_id=$id AND c.package_name=$pkg AND c.icon_url IS NOT NULL
            """, ("$id", id), ("$pkg", package)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            icon = NativeExtensionIcons.Allowed(new Uri(reader.GetString(0)), reader.GetString(1));
        }
        return icon == null ? null : await icons.GetAsync(transport, icon, token);
    }

    internal object BrowseSources()
    {
        var enabled = Enabled;
        using var db = Open();
        var packages = enabled ? InstalledPackages(db) : [];
        var options = packages.SelectMany(Options).ToArray();
#if !STOCK_BROWSE_QUALIFICATION
        var candidates = options.Where(o => o.OwnerSearch).ToArray();
        options = options.Where(o => !o.OwnerSearch).ToArray();
#else
        BrowseOption[] candidates = [];
#endif
        return new { enabled, builtIn = discovery?.BuiltIn == true, installed = packages.Count,
            sources = options, candidates };
    }

    private List<NativeStoredExtension> InstalledPackages(SqliteConnection db)
    {
        List<NativeStoredExtension> installed = [];
        using (var command = Command(db, null, $"""
            SELECT {StoredFields}, EXISTS(SELECT 1 FROM native_extension_catalog c
                WHERE c.repository_id=i.repository_id AND c.package_name=i.package_name AND c.icon_url IS NOT NULL)
            FROM native_extension_installed i ORDER BY name,package_name
            """))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var entry = ReadStored(reader) with { HasIcon = reader.GetBoolean(12) };
                var path = ArtifactPath(entry.Sha256);
                try { UpgradeBackup.RequireOrdinaryPath(artifacts); UpgradeBackup.RequireOrdinaryPath(path); if (!File.Exists(path)) entry = entry with { State = "stored-artifact-missing" }; }
                catch (IOException) { entry = entry with { State = "stored-artifact-missing" }; }
                catch (InvalidOperationException) { entry = entry with { State = "stored-artifact-missing" }; }
                installed.Add(entry);
            }
        return installed;
    }

    internal NativeRepositorySnapshot Snapshot(string? query, string? language, bool? installedFilter)
    {
        if (!Enabled) return new(false, false, false, "Native extension repositories are experimental and disabled.", [], [], [], 0, false, [], LockedOff);
        if (query?.Length > 256 || language?.Length > 24) throw new NativeExtensionFailure(400, "Search filter is too long.");
        query = query?.Trim(); language = language?.Trim();
        using var db = Open();
        List<NativeRepository> repositories = [];
        using (var command = Command(db, null, $"SELECT {RepositoryFields} FROM native_extension_repository ORDER BY name,id"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) repositories.Add(ReadRepository(reader));
        var installed = InstalledPackages(db).Select(p => p with { Catalogue = CatalogueState(p)?.Review }).ToList();
        var byPackage = installed.ToDictionary(i => i.PackageName, StringComparer.Ordinal);
        var signerByRepo = repositories.ToDictionary(r => r.Id, r => r.Signer, StringComparer.Ordinal);
        var catalog = new List<NativeCatalogItem>();
        var total = 0;
        var catalogLanguages = new HashSet<string>(StringComparer.Ordinal);
        using (var command = Command(db, null, $"SELECT repository_id,{CatalogFields} FROM native_extension_catalog ORDER BY name,package_name,repository_id"))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var id = reader.GetString(0); var entry = ReadEntry(reader, 1);
                if (!signerByRepo.TryGetValue(id, out var signer)) continue;
                var languages = entry.Sources.Select(s => s.Language).Distinct(StringComparer.Ordinal).Order().ToArray();
                catalogLanguages.UnionWith(languages);
                if (!string.IsNullOrEmpty(language) && language != "all" && !languages.Contains(language, StringComparer.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(query) && !entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !entry.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !entry.Sources.Any(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase))) continue;
                var has = byPackage.TryGetValue(entry.PackageName, out var prior);
                var same = has && prior!.RepositoryId == id && prior.Signer == signer;
                if (installedFilter is bool filter && filter != same) continue;
                total++;
                if (catalog.Count >= CatalogLimit) continue;
                catalog.Add(new(id, entry.PackageName, entry.Name, entry.VersionCode, entry.VersionName, entry.LibraryVersion,
                    signer, languages, entry.Sources, same, same && entry.VersionCode > prior!.VersionCode, entry.Compatible && (!has || same), entry.ApkUrl.Length == 0, entry.IconUrl != null));
            }
        var options = installed.SelectMany(Options).ToArray();
        bool isolated = options.Any(o => o.Isolated);
        return new(true, verifier.Available, isolated || (options.Length != 0 && discovery?.BuiltIn != true), options.Any(o => o.OwnerSearch)
            ? "Native MangaDex title search requires approval in Browse. Search results are read-only."
            : options.Any(o => o.CatalogueGrant != null)
            ? "Approved offline sources are available in Browse."
            : isolated
            ? "Pepper&Carrot 1.6.2 supports isolated Popular browsing in English and French. Approve each session in Browse."
            : options.Length != 0
            ? discovery?.BuiltIn == true
                ? "MangaDex metadata browsing is available through Yomifold. APK execution remains disabled."
                : "Browsing is available for individually approved sources only."
            : verifier.Available
            ? "Experimental repositories and verified APK storage only. Source identities are declared by the repository; execution is unavailable."
            : "Experimental repository browsing only. Signed APK verifier is unavailable; install and update are disabled. Execution is unavailable.",
            repositories, catalog, installed, total, total > catalog.Count, catalogLanguages.Order().ToArray(), BrowseSources: options);
    }

    private void RequireEnabled()
    {
        if (!Enabled) throw new NativeExtensionFailure(403, "Native extension repositories are disabled.");
    }
    private async Task<T> MutateAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        if (!await mutation.WaitAsync(0, token)) throw new NativeExtensionFailure(409, "Another extension repository operation is running.");
        try { RequireEnabled(); return await action(); }
        finally { mutation.Release(); }
    }
    private NativeRepository? FindRepository(SqliteConnection db, string id)
    {
        using var command = Command(db, null, $"SELECT {RepositoryFields} FROM native_extension_repository WHERE id=$id", ("$id", id));
        using var reader = command.ExecuteReader(); return reader.Read() ? ReadRepository(reader) : null;
    }
    private static void WriteCatalog(SqliteConnection db, SqliteTransaction tx, string id, NativeExtensionInventory inventory)
    {
        Execute(db, tx, "DELETE FROM native_extension_catalog WHERE repository_id=$id", ("$id", id));
        using var command = Command(db, tx, """
            INSERT INTO native_extension_catalog(repository_id,package_name,name,version_code,version_name,library_version,apk_url,sources_json,icon_url)
            VALUES($id,$pkg,$name,$code,$version,$lib,$url,$sources,$icon)
            """, ("$id", id), ("$pkg", ""), ("$name", ""), ("$code", 0L), ("$version", ""), ("$lib", ""), ("$url", ""), ("$sources", ""), ("$icon", DBNull.Value));
        foreach (var item in inventory.Entries)
        {
            command.Parameters["$pkg"].Value = item.PackageName; command.Parameters["$name"].Value = item.Name;
            command.Parameters["$code"].Value = item.VersionCode; command.Parameters["$version"].Value = item.VersionName;
            command.Parameters["$lib"].Value = item.LibraryVersion; command.Parameters["$url"].Value = item.ApkUrl;
            command.Parameters["$sources"].Value = Serialize(item.Sources);
            command.Parameters["$icon"].Value = (object?)item.IconUrl ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
    }
    internal Task<NativeExtensionInventory> InspectAsync(string? url, CancellationToken token) =>
        MutateAsync(() => new NativeExtensionCatalog(transport).ReadAsync(url, token), token);
    internal Task<NativeRepository> AddAsync(string? url, string? expectedSigner, CancellationToken token) => MutateAsync(async () =>
    {
        var signer = NativeExtensionCatalog.RequireSigner(expectedSigner);
        var inventory = await new NativeExtensionCatalog(transport).ReadAsync(url, token);
        if (inventory.Signer != signer) throw new NativeExtensionFailure(409, "Repository signer changed. Inspect and explicitly confirm again.");
        using var db = Open();
        using (var count = Command(db, null, "SELECT COUNT(*) FROM native_extension_repository"))
            if (Convert.ToInt64(count.ExecuteScalar()) >= 10) throw new NativeExtensionFailure(409, "Repository limit reached.");
        using (var existing = Command(db, null, "SELECT id FROM native_extension_repository WHERE url=$url", ("$url", inventory.Url)))
            if (existing.ExecuteScalar() is not null) throw new NativeExtensionFailure(409, "Repository is already added.");
        string? previousId = null;
        using (var history = Command(db, null, """
            SELECT repository_id,signer FROM native_extension_history WHERE repository_url=$url ORDER BY id DESC LIMIT 1
            """, ("$url", inventory.Url)))
        using (var reader = history.ExecuteReader())
            if (reader.Read())
            {
                if (reader.GetString(1) != signer) throw new NativeExtensionFailure(409, "Repository signer differs from retained installation history.");
                previousId = reader.GetString(0);
            }
        var repo = new NativeRepository(previousId ?? Guid.NewGuid().ToString("D"), inventory.Url, inventory.Name, signer, Now(), "ready");
        using var tx = db.BeginTransaction();
        Execute(db, tx, "INSERT INTO native_extension_repository(id,url,name,signer,refreshed_at,status) VALUES($id,$url,$name,$signer,$at,$status)",
            ("$id", repo.Id), ("$url", repo.Url), ("$name", repo.Name), ("$signer", repo.Signer), ("$at", repo.RefreshedAt), ("$status", repo.Status));
        WriteCatalog(db, tx, repo.Id, inventory); tx.Commit(); return repo;
    }, token);
    internal Task<NativeRepository> RefreshAsync(string id, CancellationToken token) => MutateAsync(async () =>
    {
        NativeRepository current;
        using (var db = Open()) current = FindRepository(db, id) ?? throw new NativeExtensionFailure(404, "Repository not found.");
        try
        {
            var inventory = await new NativeExtensionCatalog(transport).ReadAsync(current.Url, token);
            if (inventory.Url != current.Url || inventory.Signer != current.Signer)
                throw new NativeExtensionFailure(409, "Repository origin or signer changed. The previously trusted catalog was retained.");
            using var db = Open(); using var tx = db.BeginTransaction();
            var next = current with { Name = inventory.Name, RefreshedAt = Now(), Status = "ready" };
            Execute(db, tx, "UPDATE native_extension_repository SET name=$name,refreshed_at=$at,status=$status WHERE id=$id",
                ("$name", next.Name), ("$at", next.RefreshedAt), ("$status", next.Status), ("$id", id));
            WriteCatalog(db, tx, id, inventory); tx.Commit(); return next;
        }
        catch (NativeExtensionFailure)
        {
            using var db = Open();
            Execute(db, null, "UPDATE native_extension_repository SET status='stale' WHERE id=$id", ("$id", id));
            throw;
        }
    }, token);
    internal Task<bool> RemoveAsync(string id, CancellationToken token) => MutateAsync(() =>
    {
        using var db = Open();
        if (FindRepository(db, id) is null) throw new NativeExtensionFailure(404, "Repository not found.");
        using var tx = db.BeginTransaction();
        Execute(db, tx, "DELETE FROM native_extension_catalog WHERE repository_id=$id", ("$id", id));
        Execute(db, tx, "DELETE FROM native_extension_repository WHERE id=$id", ("$id", id));
        tx.Commit(); return Task.FromResult(true);
    }, token);

    private string ArtifactPath(string sha256)
    {
        if (!NativeExtensionCatalog.TrySigner(sha256, out var digest) || digest != sha256)
            throw new InvalidOperationException("Invalid stored artifact hash.");
        return Path.Combine(artifacts, digest + ".apk");
    }
    private void PrepareArtifactDirectory()
    {
        UpgradeBackup.RequireOrdinaryPath(artifacts);
        Directory.CreateDirectory(artifacts);
        UpgradeBackup.RequireOrdinaryPath(artifacts);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(artifacts, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    private static NativeStoredExtension? FindInstalled(SqliteConnection db, string package)
    {
        using var cmd = Command(db, null, $"SELECT {StoredFields} FROM native_extension_installed WHERE package_name=$pkg", ("$pkg", package));
        using var reader = cmd.ExecuteReader(); return reader.Read() ? ReadStored(reader) : null;
    }
    private static void History(SqliteConnection db, SqliteTransaction tx, NativeStoredExtension entry, string action)
    {
        Execute(db, tx, """
            INSERT INTO native_extension_history(package_name,repository_id,repository_url,signer,version_code,version_name,sha256,sources_json,event,occurred_at)
            VALUES($pkg,$repo,$url,$signer,$code,$version,$sha,$sources,$event,$at)
            """, ("$pkg", entry.PackageName), ("$repo", entry.RepositoryId), ("$url", entry.RepositoryUrl), ("$signer", entry.Signer),
            ("$code", entry.VersionCode), ("$version", entry.VersionName), ("$sha", entry.Sha256), ("$sources", Serialize(entry.Sources)),
            ("$event", action), ("$at", Now()));
    }
    private void DeleteUnusedArtifact(string sha)
    {
        try
        {
            using var db = Open();
            using var cmd = Command(db, null, "SELECT 1 FROM native_extension_installed WHERE sha256=$sha LIMIT 1", ("$sha", sha));
            if (cmd.ExecuteScalar() is not null) return;
            UpgradeBackup.RequireOrdinaryPath(artifacts);
            var path = ArtifactPath(sha); UpgradeBackup.RequireOrdinaryPath(path); File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (InvalidOperationException) { }
    }
    internal Task<NativeStoredExtension> InstallAsync(string id, string? package, long versionCode, string? expectedSigner, CancellationToken token) =>
        MutateAsync(async () =>
        {
            if (!verifier.Available) throw new NativeExtensionFailure(409, "Signed APK verifier unavailable.");
            if (package is null || !NativeExtensionCatalog.IsPackage(package)) throw new NativeExtensionFailure(400, "Invalid extension package.");
            var signer = NativeExtensionCatalog.RequireSigner(expectedSigner);
            NativeRepository repo; NativeExtensionEntry entry; NativeStoredExtension? prior;
            long historicalVersion = 0; string? historicalHash = null;
            using (var db = Open())
            {
                repo = FindRepository(db, id) ?? throw new NativeExtensionFailure(404, "Repository not found.");
                if (repo.Signer != signer || repo.Status != "ready")
                    throw new NativeExtensionFailure(409, "Repository trust or freshness changed. Refresh and review before installing.");
                using (var cmd = Command(db, null, $"SELECT {CatalogFields} FROM native_extension_catalog WHERE repository_id=$id AND package_name=$pkg",
                    ("$id", id), ("$pkg", package)))
                using (var reader = cmd.ExecuteReader())
                    entry = reader.Read() ? ReadEntry(reader) : throw new NativeExtensionFailure(404, "Extension not found.");
                if (!entry.Compatible || entry.VersionCode != versionCode) throw new NativeExtensionFailure(409, "Extension version changed or is incompatible.");
                prior = FindInstalled(db, package);
                if (prior is not null && (prior.RepositoryId != id || prior.RepositoryUrl != repo.Url || prior.Signer != signer || prior.VersionCode >= versionCode))
                    throw new NativeExtensionFailure(409, "Origin substitution, duplicate install, or downgrade rejected.");
                using (var cmd = Command(db, null, """
                    SELECT repository_url,signer,version_code,sha256 FROM native_extension_history WHERE package_name=$pkg ORDER BY version_code DESC,id DESC LIMIT 1
                    """, ("$pkg", package)))
                using (var reader = cmd.ExecuteReader())
                    if (reader.Read())
                    {
                        if (reader.GetString(0) != repo.Url || reader.GetString(1) != signer)
                            throw new NativeExtensionFailure(409, "Package trust differs from retained installation history.");
                        historicalVersion = reader.GetInt64(2); historicalHash = reader.GetString(3);
                        if (historicalVersion > versionCode) throw new NativeExtensionFailure(409, "Downgrade rejected.");
                    }
                var claimed = entry.Sources.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                using (var cmd = Command(db, null, "SELECT sources_json FROM native_extension_installed WHERE package_name<>$pkg", ("$pkg", package)))
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                        if (Deserialize(reader.GetString(0)).Any(s => claimed.Contains(s.Id)))
                            throw new NativeExtensionFailure(409, "Declared source identity conflicts with another installed package.");
                using var count = Command(db, null, "SELECT COUNT(*) FROM native_extension_installed");
                if (prior is null && Convert.ToInt64(count.ExecuteScalar()) >= 100) throw new NativeExtensionFailure(409, "Installed package limit reached.");
            }
            PrepareArtifactDirectory();
            if (Directory.EnumerateFiles(artifacts, "*.apk").Sum(p => new FileInfo(p).Length) > 2L * 1024 * 1024 * 1024 - 50L * 1024 * 1024)
                throw new NativeExtensionFailure(409, "Extension artifact storage limit reached.");
            var temporary = Path.Combine(artifacts, "." + Guid.NewGuid().ToString("N") + ".part");
            string? newHash = null; var committed = false;
            try
            {
                var apk = NativeExtensionTransport.ParseUrl(entry.ApkUrl);
                await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    await transport.FetchAsync(apk, file, 50L * 1024 * 1024, TimeSpan.FromSeconds(60), token, new Uri(repo.Url));
                    file.Flush(flushToDisk: true);
                }
                newHash = await verifier.VerifyAsync(temporary, entry, signer, token);
                if (historicalVersion == versionCode && historicalHash != newHash)
                    throw new NativeExtensionFailure(409, "Different APK bytes for a previously verified version.");
                var destination = ArtifactPath(newHash); UpgradeBackup.RequireOrdinaryPath(destination);
                if (File.Exists(destination))
                {
                    await using var stored = File.OpenRead(destination);
                    var existingHash = Convert.ToHexString(await SHA256.HashDataAsync(stored, token)).ToLowerInvariant();
                    if (existingHash != newHash) throw new NativeExtensionFailure(409, "Existing artifact failed integrity verification.");
                    File.Delete(temporary);
                }
                else File.Move(temporary, destination);
                var record = new NativeStoredExtension(id, repo.Url, package, entry.Name, versionCode, entry.VersionName, entry.LibraryVersion,
                    signer, newHash, entry.Sources, Now(), Stored);
                using (var db = Open())
                using (var tx = db.BeginTransaction())
                {
                    Execute(db, tx, """
                        INSERT INTO native_extension_installed(repository_id,repository_url,package_name,name,version_code,version_name,library_version,signer,sha256,sources_json,installed_at,state)
                        VALUES($repo,$url,$pkg,$name,$code,$version,$lib,$signer,$sha,$sources,$at,$state)
                        ON CONFLICT(package_name) DO UPDATE SET repository_id=excluded.repository_id,repository_url=excluded.repository_url,name=excluded.name,
                        version_code=excluded.version_code,version_name=excluded.version_name,library_version=excluded.library_version,signer=excluded.signer,
                        sha256=excluded.sha256,sources_json=excluded.sources_json,installed_at=excluded.installed_at,state=excluded.state
                        """, ("$repo", id), ("$url", repo.Url), ("$pkg", package), ("$name", entry.Name), ("$code", versionCode), ("$version", entry.VersionName),
                        ("$lib", entry.LibraryVersion), ("$signer", signer), ("$sha", newHash), ("$sources", Serialize(entry.Sources)), ("$at", record.InstalledAt), ("$state", Stored));
                    History(db, tx, record, prior is null ? "install" : "update"); tx.Commit();
                }
                committed = true;
                StopCatalogues(package);
                if (record.PackageName == MangaDexDiscovery.Package) searchApprovals.Clear();
                if (prior is not null && prior.Sha256 != newHash) DeleteUnusedArtifact(prior.Sha256);
                return record;
            }
            finally
            {
                File.Delete(temporary);
                if (!committed && newHash is not null) DeleteUnusedArtifact(newHash);
            }
        }, token);
    internal Task<bool> UninstallAsync(string package, CancellationToken token) => MutateAsync(() =>
    {
        if (!NativeExtensionCatalog.IsPackage(package)) throw new NativeExtensionFailure(400, "Invalid extension package.");
        NativeStoredExtension entry;
        using (var db = Open())
        {
            entry = FindInstalled(db, package) ?? throw new NativeExtensionFailure(404, "Extension not installed.");
            using var tx = db.BeginTransaction();
            History(db, tx, entry, "uninstall");
            Execute(db, tx, "DELETE FROM native_extension_installed WHERE package_name=$pkg", ("$pkg", package));
            tx.Commit();
        }
        StopCatalogues(package);
        if (entry.PackageName == InstalledSourceWorker.Profile.Package)
        {
            directPages.Clear();
            selections.Clear();
        }
        if (entry.PackageName == MangaDexDiscovery.Package) searchApprovals.Clear();
        DeleteUnusedArtifact(entry.Sha256); return Task.FromResult(true);
    }, token);
}
