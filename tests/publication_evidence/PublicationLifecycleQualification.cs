using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MangaOrganizer.Server;

internal static class PublicationLifecycleQualification
{
    internal static void Run(string data, LibraryStore store, Guid resetRoot, Guid retainedRoot, PublicationSourceEvidence retainedSource)
    {
        const string file = "copy";
        const int pageSize = 20;
        var actor = Guid.NewGuid();
        var key = new PublicationCandidateKey(PublicationCandidateKind.Chapter, NumberingNamespace.Absolute, "71.5");
        var proposal = new PublicationCandidateProposal(retainedSource.Revision,
            [new("option", key, PublicationCandidateBasis.ArchiveFolder, file, "Ch.71.5")],
            [new(file, retainedSource.Revision, Archive: new(1, 1))]);

        var startingSize = DatabaseSize(data);
        Seed(0, 40);
        var small = MeasureLookup(store, retainedRoot, key, pageSize, 40);
        var smallSize = DatabaseSize(data);
        Seed(40, 240);
        var large = MeasureLookup(store, retainedRoot, key, pageSize, 240);
        var largeSize = DatabaseSize(data);
        Require(store.FindPublicationCandidates(resetRoot, key, null, pageSize).Groups.Length == 0,
            "Shared content does not expose candidate lookups across roots");
        foreach (var kind in new[] { 0, 1 })
        {
            using var db = ServerStore.CreateConnection(data);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                EXPLAIN QUERY PLAN SELECT group_id FROM structure_candidate_lookup
                WHERE root_id = $root AND kind = $kind AND lookup_key = $key AND group_id > $after
                ORDER BY group_id LIMIT 21;
                """;
            command.Parameters.AddWithValue("$root", retainedRoot);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$key", kind == 0 ? key.IndexKey() : file);
            command.Parameters.AddWithValue("$after", "");
            using var reader = command.ExecuteReader();
            var details = new List<string>();
            while (reader.Read()) details.Add(reader.GetString(3));
            Require(details.Any(line => line.Contains("SEARCH", StringComparison.Ordinal) &&
                line.Contains("structure_candidate_lookup_key", StringComparison.Ordinal)), string.Join("; ", details));
            Console.WriteLine($"T03C lookup plan {kind}: {string.Join("; ", details)}");
        }
        Console.WriteLine(FormattableString.Invariant(
            $"T03C candidate keyset workload: 40 groups {small:F3} ms, 240 groups {large:F3} ms; page size {pageSize}; database bytes {startingSize} -> {smallSize} -> {largeSize}. Timing is a synthetic first-page median."));

        const string keptGroup = "fixture-0000";
        var locked = store.ReviewPublicationCandidates(actor, retainedRoot, file, keptGroup, 1,
            new(Guid.NewGuid(), 0, PublicationReviewAction.Lock, "option"));
        Require(locked is { Disposition: PublicationReviewDisposition.Locked }, "Prepare an explicit lock in the retained root");
        using (var db = ServerStore.CreateConnection(data))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE library_root SET state = 'unavailable' WHERE id = $root;";
            command.Parameters.AddWithValue("$root", retainedRoot);
            command.ExecuteNonQuery();
        }
        var reopened = new LibraryStore(data, () => []);
        Require(reopened.ReadPublicationCandidateGroup(retainedRoot, file, keptGroup) is { Current: true } reopenedGroup &&
            reopenedGroup.Review == locked && reopened.ReadArchiveExtraction(retainedRoot, file, retainedSource.Revision, 1, 1) is not null,
            "Restart and an offline root retain indexed history and cached archive evidence");

        var scope = new ResetScope("catalog", [resetRoot]);
        var preview = reopened.PreviewReset(actor, scope);
        Require(preview.Affected.Any(row => row.Label == "Publication candidate review history" && row.Count == 5),
            "Scoped reset previews the exact review history it will remove");
        var completed = reopened.ApplyReset(actor, scope, preview.Fingerprint);
        Require(reopened.ReadPublicationCandidateHistory(resetRoot, "file", "first-chapter", null, 10).Length == 0 &&
            reopened.ReadPublicationCandidateReviews(resetRoot, "file", "first-chapter", 1, null, 10).Length == 0,
            "Scoped reset removes proposal and review history in the selected root");
        Require(reopened.ReadPublicationCandidateGroup(retainedRoot, file, keptGroup)?.Review == locked &&
            reopened.ReadArchiveExtraction(retainedRoot, file, retainedSource.Revision, 1, 1) is not null,
            "Scoped reset preserves other-root decisions and intrinsic archive evidence");
        Require(Count(data, "structure_candidate_group") == 240 && Count(data, "structure_candidate_lookup") == 480 &&
            Count(data, "structure_candidate_review") == 1, "Scoped reset leaves only the retained root's related rows");

        var restore = Path.Combine(data, "restore-fixture");
        Directory.CreateDirectory(restore);
        var backup = Path.Combine(data, "maintenance-backups", completed.BackupDirectory);
        using (var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(backup, "manifest.json"))))
        {
            foreach (var entry in manifest.RootElement.GetProperty("Files").EnumerateArray())
            {
                var path = entry.GetProperty("Path").GetString()!;
                var from = Path.Combine(backup, path);
                using (var stream = File.OpenRead(from))
                    Require(Convert.ToHexStringLower(SHA256.HashData(stream)) == entry.GetProperty("Sha256").GetString(),
                        $"Verify backup digest for {path}");
                var to = Path.Combine(restore, path);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, to);
            }
        }
        Require(DatabaseMigrations.Apply(restore) == DatabaseMigrations.Apply(data), "Restore opens on the same application schema");
        var restored = new LibraryStore(restore, () => []);
        Require(restored.ReadPublicationCandidateHistory(resetRoot, "file", "first-chapter", null, 10) is [{ Revision: 2 }, { Revision: 1 }] &&
            restored.ReadPublicationCandidateReviews(resetRoot, "file", "first-chapter", 1, null, 10).Length == 5 &&
            restored.ReadPublicationCandidateGroup(retainedRoot, file, keptGroup)?.Review == locked,
            "Offline restore recovers exact proposal generations and review history in both roots");
        Require(restored.ReadArchiveExtraction(retainedRoot, file, retainedSource.Revision, 1, 1) is not null &&
            restored.ReadPublicationCandidateSourceIsStale(resetRoot), "Restore retains extraction and continues rejecting stale location evidence");

        var full = new ResetScope("library", [resetRoot, retainedRoot]);
        reopened.ApplyReset(actor, full, reopened.PreviewReset(actor, full).Fingerprint);
        foreach (var table in new[] { "structure_candidate_group", "structure_candidate_lookup", "structure_candidate_review",
                     "structure_archive_extraction", "structure_path_snapshot", "structure_folder_context" })
            Require(Count(data, table) == 0, $"Full reset removes {table}");
        Console.WriteLine("T03C scoped catalog reset, verified offline restore, full reset, root isolation and restart passed.");

        void Seed(int start, int end)
        {
            for (var i = start; i < end; i++)
                Require(store.SavePublicationCandidates(retainedRoot, file, $"fixture-{i:0000}", 0, proposal) is not null,
                    $"Store indexed benchmark group {i}");
        }
    }

    private static bool ReadPublicationCandidateSourceIsStale(this LibraryStore store, Guid root) =>
        store.ReadPublicationCandidateGroup(root, "file", "first-chapter") is { Current: false };

    private static double MeasureLookup(LibraryStore store, Guid root, PublicationCandidateKey key, int limit, int expected)
    {
        var seen = new HashSet<string>();
        string? cursor = null;
        do
        {
            var page = store.FindPublicationCandidates(root, key, cursor, limit);
            Require(page.Groups.Length <= limit, "Page is bounded");
            foreach (var group in page.Groups)
                Require(seen.Add(group.Generation.Id) && group.Current && group.Matches.Length == 1, "Lookup page has unique, current evidence");
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        Require(seen.Count == expected, "Keyset pages visit every indexed group");

        var samples = new double[15];
        for (var i = 0; i < samples.Length; i++)
        {
            var started = Stopwatch.GetTimestamp();
            var page = store.FindPublicationCandidates(root, key, null, limit);
            samples[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Require(page.Groups.Length == limit && page.NextCursor is not null, "Measure a full indexed page");
        }
        Array.Sort(samples);
        return samples[samples.Length / 2];
    }

    private static long DatabaseSize(string data)
    {
        using var db = ServerStore.CreateConnection(data);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size();";
        return (long)command.ExecuteScalar()!;
    }

    private static long Count(string data, string table)
    {
        using var db = ServerStore.CreateConnection(data);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        var count = (long)command.ExecuteScalar()!;
        command.CommandText = "PRAGMA foreign_key_check;";
        using var rows = command.ExecuteReader();
        Require(!rows.Read(), "Evidence database foreign keys remain valid");
        return count;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
