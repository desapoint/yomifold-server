using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record ChapterRefreshRequest(string WorkId, string Package, string SourceId, string RemoteId, bool? SaveSourceCover = null);
internal sealed record ChapterLink(string WorkId, string Package, string SourceId, string RemoteId);
internal sealed record ChapterSnapshot(string? RefreshedAt, bool CurrentPackage, bool CanRefresh, SourceFeed Feed,
    Dictionary<string, string>? DestinationDecisions = null,
    Dictionary<string, string>? TransferReviews = null);
internal sealed record DestinationRevocation(ChapterLink Link, string ReleaseId, string Decision);

internal sealed partial class NativeExtensionStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ChapterLink, byte> refreshing = new();

    private (DiscoverySource? Source, ChapterSnapshot Snapshot) ReadSnapshot(ChapterLink key)
    {
        if (new[] { key.WorkId, key.Package, key.SourceId, key.RemoteId }.Any(string.IsNullOrWhiteSpace))
            throw new NativeExtensionFailure(400, "Choose a saved link.");
        using var db = Open();
        using var cmd = Command(db, null, """
            SELECT l.signer,i.sha256,s.package_sha256,s.refreshed_at,s.partial,s.releases,l.package_sha256
            FROM extension_work_link l
            LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
            LEFT JOIN native_extension_installed i ON i.package_name=l.package_name AND i.signer=l.signer
            LEFT JOIN extension_chapter_snapshot s ON s.package_name=l.package_name AND s.source_id=l.source_id
                AND s.remote_id=l.remote_id
            WHERE l.package_name=$pkg AND l.source_id=$id AND l.remote_id=$remote
                AND COALESCE(r.work_id,l.work_id)=$work
            """, ("$pkg", key.Package), ("$id", key.SourceId), ("$remote", key.RemoteId), ("$work", key.WorkId));
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new NativeExtensionFailure(404, "Saved link changed.");
        DiscoverySource? source = null;
        if (!row.IsDBNull(1) && discovery?.Chapters != null &&
            Guid.TryParseExact(key.RemoteId, "D", out var series) && series != Guid.Empty)
        {
            var candidate = new DiscoverySource(key.Package, row.GetString(0), key.SourceId, row.GetString(1));
            try { source = RequireOption(candidate).Identity; }
            catch (NativeExtensionFailure) { /* Cached metadata stays readable offline. */ }
        }
        bool episode = key.RemoteId is "en" or "fr" && !row.IsDBNull(1) && row.GetString(1) == row.GetString(6);
        if (episode)
        {
            var candidate = new DiscoverySource(key.Package, row.GetString(0), key.SourceId, row.GetString(1));
            if (InstalledSourceWorker.Qualified(candidate))
            {
                try { source = RequireOption(candidate).Identity; }
                catch (NativeExtensionFailure) { /* Read-only cached episodes. */ }
            }
        }
        return (source, row.IsDBNull(3)
            ? new(null, false, source != null && !episode, new([], false))
            : new(row.GetString(3), source?.PackageSha256 == row.GetString(2), source != null && !episode,
                new(JsonSerializer.Deserialize<SourceRelease[]>(row.GetString(5))!, row.GetBoolean(4))));
    }

    private const string DestinationScope = """
        owner_id=$owner AND package_name=$pkg AND source_id=$src AND remote_id=$remote
        AND coalesce((SELECT r.work_id FROM catalog_work_redirect r
                      WHERE r.previous_id=extension_episode_destination.work_id), work_id)=$work
        AND EXISTS (SELECT 1 FROM extension_work_link l
                    LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
                    WHERE l.package_name=$pkg AND l.source_id=$src AND l.remote_id=$remote
                      AND coalesce(r.work_id,l.work_id)=$work)
        """;

    internal ChapterSnapshot Chapters(ChapterLink key, Guid owner = default)
    {
        var snapshot = ReadSnapshot(key).Snapshot;
        if (owner == Guid.Empty || snapshot.Feed.Releases.Length == 0) return snapshot;
        using var db = Open();
        using var cmd = Command(db, null,
            """
            SELECT release_id, decision_id,
                (SELECT ticket FROM extension_transfer_review q
                 WHERE q.decision_id=extension_episode_destination.decision_id AND q.owner_id=$owner)
            FROM extension_episode_destination WHERE
            """ + " " + DestinationScope,
            ("$owner",owner), ("$pkg",key.Package), ("$src",key.SourceId), ("$remote",key.RemoteId), ("$work",key.WorkId));
        using var row = cmd.ExecuteReader();
        var decisions = new Dictionary<string, string>();
        var tickets = new Dictionary<string, string>();
        while (row.Read())
        {
            decisions.Add(row.GetString(0),row.GetString(1));
            if (!row.IsDBNull(2)) tickets.Add(row.GetString(0),row.GetString(2));
        }
        return decisions.Count == 0 ? snapshot : snapshot with
        {
            DestinationDecisions = decisions, TransferReviews = tickets.Count == 0 ? null : tickets
        };
    }

    // One conditional delete. Revocation cannot grant access or publish a file.
    internal void RevokeDestination(DestinationRevocation request, Guid owner)
    {
        if (owner == Guid.Empty || request.Link is not { } key ||
            !Guid.TryParseExact(request.Decision, "D", out _) || !Guid.TryParseExact(request.ReleaseId, "D", out _) ||
            new[] { key.WorkId, key.Package, key.SourceId, key.RemoteId }.Any(string.IsNullOrWhiteSpace))
            throw ReviewChanged();
        using var db = Open();
        using var cmd = Command(db, null,
            "DELETE FROM extension_episode_destination WHERE " + DestinationScope +
            " AND decision_id=$decision AND release_id=$release",
            ("$owner",owner), ("$pkg",key.Package), ("$src",key.SourceId), ("$remote",key.RemoteId),
            ("$work",key.WorkId), ("$decision",request.Decision), ("$release",request.ReleaseId));
        if (cmd.ExecuteNonQuery() != 1) throw ReviewChanged();
    }

    internal async Task<ChapterSnapshot> RefreshChaptersAsync(ChapterLink key, CancellationToken token, SourceCoverRequest? artwork = null)
    {
        var source = ReadSnapshot(key).Source ?? throw new NativeExtensionFailure(409, "Source unavailable.");
        if (InstalledSourceWorker.Qualified(source)) throw ReviewChanged();
        if (!refreshing.TryAdd(key, 0)) throw new NativeExtensionFailure(409, "Already refreshing.");
        try
        {
            RequireOption(source, true);
            SourceFeed feed;
            try { feed = await discovery!.Chapters!.ReadAsync(source, Guid.Parse(key.RemoteId), token); }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is
                InvalidOperationException or IOException or InvalidDataException or JsonException or KeyNotFoundException
                or FormatException or OperationCanceledException or HttpRequestException or NativeExtensionFailure)
            {
                throw new NativeExtensionFailure(502, "Chapter refresh failed. Saved chapters are unchanged.");
            }
            var backfill = await MissingSourceCover(artwork, key, source, token);
            return await MutateAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (ReadSnapshot(key).Source != source) throw new NativeExtensionFailure(409, "Source changed.");
                var option = RequireOption(source, true);
                var at = Now();
                using var db = Open();
                using var cmd = Command(db, null, """
                    INSERT INTO extension_chapter_snapshot
                        (package_name,source_id,remote_id,package_sha256,refreshed_at,partial,releases)
                    SELECT package_name,source_id,remote_id,$hash,$at,$partial,$json FROM extension_work_link l
                    WHERE package_name=$pkg AND source_id=$id AND remote_id=$remote AND signer=$signer
                        AND COALESCE((SELECT work_id FROM catalog_work_redirect WHERE previous_id=l.work_id),l.work_id)=$work
                    ON CONFLICT(package_name,source_id,remote_id) DO UPDATE SET
                        package_sha256=excluded.package_sha256, refreshed_at=excluded.refreshed_at,
                        partial=excluded.partial, releases=excluded.releases
                    """, ("$pkg", key.Package), ("$id", key.SourceId), ("$remote", key.RemoteId),
                    ("$work", key.WorkId), ("$signer", source.Signer), ("$hash", source.PackageSha256),
                    ("$at", at), ("$partial", feed.Partial), ("$json", JsonSerializer.Serialize(feed.Releases)));
                if (cmd.ExecuteNonQuery() != 1) throw new NativeExtensionFailure(409, "Saved link changed.");
                if (backfill != null)
                {
                    using var tx = db.BeginTransaction();
                    if (MissingSourceMetadata(db, tx, key.WorkId) is { } metadata)
                    {
                        SaveSourceCover(tx, metadata, backfill);
                        var origin = ExtensionOrigin(option, new(source, key.RemoteId));
                        Execute(db, tx, """
                            UPDATE series_metadata SET field_origins=json_set(COALESCE(field_origins,'{}'),'$.cover',json($origin))
                            WHERE id=$id
                            """, ("$origin", JsonSerializer.Serialize(origin)), ("$id", metadata));
                    }
                    token.ThrowIfCancellationRequested();
                    tx.Commit();
                }
                return Task.FromResult(new ChapterSnapshot(at, true, true, feed));
            }, token);
        }
        finally { refreshing.TryRemove(key, out _); }
    }
}
