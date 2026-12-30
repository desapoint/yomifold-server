using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MangaOrganizer.Server;

internal sealed record EpisodeRequest(Guid Session, string Action, string? Folder = null, string? Expected = null);
internal sealed record EpisodeFolder(string Key, string Path);
internal sealed record EpisodeReview(string ReleaseId, string FileName, bool Saved, EpisodeFolder[] Folders,
    string? Decision, string? ApprovedFolder);

internal sealed partial class NativeExtensionStore
{
    private static string Fingerprint(params string[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));

    internal static SourceRelease EpisodeRelease(ExtensionSelection hit, string path, string title, byte[][] images)
    {
        DirectReading.CheckPath(hit.RemoteId, path);
        if (!InstalledSourceWorker.Qualified(hit.Source) || images.Length is < 1 or > ReviewedPageTransfer.MaxPages)
            throw ReviewChanged();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var image in images) hash.AppendData(SHA256.HashData(image));
        var layout = Convert.ToHexStringLower(hash.GetHashAndReset());
        var id = Convert.FromHexString(Fingerprint("episode-v1", hit.Source.Package, hit.Source.Signer,
            hit.Source.SourceId, hit.Source.PackageSha256, hit.RemoteId, path, layout));
        id[6] = (byte)((id[6] & 15) | 0x80);
        id[8] = (byte)((id[8] & 63) | 0x80);
        return new(new Guid(id.AsSpan(0, 16), bigEndian: true).ToString("D"), 1, null, null,
            hit.RemoteId, title, images.Length) { EpisodePath = path, LayoutDigest = layout };
    }

    private static bool AvailableFolder(string folder, string filename)
    {
        try
        {
            if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder) ||
                Path.GetFullPath(folder) != folder || folder.Any(char.IsControl)) return false;
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
                UpgradeBackup.RequireOrdinaryPath(dir.FullName);
            var target = Path.Combine(folder, filename);
            UpgradeBackup.RequireOrdinaryPath(target);
            return !File.Exists(target) && !Directory.Exists(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return false; }
    }

    internal Task<EpisodeReview> EpisodeAsync(EpisodeRequest request, Guid owner, CancellationToken token) =>
        MutateAsync(() =>
        {
            if (directPages.Get(request.Session) is not OpenPages { Link: { } link } open ||
                link.Series != open.Hit || owner == Guid.Empty) throw ReviewChanged();
            var hit = open.Hit;
            var source = hit.Source;
            CheckDirect(source);
            RequireReadingLink(link);
            var release = EpisodeRelease(hit, open.Episode.Path, open.Episode.Title, open.Images);
            string name = "episode-" + release.Id + ".cbz";
            var json = JsonSerializer.Serialize(release);
            token.ThrowIfCancellationRequested();
            using var db = Open();
            // Never hold a SQLite write lock while inspecting mounted folders.
            const string roots = """
                SELECT f.root_id,f.path FROM library_folder f JOIN library_root r ON r.id=f.root_id
                WHERE f.kind='import' AND f.managed=1 AND r.state NOT IN ('unavailable','queued','scanning','paused')
                ORDER BY f.path LIMIT 64
                """;
            var folders = new List<(string Id,string Path)>();
            using (var read = Command(db, null, roots))
            using (var rows = read.ExecuteReader())
                while (rows.Read()) folders.Add((rows.GetString(0), rows.GetString(1)));
            var choices = new Dictionary<string,(string Id,string Path)>();
            foreach (var folder in folders)
            {
                token.ThrowIfCancellationRequested();
                if (AvailableFolder(folder.Path, name) && RegularFile.DirectoryIdentity(folder.Path) is { } identity)
                    choices.Add(Fingerprint(folder.Id, folder.Path, identity), folder);
            }
            using var tx = db.BeginTransaction();
            using var cmd = Command(db, tx, """
                SELECT s.releases, s.package_sha256 FROM extension_work_link l
                LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
                LEFT JOIN extension_chapter_snapshot s USING(package_name,source_id,remote_id)
                WHERE l.package_name=$pkg AND l.source_id=$src AND l.remote_id=$lang
                  AND l.signer=$signer AND l.package_sha256=$apk AND coalesce(r.work_id,l.work_id)=$work
                """, ("$pkg",source.Package), ("$src",source.SourceId), ("$lang",hit.RemoteId),
                ("$signer",source.Signer), ("$apk",source.PackageSha256), ("$work",link.WorkId));
            List<SourceRelease> releases = [];
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read()) throw ReviewChanged();
                if (!row.IsDBNull(0))
                {
                    if (row.GetString(1) != source.PackageSha256) throw ReviewChanged();
                    releases = JsonSerializer.Deserialize<List<SourceRelease>>(row.GetString(0)) ?? throw ReviewChanged();
                }
            }
            var previous = releases.SingleOrDefault(item => item.EpisodePath == release.EpisodePath);
            bool saved = previous == release;
            cmd.Parameters.AddWithValue("$id", release.Id);
            cmd.Parameters.AddWithValue("$owner", owner);
            cmd.Parameters.AddWithValue("$json", json);
            cmd.Parameters.AddWithValue("$now", Now());
            const string scope = "package_name=$pkg AND source_id=$src AND remote_id=$lang";
            if (request.Action == "save" && !saved)
            {
                if (previous != null)
                {
                    releases.Remove(previous);
                    cmd.Parameters.AddWithValue("$old", previous.Id);
                    foreach (string table in new[] { "extension_episode_destination", "extension_chapter_match" })
                    {
                        cmd.CommandText = $"DELETE FROM {table} WHERE {scope} AND release_id=$old";
                        cmd.ExecuteNonQuery();
                    }
                }
                if (releases.Count >= 100 || releases.Any(item => item.Id == release.Id)) throw ReviewChanged();
                releases.Add(release);
                cmd.CommandText = """
                    INSERT INTO extension_chapter_snapshot
                        (package_name,source_id,remote_id,package_sha256,refreshed_at,partial,releases)
                    VALUES ($pkg,$src,$lang,$apk,$now,1,$list)
                    ON CONFLICT(package_name,source_id,remote_id) DO UPDATE SET
                        refreshed_at=excluded.refreshed_at,partial=1,releases=excluded.releases
                    """;
                cmd.Parameters.AddWithValue("$list", JsonSerializer.Serialize(releases));
                cmd.ExecuteNonQuery();
                saved = true;
            }
            string? decision = null, approved = null;
            const string key = scope + " AND release_id=$id AND owner_id=$owner";
            cmd.CommandText = "SELECT decision_id,path_digest FROM extension_episode_destination WHERE " + key +
                " AND work_id=$work AND signer=$signer AND package_sha256=$apk AND release_json=$json";
            using (var row = cmd.ExecuteReader())
                if (row.Read()) { decision = row.GetString(0); approved = row.GetString(1); }

            if (request.Action is "approve" or "revoke")
            {
                if (!saved || decision != request.Expected) throw ReviewChanged();
                if (request.Action == "revoke")
                {
                    if (decision == null) throw ReviewChanged();
                    cmd.CommandText = "DELETE FROM extension_episode_destination WHERE " + key;
                    cmd.ExecuteNonQuery();
                    decision = approved = null;
                }
                else
                {
                    if (request.Folder == null || !choices.TryGetValue(request.Folder, out var choice))
                        throw ReviewChanged();
                    using (var check = Command(db, tx, "SELECT 1 FROM (" + roots + ") WHERE root_id=$root AND path=$folder",
                        ("$root", choice.Id), ("$folder", choice.Path)))
                        if (check.ExecuteScalar() == null) throw ReviewChanged();
                    if (approved != request.Folder)
                    {
                        decision = Guid.NewGuid().ToString("D");
                        approved = request.Folder;
                        cmd.CommandText = """
                            INSERT INTO extension_episode_destination
                                (package_name,source_id,remote_id,release_id,owner_id,work_id,signer,package_sha256,
                                 release_json,root_id,path_digest,decision_id,approved_at)
                            VALUES ($pkg,$src,$lang,$id,$owner,$work,$signer,$apk,$json,$root,$path,$decision,$now)
                            ON CONFLICT(package_name,source_id,remote_id,release_id,owner_id) DO UPDATE SET
                                work_id=$work,signer=$signer,package_sha256=$apk,release_json=$json,
                                root_id=$root,path_digest=$path,decision_id=$decision,approved_at=$now
                            """;
                        cmd.Parameters.AddWithValue("$root", choice.Id);
                        cmd.Parameters.AddWithValue("$path", approved);
                        cmd.Parameters.AddWithValue("$decision", decision);
                        cmd.ExecuteNonQuery();
                    }
                }
            }
            else if (request.Action is not ("inspect" or "save")) throw ReviewChanged();
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(directPages.Get(request.Session), open)) throw ReviewChanged();
            tx.Commit();
            return Task.FromResult(new EpisodeReview(release.Id, name, saved,
                choices.Select(c => new EpisodeFolder(c.Key, c.Value.Path)).ToArray(), decision,
                approved != null && choices.ContainsKey(approved) ? approved : null));
        }, token);
}
