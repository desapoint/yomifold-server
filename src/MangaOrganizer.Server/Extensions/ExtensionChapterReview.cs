using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

// The review host supplies canonical IDs and eligible local content after its normal
// access and reading preference checks. A source can supply only its opaque IDs.
internal sealed record ReviewedChapterOffer(string WorkId, string ChapterId, ExtensionSelection Series, string RemoteChapter,
    string? RemoteVolume, string ReleaseId);

internal sealed record ChapterOptions(string WorkId, string ChapterId, IReadOnlyList<string> LocalContent,
    IReadOnlyList<ReviewedChapterOffer> Alternatives)
{
    internal bool HasGapCandidate => LocalContent.Count == 0 && Alternatives.Count > 0;
}

internal static class ExtensionChapterReview
{
    // Resolve one reviewed chapter without writing coverage, availability or progress.
    // Never infer mappings from titles, display numbers or page offsets.
    internal static ChapterOptions Read(SqliteTransaction transaction, string workId, string chapterId,
        IReadOnlyList<string> eligibleLocal, IReadOnlyList<ReviewedChapterOffer> reviewed)
    {
        if (reviewed.Count > 64) throw new ArgumentException("Too many release candidates.");
        using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$work", workId);
        command.Parameters.AddWithValue("$chapter", chapterId);
        command.CommandText = """
            SELECT 1 FROM chapter_reference c
            WHERE c.id=$chapter AND c.canonical_id=c.id AND c.work_id=$work
              AND NOT EXISTS (SELECT 1 FROM catalog_work_redirect WHERE previous_id=$work)
            """;
        if (command.ExecuteScalar() == null) throw new InvalidOperationException("Review target changed.");

        command.CommandText = """
            SELECT 1 FROM extension_work_link l
            JOIN native_extension_installed i ON i.package_name=l.package_name AND i.signer=l.signer
            LEFT JOIN catalog_work_redirect r ON r.previous_id=l.work_id
            WHERE l.package_name=$package AND l.source_id=$source AND l.remote_id=$remote
              AND l.signer=$signer AND i.sha256=$hash AND COALESCE(r.work_id,l.work_id)=$work
              AND i.state='verified-stored-runtime-unavailable'
              AND EXISTS (SELECT 1 FROM json_each(i.sources_json) s WHERE json_extract(s.value,'$.id')=$source)
            """;
        foreach (var key in new[] { "$package", "$source", "$remote", "$signer", "$hash" })
            command.Parameters.Add(key, SqliteType.Text);

        var options = new List<ReviewedChapterOffer>();
        var valid = new Dictionary<ExtensionSelection, bool>();
        foreach (var offer in reviewed.Distinct())
        {
            static bool Id(string value) => !string.IsNullOrWhiteSpace(value) &&
                value.Length <= 2048 && !value.Any(char.IsControl);
            if (offer.WorkId != workId || offer.ChapterId != chapterId)
                throw new ArgumentException("Offer belongs to another review.");
            var series = offer.Series;
            if (!Id(series.RemoteId) || !Id(offer.RemoteChapter) || !Id(offer.ReleaseId) ||
                (offer.RemoteVolume != null && !Id(offer.RemoteVolume)))
                throw new ArgumentException("Invalid remote release identity.");
            if (!valid.TryGetValue(series, out var linked))
            {
                var source = series.Source;
                ExtensionDiscovery.Validate(source);
                command.Parameters["$package"].Value = source.Package;
                command.Parameters["$source"].Value = source.SourceId;
                command.Parameters["$remote"].Value = series.RemoteId;
                command.Parameters["$signer"].Value = source.Signer;
                command.Parameters["$hash"].Value = source.PackageSha256;
                valid.Add(series, linked = command.ExecuteScalar() != null);
            }
            if (linked) options.Add(offer);
        }
        return new(workId, chapterId, Array.AsReadOnly(eligibleLocal.Distinct().ToArray()), options.AsReadOnly());
    }
}
