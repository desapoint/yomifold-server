using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;

namespace MangaOrganizer.Server;

internal sealed record ReleaseMatch(ChapterLink Link, string RefreshedAt, string ReleaseId, string? Expected, string? ChapterId);
internal sealed record ReleaseReview(string RefreshedAt, ChapterTarget[] Targets, Dictionary<string,string> Matches, Guid? Reader = null);

internal sealed partial class NativeExtensionStore
{
    private static NativeExtensionFailure ReviewChanged() => new(409, "Source or chapter changed. Reload the chapter list.");

    private static ReleaseReview ReviewState(SqliteTransaction tx, ChapterLink key, Guid owner, DiscoverySource source,
        ChapterSnapshot snapshot)
    {
        using var cmd = Command(tx.Connection!, tx, """
            SELECT s.refreshed_at,m.release_id,m.chapter_id,m.release_json
            FROM extension_chapter_snapshot s JOIN extension_work_link l USING(package_name,source_id,remote_id)
            LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
            LEFT JOIN extension_chapter_match m ON m.package_name=s.package_name AND m.source_id=s.source_id
                AND m.remote_id=s.remote_id AND m.package_sha256=s.package_sha256
            WHERE s.package_name=$pkg AND s.source_id=$id AND s.remote_id=$remote AND s.package_sha256=$hash
                AND l.signer=$signer AND COALESCE(r.work_id,l.work_id)=$work
            """, ("$pkg",key.Package), ("$id",key.SourceId), ("$remote",key.RemoteId), ("$work",key.WorkId),
            ("$signer",source.Signer), ("$hash",source.PackageSha256));
        Dictionary<string,string> matches = [];
        var items = snapshot.Feed.Releases.ToDictionary(x => x.Id);
        using (var rows = cmd.ExecuteReader())
        {
            if (!rows.Read() || rows.GetString(0) != snapshot.RefreshedAt) throw ReviewChanged();
            do
            {
                if (!rows.IsDBNull(1) && items.TryGetValue(rows.GetString(1), out var item) &&
                    JsonSerializer.Serialize(item) == rows.GetString(3)) matches.Add(item.Id, rows.GetString(2));
            } while (rows.Read());
        }
        var targets = LibraryStore.LinkedChapterTargets(tx, key.WorkId, owner);
        var valid = targets.Select(t => t.Id).ToHashSet();
        foreach (var id in matches.Where(x => !valid.Contains(x.Value)).Select(x => x.Key).ToArray()) matches.Remove(id);
        return new(snapshot.RefreshedAt!, targets, matches);
    }

    internal ReleaseReview ReviewReleases(ChapterLink key, Guid owner)
    {
        var (source, snapshot) = ReadSnapshot(key);
        if (source == null || !snapshot.CurrentPackage) throw ReviewChanged();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var review = ReviewState(tx, key, owner, source, snapshot);
        if (owner == Guid.Empty || review.Matches.Count == 0 ||
            RequireOption(source) is not { Isolated: true, DirectReading: true } option ||
            option.ResultLanguages?.Contains(key.RemoteId) != true) return review;
        var id = Guid.NewGuid();
        selections.Set(id,new MatchedReading(owner, new(new(source,key.RemoteId),key.WorkId), review.RefreshedAt),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
        return review with { Reader = id };
    }

    internal Task<bool> MatchReleaseAsync(ReleaseMatch change, Guid owner, CancellationToken token) => MutateAsync(() =>
    {
        var key = change.Link ?? throw ReviewChanged();
        var (source, snapshot) = ReadSnapshot(key);
        if (source == null || !snapshot.CurrentPackage || snapshot.RefreshedAt != change.RefreshedAt) throw ReviewChanged();
        var item = snapshot.Feed.Releases.SingleOrDefault(x => x.Id == change.ReleaseId) ?? throw ReviewChanged();
        RequireOption(source, true);
        using var db = Open();
        using var tx = db.BeginTransaction();
        var state = ReviewState(tx, key, owner, source, snapshot);
        if (state.Matches.GetValueOrDefault(item.Id) != change.Expected || change.Expected == change.ChapterId)
            throw ReviewChanged();
        using var cmd = Command(db, tx, """
            DELETE FROM extension_chapter_match WHERE package_name=$pkg AND source_id=$id
                AND remote_id=$remote AND release_id=$release
            """, ("$pkg",key.Package), ("$id",key.SourceId), ("$remote",key.RemoteId), ("$release",item.Id));
        cmd.ExecuteNonQuery();
        if (change.ChapterId is { } target)
        {
            if (!state.Targets.Any(x => x.Id == target)) throw ReviewChanged();
            var offer = new ReviewedChapterOffer(key.WorkId, target, new(source,key.RemoteId), item.Id, null, item.Id);
            if (ExtensionChapterReview.Read(tx,key.WorkId,target,[],[offer]).Alternatives.Count != 1) throw ReviewChanged();
            cmd.CommandText = """
                INSERT INTO extension_chapter_match
                    (package_name,source_id,remote_id,release_id,package_sha256,release_json,chapter_id,reviewed_at)
                VALUES ($pkg,$id,$remote,$release,$hash,$json,$target,$now)
                """;
            cmd.Parameters.AddWithValue("$hash",source.PackageSha256);
            cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(item));
            cmd.Parameters.AddWithValue("$target",target);
            cmd.Parameters.AddWithValue("$now",Now());
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return Task.FromResult(true);
    }, token);
}
