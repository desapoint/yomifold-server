using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MangaOrganizer.Server;

internal sealed partial class LibraryStore
{
    private const int CandidateIndex = 0;
    private const int DependencyIndex = 1;
    private const string CandidateColumns = "g.id, g.location_id, g.group_key, g.revision, g.observed_at, g.proposal";

    internal PublicationCandidateGeneration? SavePublicationCandidates(Guid root, string file, string group, long expectedRevision,
        PublicationCandidateProposal proposal)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        var generation = SavePublicationCandidates(database, transaction, root, file, group, expectedRevision, proposal);
        if (generation is not null) transaction.Commit();
        return generation;
    }

    private static PublicationCandidateGeneration? SavePublicationCandidates(SqliteConnection database, SqliteTransaction transaction,
        Guid root, string file, string group, long expectedRevision, PublicationCandidateProposal proposal)
    {
        if (!ValidCandidateAddress(file, group) || expectedRevision is < 0 or long.MaxValue ||
            !TryPrepareProposal(file, proposal, out var normalized, out var indexKeys)) return null;
        var payload = JsonSerializer.Serialize(normalized);
        if (Encoding.UTF8.GetByteCount(payload) > 262_144) return null;

        using var command = CandidateCommand(database, transaction, root, file, group);
        if (!DependenciesCurrent(database, transaction, root, normalized.Dependencies)) return null;
        var previous = LatestCandidateGeneration(command);
        var revision = previous?.Revision ?? 0;
        if (previous is not null && (revision == expectedRevision || revision == expectedRevision + 1) &&
            JsonSerializer.Serialize(previous.Proposal) == payload) return previous;
        if (revision != expectedRevision) return null;

        var generation = new PublicationCandidateGeneration(Guid.NewGuid().ToString("N"), file, group, revision + 1,
            DateTimeOffset.UtcNow, normalized);
        command.Parameters.AddWithValue("$id", generation.Id);
        command.Parameters.AddWithValue("$snapshot", proposal.Source.SnapshotId);
        command.Parameters.AddWithValue("$revision", generation.Revision);
        command.Parameters.AddWithValue("$observed", generation.ObservedAt);
        command.Parameters.AddWithValue("$proposal", payload);
        command.Parameters.AddWithValue("$previous", (object?)previous?.Id ?? DBNull.Value);
        command.Parameters.AddWithValue("$candidateKeys", JsonSerializer.Serialize(indexKeys));
        command.Parameters.AddWithValue("$depKeys", JsonSerializer.Serialize(normalized.Dependencies.Select(dep => dep.LocationId)));
        command.CommandText = """
            INSERT INTO structure_candidate_group(id, root_id, location_id, snapshot_id, group_key, revision, observed_at, proposal)
            VALUES ($id, $root, $file, $snapshot, $group, $revision, $observed, $proposal);
            DELETE FROM structure_candidate_lookup WHERE root_id = $root AND group_id = $previous;
            INSERT INTO structure_candidate_lookup(root_id, group_id, kind, lookup_key)
            SELECT $root, $id, 0, value FROM json_each($candidateKeys)
            UNION ALL SELECT $root, $id, 1, value FROM json_each($depKeys);
            """;
        command.ExecuteNonQuery();
        return generation;
    }

    internal PublicationCandidateGroup? ReadPublicationCandidateGroup(Guid root, string file, string group)
    {
        if (!ValidCandidateAddress(file, group)) return null;
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = CandidateCommand(database, transaction, root, file, group);
        if (LatestCandidateGeneration(command) is not { } generation) return null;
        var current = DependenciesCurrent(database, transaction, root, generation.Proposal.Dependencies);
        command.Parameters.AddWithValue("$generation", generation.Id);
        var review = ReadOneCandidateReview(command, "r.group_id = $generation", "r.version DESC");
        var previousReview = ReadOneCandidateReview(command, "r.group_id <> $generation", "g.revision DESC, r.version DESC");
        return new(generation, current, review, previousReview);
    }

    internal PublicationCandidateGeneration[] ReadPublicationCandidateHistory(Guid root, string file, string group,
        long? beforeRevision, int limit)
    {
        if (!ValidCandidateAddress(file, group) || beforeRevision is <= 0 || limit is < 1 or > 100) return [];
        using var database = OpenDatabase();
        using var command = CandidateCommand(database, null, root, file, group);
        command.Parameters.AddWithValue("$before", (object?)beforeRevision ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", limit);
        command.CommandText = $"""
            SELECT {CandidateColumns} FROM structure_candidate_group g JOIN library_folder configured ON configured.root_id = g.root_id
            WHERE g.root_id = $root AND g.location_id = $file AND g.group_key = $group AND ($before IS NULL OR g.revision < $before)
            ORDER BY g.revision DESC LIMIT $limit;
            """;
        using var rows = command.ExecuteReader();
        var generations = new List<PublicationCandidateGeneration>();
        while (rows.Read()) generations.Add(ReadCandidateGeneration(rows));
        return generations.ToArray();
    }

    internal PublicationCandidatePage FindPublicationCandidates(Guid root, PublicationCandidateKey key, string? after, int limit) =>
        FindCandidateGroups(root, CandidateIndex, key.IndexKey(), after, limit);

    internal PublicationCandidatePage FindPublicationCandidateDependants(Guid root, string location, string? after, int limit) =>
        FindCandidateGroups(root, DependencyIndex, PublicationCandidateKey.ValidText(location, 160) ? location : null, after, limit);

    private PublicationCandidatePage FindCandidateGroups(Guid root, int kind, string? lookup, string? after, int limit)
    {
        if (lookup is null || limit is < 1 or > 100 || after is not null && !Guid.TryParseExact(after, "N", out _)) return new([], null);

        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: true);
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$lookup", lookup);
        command.Parameters.AddWithValue("$after", after ?? "");
        command.Parameters.AddWithValue("$limit", limit + 1);
        command.CommandText = $"""
            SELECT {CandidateColumns}
            FROM structure_candidate_lookup lookup
            JOIN structure_candidate_group g ON g.root_id = lookup.root_id AND g.id = lookup.group_id
            JOIN library_folder configured ON configured.root_id = g.root_id
            WHERE lookup.root_id = $root AND lookup.kind = $kind AND lookup.lookup_key = $lookup AND lookup.group_id > $after
                AND NOT EXISTS(SELECT 1 FROM structure_candidate_group newer WHERE newer.root_id = g.root_id
                    AND newer.location_id = g.location_id AND newer.group_key = g.group_key AND newer.revision > g.revision)
            ORDER BY lookup.group_id LIMIT $limit;
            """;
        var generations = new List<PublicationCandidateGeneration>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) generations.Add(ReadCandidateGeneration(rows));
        var groups = new List<PublicationCandidateMatch>();
        foreach (var generation in generations.Take(limit))
        {
            var current = DependenciesCurrent(database, transaction, root, generation.Proposal.Dependencies);
            if (kind == CandidateIndex && !current) continue;
            var candidates = generation.Proposal.Candidates;
            if (kind == CandidateIndex) candidates = candidates.Where(candidate => candidate.Key.IndexKey() == lookup).ToArray();
            groups.Add(new(generation, candidates, current));
        }
        return new(groups.ToArray(), generations.Count > limit ? generations[limit - 1].Id : null);
    }

    internal PublicationCandidateReview? ReviewPublicationCandidates(Guid actor, Guid root, string file, string group,
        long proposalRevision, PublicationCandidateReviewChange change)
    {
        using var database = OpenDatabase();
        using var transaction = database.BeginTransaction(deferred: false);
        var review = ReviewPublicationCandidates(database, transaction, actor, root, file, group, proposalRevision, change);
        if (review is not null) transaction.Commit();
        return review;
    }

    private static PublicationCandidateReview? ReviewPublicationCandidates(SqliteConnection database, SqliteTransaction transaction,
        Guid actor, Guid root, string file, string group, long proposalRevision, PublicationCandidateReviewChange change)
    {
        if (!ValidCandidateAddress(file, group) || actor == Guid.Empty || change.OperationId == Guid.Empty ||
            proposalRevision <= 0 || change.ExpectedVersion is < 0 or long.MaxValue || !Enum.IsDefined(change.Action) ||
            (change.Action is PublicationReviewAction.Select or PublicationReviewAction.Lock) != (change.CandidateId is not null)) return null;

        using var command = CandidateCommand(database, transaction, root, file, group);
        if (LatestCandidateGeneration(command) is not { } generation || generation.Revision != proposalRevision ||
            !DependenciesCurrent(database, transaction, root, generation.Proposal.Dependencies) ||
            change.CandidateId is { } candidate && !generation.Proposal.Candidates.Any(item => item.Id == candidate)) return null;
        command.Parameters.AddWithValue("$generation", generation.Id);
        command.Parameters.AddWithValue("$operation", change.OperationId);
        var replay = ReadOneCandidateReview(command, "r.group_id = $generation AND r.operation_id = $operation", "r.version DESC");
        if (replay is not null)
            return replay.ActorId == actor && replay.Action == change.Action && replay.Version == change.ExpectedVersion + 1 &&
                (change.CandidateId is null || change.CandidateId == replay.CandidateId) ? replay : null;

        var previous = ReadOneCandidateReview(command, "r.group_id = $generation", "r.version DESC");
        if ((previous?.Version ?? 0) != change.ExpectedVersion) return null;
        if (ReviewDisposition(command, change, previous) is not { } next) return null;
        var review = new PublicationCandidateReview(generation.Id, change.ExpectedVersion + 1, change.OperationId, actor,
            DateTimeOffset.UtcNow, change.Action, next.Disposition, next.CandidateId,
            change.Action == PublicationReviewAction.Undo ? previous!.Version : null);
        command.Parameters.AddWithValue("$version", review.Version);
        command.Parameters.AddWithValue("$actor", review.ActorId);
        command.Parameters.AddWithValue("$decided", review.DecidedAt);
        command.Parameters.AddWithValue("$action", (int)review.Action);
        command.Parameters.AddWithValue("$disposition", (int)review.Disposition);
        command.Parameters.AddWithValue("$candidate", (object?)review.CandidateId ?? DBNull.Value);
        command.Parameters.AddWithValue("$undo", (object?)review.UndoVersion ?? DBNull.Value);
        command.CommandText = """
            INSERT INTO structure_candidate_review(root_id, group_id, version, operation_id, actor_id, decided_at, action, disposition, candidate_id, undo_version)
            VALUES ($root, $generation, $version, $operation, $actor, $decided, $action, $disposition, $candidate, $undo);
            """;
        command.ExecuteNonQuery();
        return review;
    }

    internal PublicationCandidateReview[] ReadPublicationCandidateReviews(Guid root, string file, string group, long proposalRevision,
        long? beforeVersion, int limit)
    {
        if (!ValidCandidateAddress(file, group) || proposalRevision <= 0 || beforeVersion is <= 0 || limit is < 1 or > 100) return [];
        using var database = OpenDatabase();
        using var command = CandidateCommand(database, null, root, file, group);
        command.Parameters.AddWithValue("$revision", proposalRevision);
        command.Parameters.AddWithValue("$before", (object?)beforeVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", limit);
        command.CommandText = CandidateReviewQuery + " AND g.revision = $revision AND ($before IS NULL OR r.version < $before) ORDER BY r.version DESC LIMIT $limit;";
        using var rows = command.ExecuteReader();
        var reviews = new List<PublicationCandidateReview>();
        while (rows.Read()) reviews.Add(ReadCandidateReview(rows));
        return reviews.ToArray();
    }

    private static (PublicationReviewDisposition Disposition, string? CandidateId)? ReviewDisposition(SqliteCommand command,
        PublicationCandidateReviewChange change, PublicationCandidateReview? previous)
    {
        var locked = previous?.Disposition == PublicationReviewDisposition.Locked;
        switch (change.Action)
        {
            case PublicationReviewAction.Select when !locked:
                return (PublicationReviewDisposition.Selected, change.CandidateId);
            case PublicationReviewAction.Lock when !locked:
                return (PublicationReviewDisposition.Locked, change.CandidateId);
            case PublicationReviewAction.Unlock when locked:
                return (PublicationReviewDisposition.Selected, previous!.CandidateId);
            case PublicationReviewAction.Clear:
                return (PublicationReviewDisposition.Cleared, null);
            case PublicationReviewAction.Undo when previous is not null:
                command.Parameters.AddWithValue("$undoVersion", previous.Version);
                var restored = ReadOneCandidateReview(command, "r.group_id = $generation AND r.version < $undoVersion", "r.version DESC");
                return (restored?.Disposition ?? PublicationReviewDisposition.Unreviewed, restored?.CandidateId);
            default:
                return null;
        }
    }

    private static SqliteCommand CandidateCommand(SqliteConnection database, SqliteTransaction? transaction, Guid root, string file, string group)
    {
        var command = database.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$root", root);
        command.Parameters.AddWithValue("$file", file);
        command.Parameters.AddWithValue("$group", group);
        return command;
    }

    private static PublicationCandidateGeneration? LatestCandidateGeneration(SqliteCommand command)
    {
        command.CommandText = $"""
            SELECT {CandidateColumns} FROM structure_candidate_group g JOIN library_folder configured ON configured.root_id = g.root_id
            WHERE g.root_id = $root AND g.location_id = $file AND g.group_key = $group
            ORDER BY g.revision DESC LIMIT 1;
            """;
        using var rows = command.ExecuteReader();
        return rows.Read() ? ReadCandidateGeneration(rows) : null;
    }

    private static PublicationCandidateGeneration ReadCandidateGeneration(SqliteDataReader rows) =>
        new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3), rows.GetDateTimeOffset(4),
            JsonSerializer.Deserialize<PublicationCandidateProposal>(rows.GetString(5))!);

    private const string CandidateReviewQuery = """
        SELECT r.group_id, r.version, r.operation_id, r.actor_id, r.decided_at, r.action, r.disposition, r.candidate_id, r.undo_version
        FROM structure_candidate_review r JOIN structure_candidate_group g ON g.root_id = r.root_id AND g.id = r.group_id
        JOIN library_folder configured ON configured.root_id = g.root_id
        WHERE g.root_id = $root AND g.location_id = $file AND g.group_key = $group
        """;

    private static PublicationCandidateReview? ReadOneCandidateReview(SqliteCommand command, string filter, string order)
    {
        command.CommandText = CandidateReviewQuery + $" AND {filter} ORDER BY {order} LIMIT 1;";
        using var rows = command.ExecuteReader();
        return rows.Read() ? ReadCandidateReview(rows) : null;
    }

    private static PublicationCandidateReview ReadCandidateReview(SqliteDataReader rows) =>
        new(rows.GetString(0), rows.GetInt64(1), rows.GetGuid(2), rows.GetGuid(3), rows.GetDateTimeOffset(4),
            (PublicationReviewAction)rows.GetInt32(5), (PublicationReviewDisposition)rows.GetInt32(6), ReadText(rows, 7),
            rows.IsDBNull(8) ? null : rows.GetInt64(8));

    private static bool TryPrepareProposal(string file, PublicationCandidateProposal proposal,
        out PublicationCandidateProposal normalized, out string[] indexKeys)
    {
        normalized = proposal;
        indexKeys = [];
        if (proposal.Candidates is not { Length: <= 128 } || proposal.Dependencies is not { Length: > 0 and <= 32 }) return false;
        var dependencies = new Dictionary<string, PublicationCandidateDependency>(StringComparer.Ordinal);
        foreach (var dependency in proposal.Dependencies)
        {
            if (dependency is null || !PublicationCandidateKey.ValidText(dependency.LocationId, 160) ||
                dependency.Source is not { Revision: > 0 } || dependency.Archive is { ExtractorRevision: <= 0 } or { PageRevision: <= 0 } ||
                dependency.LegacyRevision is { Length: not 64 } || !dependencies.TryAdd(dependency.LocationId, dependency)) return false;
        }
        if (!dependencies.TryGetValue(file, out var source) || source.Source != proposal.Source) return false;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in proposal.Candidates)
        {
            if (candidate is null || !PublicationCandidateKey.ValidText(candidate.Id, 80) || !ids.Add(candidate.Id) ||
                !PublicationCandidateKey.ValidText(candidate.RawObservation, 1024) || !Enum.IsDefined(candidate.Basis) ||
                !PublicationCandidateKey.ValidText(candidate.EvidenceLocationId, 160) ||
                !dependencies.TryGetValue(candidate.EvidenceLocationId, out var evidence) ||
                candidate.Basis == PublicationCandidateBasis.ArchiveFolder && evidence.Archive is null ||
                candidate.Basis >= PublicationCandidateBasis.ReviewedCoverage && evidence.LegacyRevision is null ||
                candidate.Key?.IndexKey() is not { } indexKey) return false;
            keys.Add(indexKey);
        }
        indexKeys = keys.Order(StringComparer.Ordinal).ToArray();
        normalized = proposal with
        {
            Candidates = proposal.Candidates.OrderBy(candidate => candidate.Id, StringComparer.Ordinal).ToArray(),
            Dependencies = proposal.Dependencies.OrderBy(dependency => dependency.LocationId, StringComparer.Ordinal).ToArray(),
        };
        return true;
    }

    private static bool ValidCandidateAddress(string file, string group) =>
        PublicationCandidateKey.ValidText(file, 160) && PublicationCandidateKey.ValidText(group, 160);

    private static bool DependenciesCurrent(SqliteConnection database, SqliteTransaction transaction, Guid root,
        PublicationCandidateDependency[] dependencies)
    {
        foreach (var dependency in dependencies)
        {
            using var command = database.CreateCommand();
            command.Transaction = transaction;
            if (CurrentPublicationSource(command, root, dependency.LocationId) is not { } current || current.Revision != dependency.Source)
                return false;
            if (dependency.LegacyRevision is { } legacy && LegacyEvidenceRevision(ReadLegacyPublicationEvidence(command, current)) != legacy)
                return false;
            if (dependency.Archive is not { } archive) continue;
            if (current.Revision.ContentId is not { } content || current.Revision.Sha256 is null) return false;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$content", content);
            command.Parameters.AddWithValue("$extractor", archive.ExtractorRevision);
            command.Parameters.AddWithValue("$page", archive.PageRevision);
            command.CommandText = """
                SELECT EXISTS(SELECT 1 FROM structure_archive_extraction
                    WHERE content_id = $content AND extractor_revision = $extractor AND page_revision = $page);
                """;
            if (command.ExecuteScalar() is not long exists || exists == 0) return false;
        }
        return true;
    }
}
